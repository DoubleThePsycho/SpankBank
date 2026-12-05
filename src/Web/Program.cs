using SpankBank.Core;
using SpankBank.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.FileProviders;
using SpankBank.Data.Downloads;
using SpankBank.Data.Import;
using SpankBank.Data.Repositories;
using SpankBank.Web.Services;

SiteConfig.ConfigureFromEnvironment(); // fails at start without SITE_HOST

var builder = WebApplication.CreateBuilder(args);

var paths = SpankBankPaths.Current.Databases();
DatabaseInitializer.Initialize(paths);

// Keep the key ring outside the container, or every redeploy invalidates the antiforgery tokens of open pages.
Directory.CreateDirectory(SpankBankPaths.Current.KeysDir);
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(SpankBankPaths.Current.KeysDir))
    .SetApplicationName("SpankBank");
// Per-site cookie names: two instances on one address (different ports) share cookies, see SiteCookies.
builder.Services.AddAntiforgery(options => options.Cookie.Name = SiteCookies.Current.Antiforgery);
builder.Services.Configure<Microsoft.AspNetCore.Mvc.CookieTempDataProviderOptions>(
    options => options.Cookie.Name = SiteCookies.Current.TempData);
builder.Services.AddRazorPages(options => options.Conventions.AddPageRoute("/Posts/Index", "/posts/favorites")) // the listing, narrowed to favorites
    .AddMvcOptions(options => options.Filters.Add<WatchChangeNotifier>());
builder.Services.AddHttpClient<WorkerClient>(client =>
{
    // This instance's worker (its command server, only reachable on the compose network), e.g. http://worker:8081/.
    // No service-name default: a second web app that forgot it must not wake the first instance's worker.
    client.BaseAddress = new Uri(Environment.GetEnvironmentVariable("WORKER_URL") ?? "http://localhost:8081/");
    client.Timeout = TimeSpan.FromSeconds(3);
});
builder.Services.AddSingleton(paths);
builder.Services.AddSingleton(new PostsRepository(paths.ServerDatabasePath));
builder.Services.AddSingleton(new DownloadedPostSearch(paths));
builder.Services.AddSingleton(new LocalTagCounts(paths));
builder.Services.AddSingleton(new CatalogBrowser(paths.ServerDatabasePath));
builder.Services.AddSingleton(new DownloadedPostsRepository(paths.DeviceDatabasePath));
builder.Services.AddSingleton<SpankBank.Web.Services.DTextRenderer>();
builder.Services.AddSingleton(new TagsRepository(paths.ServerDatabasePath));
var watchesRepository = new WatchesRepository(paths.AppDatabasePath, paths.ServerDatabasePath);
builder.Services.AddSingleton(watchesRepository);
builder.Services.AddSingleton(new DownloadStore(paths));
builder.Services.AddSingleton(sp => new SpankBank.Data.Downloads.LocalImportStore(paths, sp.GetRequiredService<DownloadStore>()));
builder.Services.AddSingleton(sp => new SpankBank.Data.Downloads.CustomPostStore(paths, sp.GetRequiredService<DownloadStore>()));
builder.Services.AddSingleton(new SpankBank.Data.Downloads.ExtraFilesStore(paths));
builder.Services.AddSingleton(new SpankBank.Data.Downloads.SimilarImages(paths));
builder.Services.AddSingleton<SpankBank.Data.Downloads.RemoteFileFetcher>();
builder.Services.AddSingleton(new ImportChecker(paths));
builder.Services.AddSingleton<DeletionReasonLookup>(); // the importer's check asks the site why deleted posts were deleted
var settingsRepository = new SettingsRepository(paths.AppDatabasePath);
builder.Services.AddSingleton(settingsRepository);
builder.Services.AddSingleton(new ThemeSettings(settingsRepository));
builder.Services.AddSingleton(new FavoritesRepository(paths.AppDatabasePath));
builder.Services.AddSingleton(new SpankBank.Data.Blacklist.BlacklistRepository(paths.AppDatabasePath));
var binStore = new SpankBank.Data.RubbishBin.BinStore(paths);
builder.Services.AddSingleton(binStore);
builder.Services.AddSingleton(new ArtistPostRemoval(paths, binStore));
builder.Services.AddSingleton(new StrayPosts(paths, binStore));
builder.Services.AddSingleton(new FavoriteFolders(paths.AppDatabasePath));
builder.Services.AddSingleton(new ImportHistoryRepository(paths.AppDatabasePath));

var app = builder.Build();

// Marker tags (unknown_artist...) are not artists; drop any watch on one that was added before they were excluded.
var removedMarkers = watchesRepository.RemoveNonArtistWatches();
if (removedMarkers.Count > 0)
    app.Logger.LogWarning("Removed watches on marker tags that are not artists: {Tags}", string.Join(", ", removedMarkers));
var removedMarkerPools = watchesRepository.RemovePoolsOfNonArtists();
if (removedMarkerPools > 0)
    app.Logger.LogWarning("Removed {Count} pool watches that were added for marker tags treated as artists.", removedMarkerPools);

// A browser request that ends in an error status without a page of its own (an unknown address, a missing post) gets the
// error page inside the normal layout, so the menu still works. Files, scripts and JSON calls keep their plain status.
app.UseWhen(
    context => (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
        && context.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase)
        && !context.Request.Path.StartsWithSegments("/media") && !context.Request.Path.StartsWithSegments("/dist"),
    branch => branch.UseStatusCodePagesWithReExecute("/error", "?code={0}"));

// The rubbish bin lives in <media>/.bin; nothing below a dot folder is served.
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/media") && context.Request.Path.Value!.Contains("/."))
        context.Response.StatusCode = StatusCodes.Status404NotFound;
    else
        await next();
});
app.UseStaticFiles();

// Downloaded files, read-only. The folder exists once the compose volume is mounted.
if (Directory.Exists(SpankBankPaths.Current.MediaDir))
{
    // .swf is not in ASP.NET's list of known types, and unknown types are not served.
    var mediaTypes = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
    mediaTypes.Mappings[".swf"] = "application/x-shockwave-flash";
    app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(SpankBankPaths.Current.MediaDir), RequestPath = "/media", ContentTypeProvider = mediaTypes });
}
// Routing starts here, after the error-page middleware above: re-executing a request for the error page must route it again.
app.UseRouting();
app.MapRazorPages();

// Favorites. PUT/DELETE with no body: a cross-site page cannot send them without a CORS preflight.
app.MapPut("/favorites/{id:long}", (long id, DownloadedPostsRepository posts, FavoritesRepository favorites) =>
{
    if (!posts.Exists(id)) return Results.NotFound();
    favorites.Add(id);
    return Results.Ok(new { favorited = true });
});
app.MapDelete("/favorites/{id:long}", (long id, FavoritesRepository favorites) =>
{
    favorites.Remove(id);
    return Results.Ok(new { favorited = false });
});

// Delete mode: moves a local post to the rubbish bin (the worker moves the files). Off unless enabled in Settings.
app.MapDelete("/posts/{id:long}", async (long id, SettingsRepository settings, SpankBank.Data.RubbishBin.BinStore bin, FavoritesRepository favorites, WorkerClient worker) =>
{
    if (settings.Get(WorkerSettingsKeys.DeleteModeEnabled) != "true")
        return Results.Json(new { message = "Delete mode is off. Turn it on in Settings." }, statusCode: 403);
    if (!bin.RequestDelete(id)) return Results.NotFound();
    favorites.Remove(id); // a binned post is no longer a favorite; restoring does not bring the star back
    await worker.NotifyAsync("bin");
    return Results.Ok(new { deleted = true });
});

// Importing files from the user's PC (Status > Downloads). First the page sends the ids it parsed from the file names and
// gets a verdict for each, so only wanted files are uploaded: a post is wanted when the site deleted it (or it is lost) and
// this device does not have it. With "skip inferior versions" on, deleted posts whose reason is not stored yet are looked up first.
app.MapPost("/status/downloads/check", async (ImportCheckRequest body, ImportChecker checker, SettingsRepository settings, DeletionReasonLookup lookup, DownloadStore store, CancellationToken cancel) =>
{
    var ids = (body.Ids ?? []).Distinct().Take(500).ToList();
    var skipInferior = settings.Get(WorkerSettingsKeys.DownloadSkipInferiorDeleted) == "true";
    var results = checker.Check(ids, skipInferior);

    if (skipInferior)
    {
        var unknown = results.Values.Where(r => r.Verdict == ImportVerdict.ReasonUnknown).Select(r => r.PostId).ToList();
        foreach (var batch in unknown.Chunk(DeletionReasonLookup.PostsPerRequest))
        {
            var found = await lookup.LookUpAsync(batch, cancel);
            if (found is null) break; // the site asked us to wait: those stay "reason not known yet" and are left out
            store.SaveDeletionReasons(found);
        }
        if (unknown.Count > 0) results = checker.Check(ids, skipInferior);
    }

    return Results.Ok(new { results = results.Values.Select(r => new { id = r.PostId, verdict = r.Verdict.ToString(), message = r.Message }) });
});

// One uploaded file (the raw request body) for a post the check called wanted. The body is staged under <data>/uploads with its
// MD5 worked out on the way; the worker files it under the media root (the web app never writes there).
app.MapPost("/status/downloads/import/{id:long}", async (long id, HttpRequest request, ImportChecker checker, SettingsRepository settings, LocalImportStore imports, WorkerClient worker, CancellationToken cancel) =>
{
    var fileName = Uri.UnescapeDataString(request.Headers["X-File-Name"].ToString());
    var ext = LocalImportStore.NormalizeExtension(fileName);
    if (ext is null) return Results.Json(new { error = "Not a file type " + SiteConfig.Name + " hosts (jpg, png, gif, webp, webm, mp4, swf)." }, statusCode: 400);

    var check = checker.Check([id], settings.Get(WorkerSettingsKeys.DownloadSkipInferiorDeleted) == "true")[id];
    if (check.Verdict != ImportVerdict.Wanted)
        return Results.Json(new { verdict = check.Verdict.ToString(), error = check.Message }, statusCode: 409);
    var catalogMd5 = check.Md5;

    if (request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        limit.MaxRequestBodySize = null; // videos are big

    var folder = SpankBankPaths.Current.UploadsDir;
    Directory.CreateDirectory(folder);
    var staged = Path.Combine(folder, $"{id}-{Guid.NewGuid():N}.{ext}");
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

    var earlier = imports.GetAll().FirstOrDefault(i => i.PostId == id);
    imports.Queue(id, staged, md5, ext, size, Path.GetFileName(fileName));
    if (earlier is not null && earlier.StagedPath != staged) { try { File.Delete(earlier.StagedPath); } catch (IOException) { } }
    await worker.NotifyAsync("import");
    return Results.Ok(new { id, original = LocalImportStore.IsOriginal(md5, catalogMd5), md5 });
});

app.MapCustomUploads();

// Thumbnails of binned posts, read from <media>/.bin (the media folder's static route never serves dot folders).
app.MapGet("/bin/preview/{id:long}", (long id, SpankBank.Data.RubbishBin.BinStore bin) =>
{
    var post = bin.Get(id);
    if (post is null || post.Md5.Length != 32) return Results.NotFound();
    foreach (var root in new[] { Path.Combine(SpankBankPaths.Current.MediaDir, SpankBank.Data.RubbishBin.BinStore.BinFolder), SpankBankPaths.Current.MediaDir })
    {
        var preview = MediaPaths.Preview(root, post.Md5);
        if (File.Exists(preview)) return Results.File(preview, "image/jpeg");
    }
    return Results.NotFound();
});

// Favorite folders. JSON in, JSON out; a broken rule answers 422 with a message for the user.
IResult Folder(Func<object> action)
{
    try { return Results.Ok(action()); }
    catch (FavoriteFolderException e) { return Results.Json(new { message = e.Message }, statusCode: 422); }
}
app.MapPost("/favorite_folders", (FolderRequest body, FavoriteFolders folders) => Folder(() => folders.Create(body.Name, body.ParentId)));
app.MapMethods("/favorite_folders/{id:long}", ["PATCH"], (long id, FolderRequest body, FavoriteFolders folders) => Folder(() => folders.Rename(id, body.Name)));
app.MapPost("/favorite_folders/{id:long}/move", (long id, FolderRequest body, FavoriteFolders folders) => Folder(() => folders.Move(id, body.ParentId)));
app.MapDelete("/favorite_folders/{id:long}", (long id, FavoriteFolders folders) => Folder(() => new { parent_id = folders.Delete(id) }));
app.MapPost("/favorites/{id:long}/move", (long id, FolderRequest body, FavoriteFolders folders) => Folder(() => { folders.MovePost(id, body.FolderId); return new { id, folder_id = body.FolderId }; }));

// e621ng-compatible tag autocomplete (js/components/autocomplete/providers/TagProvider.ts).
app.MapGet("/tags/autocomplete.json", (HttpContext http, TagsRepository tags, LocalTagCounts localCounts) =>
{
    var term = http.Request.Query["search[name_matches]"].ToString();
    int? category = int.TryParse(http.Request.Query["search[category]"], out var c) ? c : null;
    var found = tags.Autocomplete(term, category);
    var local = localCounts.Get(found.Select(t => t.Name));
    return Results.Json(found.Select(t => new
    {
        id = t.Id,
        name = t.Name,
        post_count = t.PostCount,
        local_count = local.GetValueOrDefault(t.Name),
        category = t.Category,
        antecedent_name = t.AntecedentName,
    }));
});

// Used to enable the "add character" button only for a tag that exists.
app.MapGet("/tags/exists.json", (string name, int? category, WatchesRepository watches) =>
    Results.Json(new { exists = category == 4 && watches.IsCharacterTag(WatchesRepository.Normalize(name)) }));

// Live progress for the Status page, relayed from the worker.
app.MapGet("/status/progress", async (WorkerClient worker) =>
    await worker.GetProgressJsonAsync() is { } json
        ? Results.Content(json, "application/json")
        : Results.Json(new { online = false }));

// Count the local tags now, in the background, so the first page that shows them does not wait.
_ = Task.Run(() => app.Services.GetRequiredService<LocalTagCounts>().Warm());

app.Run();

/// <summary>The JSON body of the folder endpoints; each endpoint reads the fields it needs.</summary>
internal sealed record ImportCheckRequest(long[]? Ids);

internal sealed record FolderRequest(
    [property: System.Text.Json.Serialization.JsonPropertyName("name")] string? Name = null,
    [property: System.Text.Json.Serialization.JsonPropertyName("parent_id")] long? ParentId = null,
    [property: System.Text.Json.Serialization.JsonPropertyName("folder_id")] long? FolderId = null);
