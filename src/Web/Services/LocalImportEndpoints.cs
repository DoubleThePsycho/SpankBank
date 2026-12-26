using SpankBank.Core;
using SpankBank.Data;
using SpankBank.Data.Downloads;
using SpankBank.Data.Repositories;

namespace SpankBank.Web.Services;

/// <summary>
/// Files for posts the site deleted: the bulk import on Status > Downloads (file names carry the post id) and the one-post calls of
/// the artist's missing page (any file name, or a link). All of them stage the file under &lt;data&gt;/uploads with its MD5 worked
/// out on the way and queue it; the worker files it under the media root (the web app never writes there).
/// </summary>
public static class LocalImportEndpoints
{
    public sealed record LinkRequest(string? Url);

    public static void MapLocalImports(this WebApplication app)
    {
        // Bulk: the page sends the ids it parsed from the file names, gets a verdict for each (/status/downloads/check) and then each
        // wanted file on its own. The "skip inferior" setting is honoured.
        app.MapPost("/status/downloads/import/{id:long}", async (long id, HttpRequest request, ImportChecker checker, SettingsRepository settings, LocalImportStore imports, WorkerClient worker, CancellationToken cancel) =>
        {
            var fileName = Uri.UnescapeDataString(request.Headers["X-File-Name"].ToString());
            var ext = LocalImportStore.NormalizeExtension(fileName);
            if (ext is null) return Results.Json(new { error = "Not a file type " + SiteConfig.Name + " hosts (jpg, png, gif, webp, webm, mp4, swf)." }, statusCode: 400);

            var skipInferior = settings.Get(WorkerSettingsKeys.DownloadSkipInferiorDeleted) == "true";
            var check = checker.Check([id], skipInferior)[id];
            if (Refusal(check) is { } refusal) return refusal;
            return await StageBodyAsync(id, request, ext, fileName, check.Md5, imports, worker, cancel);
        });

        // One post, from its row on the missing page: the file's name does not matter (the type comes from its first bytes). The user
        // picked this post on purpose, so the "skip inferior" setting is not applied.
        app.MapPost("/missing/{id:long}/file", async (long id, HttpRequest request, ImportChecker checker, LocalImportStore imports, WorkerClient worker, CancellationToken cancel) =>
        {
            var check = checker.Check([id], skipInferior: false)[id];
            if (Refusal(check) is { } refusal) return refusal;
            var fileName = Uri.UnescapeDataString(request.Headers["X-File-Name"].ToString());
            return await StageBodyAsync(id, request, ext: null, fileName, check.Md5, imports, worker, cancel);
        });

        // One post, from a link to the file (see RemoteFileFetcher for what the server will and will not fetch).
        app.MapPost("/missing/{id:long}/url", async (long id, LinkRequest body, ImportChecker checker, RemoteFileFetcher fetcher, LocalImportStore imports, WorkerClient worker, CancellationToken cancel) =>
        {
            if (string.IsNullOrWhiteSpace(body.Url)) return Results.Json(new { error = "Paste a link." }, statusCode: 400);
            var check = checker.Check([id], skipInferior: false)[id];
            if (Refusal(check) is { } refusal) return refusal;
            try
            {
                var folder = SpankBankPaths.Current.UploadsDir;
                var file = await fetcher.FetchAsync(body.Url, folder, cancel);
                // Not kept under the fetcher's own "custom-" name: the cleanup of orphaned staged files is for those.
                var staged = Path.Combine(folder, $"{id}-{Guid.NewGuid():N}.{file.Ext}");
                File.Move(Path.Combine(folder, file.Token), staged);
                return await QueueAsync(id, staged, file.Md5, file.Ext, file.Size, file.Name, check.Md5, imports, worker);
            }
            catch (RemoteFetchException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: 400);
            }
        });
    }

    private static IResult? Refusal(ImportCheck check)
        => check.Verdict == ImportVerdict.Wanted ? null : Results.Json(new { verdict = check.Verdict.ToString(), error = check.Message }, statusCode: 409);

    /// <summary>Stages the request body. With <paramref name="ext"/> null the type is read from the file's first bytes (then the name).</summary>
    private static async Task<IResult> StageBodyAsync(long id, HttpRequest request, string? ext, string fileName, string catalogMd5, LocalImportStore imports, WorkerClient worker, CancellationToken cancel)
    {
        if (request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = null; // videos are big

        var folder = SpankBankPaths.Current.UploadsDir;
        Directory.CreateDirectory(folder);
        var part = Path.Combine(folder, $"{id}-{Guid.NewGuid():N}.part");
        string md5;
        long size = 0;
        try
        {
            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.MD5);
            var buffer = new byte[81920];
            await using (var file = File.Create(part))
            {
                int read;
                while ((read = await request.Body.ReadAsync(buffer, cancel)) > 0)
                {
                    if (size == 0 && ext is null)
                    {
                        ext = RemoteFileFetcher.SniffExtension(buffer.AsSpan(0, read)) ?? LocalImportStore.NormalizeExtension(fileName);
                        if (ext is null) throw new BadFileException("Not a file type " + SiteConfig.Name + " hosts (jpg, png, gif, webp, webm, mp4, swf).");
                    }
                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), cancel);
                    size += read;
                }
            }
            if (size == 0) throw new BadFileException("The file is empty.");
            md5 = Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        catch (BadFileException ex)
        {
            try { File.Delete(part); } catch (IOException) { }
            return Results.Json(new { error = ex.Message }, statusCode: 400);
        }
        catch
        {
            try { File.Delete(part); } catch (IOException) { }
            throw;
        }

        var staged = Path.Combine(folder, $"{id}-{Guid.NewGuid():N}.{ext}");
        File.Move(part, staged);
        return await QueueAsync(id, staged, md5, ext!, size, Path.GetFileName(fileName), catalogMd5, imports, worker);
    }

    private static async Task<IResult> QueueAsync(long id, string staged, string md5, string ext, long size, string? fileName, string catalogMd5, LocalImportStore imports, WorkerClient worker)
    {
        var earlier = imports.GetAll().FirstOrDefault(i => i.PostId == id);
        imports.Queue(id, staged, md5, ext, size, fileName);
        if (earlier is not null && earlier.StagedPath != staged) { try { File.Delete(earlier.StagedPath); } catch (IOException) { } }
        await worker.NotifyAsync("import");
        return Results.Ok(new { id, original = LocalImportStore.IsOriginal(md5, catalogMd5), md5 });
    }

    private sealed class BadFileException(string message) : Exception(message);
}
