using SpankBank.Core;
using SpankBank.Data;
using SpankBank.Data.Downloads;
using SpankBank.Data.Repositories;

namespace SpankBank.Web.Services;

/// <summary>The calls behind /posts/upload: stage a file, look up the post a file is a version of, queue the posts, follow their progress.</summary>
public static class CustomUploadEndpoints
{
    /// <param name="Attach">Add the file to the posts in <paramref name="Targets"/> as an extra file instead of making a post of it.</param>
    public sealed record UploadItem(string? Token, string? Tags, int Rating, string? Source, long? ParentId, List<long>? Related = null,
        bool Attach = false, List<long>? Targets = null, string? Label = null);
    public sealed record CommitRequest(List<UploadItem>? Items);
    public sealed record UrlRequest(string? Url);

    private static readonly SemaphoreSlim HashGate = new(2);

    public static void MapCustomUploads(this WebApplication app)
    {
        // One file as the raw request body, with its name in X-File-Name. Staged under <data>/uploads (the web app never writes the
        // media folder); the answer carries the token to commit it with and whether the same file is already a post.
        app.MapPost("/posts/upload/file", async (HttpRequest request, CustomPostStore store, CancellationToken cancel) =>
        {
            var fileName = Uri.UnescapeDataString(request.Headers["X-File-Name"].ToString());
            var ext = LocalImportStore.NormalizeExtension(fileName);
            if (ext is null) return Results.Json(new { error = "Not a file type " + SiteConfig.Name + " hosts (jpg, png, gif, webp, webm, mp4, swf)." }, statusCode: 400);

            if (request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = null; // videos are big

            Directory.CreateDirectory(SpankBankPaths.Current.UploadsDir);
            var token = CustomPostStore.NewToken(ext);
            var staged = CustomPostStore.StagedPath(token);
            var part = staged + ".part";
            string md5;
            long size = 0;
            try
            {
                using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.MD5);
                await using (var file = File.Create(part))
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await request.Body.ReadAsync(buffer, cancel)) > 0)
                    {
                        hash.AppendData(buffer, 0, read);
                        await file.WriteAsync(buffer.AsMemory(0, read), cancel);
                        size += read;
                    }
                }
                if (size == 0) { File.Delete(part); return Results.Json(new { error = "The file is empty." }, statusCode: 400); }
                md5 = Convert.ToHexStringLower(hash.GetHashAndReset());
                File.Move(part, staged);
            }
            catch
            {
                try { File.Delete(part); } catch (IOException) { }
                throw;
            }

            return StagedResult(store, token, md5, size, ext, fileName);
        });

        // A link to a file (copied from a site that serves it without a login): the server fetches it into the same staging folder.
        // Only public addresses are contacted (see RemoteFileFetcher); the answer is the same as for an uploaded file.
        app.MapPost("/posts/upload/url", async (UrlRequest body, RemoteFileFetcher fetcher, CustomPostStore store, CancellationToken cancel) =>
        {
            if (string.IsNullOrWhiteSpace(body.Url)) return Results.Json(new { error = "Paste a link." }, statusCode: 400);
            try
            {
                var file = await fetcher.FetchAsync(body.Url, SpankBankPaths.Current.UploadsDir, cancel);
                return StagedResult(store, file.Token, file.Md5, file.Size, file.Ext, file.Name);
            }
            catch (RemoteFetchException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: 400);
            }
        });

        // A staged file, for the page's preview of a file that came from a link (the browser has no copy of it). Only names the staging
        // step made are served, and only from the staging folder.
        app.MapGet("/posts/upload/staged/{token}", (string token) =>
        {
            if (!CustomPostStore.IsToken(token)) return Results.NotFound();
            var path = CustomPostStore.StagedPath(token);
            if (!File.Exists(path)) return Results.NotFound();
            var type = Path.GetExtension(token).TrimStart('.') switch
            {
                "jpg" => "image/jpeg", "png" => "image/png", "gif" => "image/gif", "webp" => "image/webp",
                "webm" => "video/webm", "mp4" => "video/mp4", _ => "application/octet-stream",
            };
            return Results.File(path, type, enableRangeProcessing: true);
        });

        // "Similar": downloaded posts whose pictures resemble a staged file (picture hash, see SimilarImages). A separate call from the
        // staging so the row appears at once and the suggestions follow; hashing a big image takes a moment.
        app.MapGet("/posts/upload/similar/{token}", async (string token, SimilarImages similar, CancellationToken cancel) =>
        {
            if (!CustomPostStore.IsToken(token)) return Results.NotFound();
            var path = CustomPostStore.StagedPath(token);
            if (!File.Exists(path)) return Results.NotFound();
            if (!SimilarImages.CanHash(Path.GetExtension(token).TrimStart('.'))) return Results.Ok(new { items = Array.Empty<object>(), indexed = true });

            // One at a time (two at most): a folder of a thousand pictures asks for a thousand lookups at once, and each decodes a picture.
            await HashGate.WaitAsync(cancel);
            long? hash;
            try { hash = await Task.Run(() => ImageHash.Compute(path), cancel); }
            finally { HashGate.Release(); }
            if (hash is not { } value) return Results.Ok(new { items = Array.Empty<object>(), indexed = true });

            var items = similar.Find(value, limit: 6).Select(s => new
            {
                id = s.PostId,
                distance = s.Distance,
                similarity = (int)Math.Round(ImageHash.Similarity(s.Distance) * 100),
                width = s.Width,
                height = s.Height,
                extra = s.IsExtra,
                preview = MediaPaths.PreviewUrl(s.Md5),
            });
            return Results.Ok(new { items, indexed = similar.IndexedCount() > 0 });
        });

        // What the form copies from the post a file is a version of: its tags, rating and source, and how big it is.
        app.MapGet("/posts/upload/parent/{id:long}", (long id, CustomPostStore store) =>
        {
            var parent = store.GetParent(id);
            if (parent is null) return Results.NotFound(new { error = $"Post #{id} is not on this device or in the {SiteConfig.Name} catalog." });
            return Results.Ok(new
            {
                id = parent.Id,
                tags = parent.Tags,
                rating = parent.Rating,
                source = parent.Source,
                width = parent.Width,
                height = parent.Height,
                local = parent.IsLocal,
                preview = parent.IsLocal && parent.Md5 is { Length: 32 } md5 ? MediaPaths.PreviewUrl(md5) : null,
            });
        });

        // Queues the staged files as posts. Each item answers on its own: a bad tag in one does not hold the others back.
        app.MapPost("/posts/upload/commit", async (CommitRequest body, CustomPostStore store, TagsRepository tags, WorkerClient worker) =>
        {
            var results = new List<object>();
            var queued = 0;
            foreach (var item in body.Items ?? [])
            {
                var token = item.Token;
                if (!CustomPostStore.IsToken(token) || !File.Exists(CustomPostStore.StagedPath(token!)))
                {
                    results.Add(new { token, error = "The file is no longer staged; add it again." });
                    continue;
                }

                if (item.Attach)
                {
                    var targets = (item.Targets ?? []).Where(t => t != 0).Distinct().Take(50).ToList();
                    if (targets.Count == 0)
                    {
                        results.Add(new { token, error = "Name the post(s) this file belongs to." });
                        continue;
                    }
                    var notHere = targets.Where(t => store.GetParent(t) is not { IsLocal: true }).ToList();
                    if (notHere.Count > 0)
                    {
                        results.Add(new { token, error = $"Post {string.Join(", ", notHere.Select(m => "#" + m))} is not on this device; a file can only be attached to a downloaded post." });
                        continue;
                    }
                    var attachExt = Path.GetExtension(token!).TrimStart('.');
                    var attachSize = new FileInfo(CustomPostStore.StagedPath(token!)).Length;
                    var queuedId = store.QueueAttach(CustomPostStore.StagedPath(token!), attachExt, attachSize, item.Source, item.Label, targets);
                    results.Add(new { token, id = queuedId });
                    queued++;
                    continue;
                }

                var normalized = CustomPostStore.NormalizeTags(item.Tags);
                var names = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var known = tags.GetTagInfo(names).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
                var unknown = names.Where(n => !known.Contains(n)).ToList();
                if (unknown.Count > 0)
                {
                    results.Add(new { token, error = $"Not a tag in the {SiteConfig.Name} catalog: {string.Join(", ", unknown)}.", unknown });
                    continue;
                }

                if (item.ParentId is { } parentId && store.GetParent(parentId) is null)
                {
                    results.Add(new { token, error = $"Parent post #{parentId} is not on this device or in the {SiteConfig.Name} catalog." });
                    continue;
                }

                var related = (item.Related ?? []).Where(r => r != 0).Distinct().Take(50).ToList();
                var missing = related.Where(r => store.GetParent(r) is null).ToList();
                if (missing.Count > 0)
                {
                    results.Add(new { token, error = $"Related post {string.Join(", ", missing.Select(m => "#" + m))} is not on this device or in the {SiteConfig.Name} catalog." });
                    continue;
                }

                var ext = Path.GetExtension(token!).TrimStart('.');
                var size = new FileInfo(CustomPostStore.StagedPath(token!)).Length;
                var id = store.Queue(CustomPostStore.StagedPath(token!), ext, size, null, item.Rating, normalized, item.Source, item.ParentId, related);
                results.Add(new { token, id });
                queued++;
            }

            if (queued > 0) await worker.NotifyAsync("import");
            return Results.Ok(new { results });
        });

        // How the queued posts are doing: waiting (no postId, no error), added (postId), or refused (error).
        app.MapGet("/posts/upload/status", (string ids, CustomPostStore store) =>
        {
            var parsed = ids.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(i => long.TryParse(i, out var n) ? n : (long?)null).Where(n => n is not null).Select(n => n!.Value).Distinct().Take(500).ToList();
            return Results.Ok(new
            {
                items = store.Get(parsed).Select(u => new
                {
                    id = u.Id,
                    postId = u.PostId,
                    error = u.Error,
                    attach = u.IsAttach,
                    targets = u.IsAttach && u.PostId is not null ? store.GetLinks(u.Id) : [],
                }),
            });
        });
    }

    private static IResult StagedResult(CustomPostStore store, string token, string md5, long size, string ext, string? name)
    {
        var duplicate = store.FindDuplicate(md5);
        // The resolution comes from the file's header, so a page with a thousand rows need not decode a thousand pictures to compare sizes.
        var dims = SimilarImages.CanHash(ext) ? CustomPostStore.ImageSize(CustomPostStore.StagedPath(token)) : null;
        return Results.Ok(new
        {
            token,
            md5,
            size,
            ext,
            name,
            width = dims?.Width,
            height = dims?.Height,
            duplicate = duplicate is null ? null : new
            {
                id = duplicate.PostId,
                local = duplicate.IsLocal,
                extra = duplicate.IsExtra,
                posts = duplicate.IsExtra ? store.ExtraPostsOf(md5) : (IReadOnlyList<long>)[duplicate.PostId],
                url = duplicate.IsLocal ? $"/posts/{duplicate.PostId}" : SiteConfig.Url("posts/" + duplicate.PostId),
            },
        });
    }
}
