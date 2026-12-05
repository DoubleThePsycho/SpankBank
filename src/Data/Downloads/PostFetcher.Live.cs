using System.Net;
using SpankBank.Core;

namespace SpankBank.Data.Downloads;

public sealed partial class PostFetcher
{
    // The API is only for targeted questions like this one: at most one a second, and a 429 stops them for a while.
    private readonly RateGate _site = new(TimeSpan.FromSeconds(1));
    private DateTimeOffset _siteBlockedUntil = DateTimeOffset.MinValue;

    /// <summary>
    /// Asks the site about one post. Null when it could not be asked (rate limit, network, an answer from another host); a post the
    /// site does not know at all counts as deleted.
    /// </summary>
    private async Task<LivePostInfo?> LookUpLiveAsync(long postId, CancellationToken cancellationToken)
    {
        if (DateTimeOffset.UtcNow < _siteBlockedUntil) return null;
        await _site.WaitAsync(cancellationToken);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var response = await _http.GetAsync($"https://{SiteConfig.Host}/posts/{postId}.json", timeout.Token);
            if (response.RequestMessage?.RequestUri is { } final && !final.Host.Equals(SiteConfig.Host, StringComparison.OrdinalIgnoreCase))
                return null; // the site redirected elsewhere: not ours to believe
            if (response.StatusCode == HttpStatusCode.NotFound)
                return new LivePostInfo(Deleted: true, null, null, null, null, null);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                _siteBlockedUntil = DateTimeOffset.UtcNow.AddMinutes(5);
                Notice?.Invoke($"{SiteConfig.Name} asked us to slow down; its API is left alone for 5 minutes.");
                return null;
            }
            if (!response.IsSuccessStatusCode) return null;
            return LivePostInfo.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// The CDN has no file for a post the export calls live: it was probably replaced (new md5) or deleted after the export was
    /// made. The API says which, and gives the new file.
    /// </summary>
    private async Task<FetchOutcome?> FetchReplacedAsync(CatalogPost post, string mediaRoot, CancellationToken cancellationToken, Action<long, long?>? onProgress)
    {
        var live = await LookUpLiveAsync(post.Id, cancellationToken);
        if (live is null)
            return new FetchOutcome(FetchResult.Deferred, $"The file is gone, and {SiteConfig.Name} could not be asked why; trying again later.", DateTimeOffset.UtcNow.AddHours(1));
        if (live.Deleted)
            return null; // deleted since the export: on to the sources and the archive

        if (live.Md5 is null || live.Md5 == post.Md5)
            return new FetchOutcome(FetchResult.Deferred, "The file is gone but the post is not deleted; trying again later.", DateTimeOffset.UtcNow.AddHours(6));

        var actual = post with
        {
            Md5 = live.Md5, Ext = live.Ext ?? post.Ext,
            Width = live.Width ?? post.Width, Height = live.Height ?? post.Height, FileSize = live.FileSize ?? post.FileSize,
        };
        var path = MediaPaths.Original(mediaRoot, actual.Md5, actual.Ext);
        var download = await DownloadAsync($"{StaticHost}/data/{actual.Md5[..2]}/{actual.Md5[2..4]}/{actual.Md5}.{actual.Ext}",
            path, actual.Md5, jpegOnly: false, StallTimeout, cancellationToken, onProgress: onProgress);
        switch (download.Kind)
        {
            case DownloadKind.Ok:
                await TryDownloadPreviewAsync(actual, mediaRoot, cancellationToken);
                return new FetchOutcome(FetchResult.Downloaded, $"Downloaded from {SiteConfig.Name} (the post was replaced after the export).", Actual: actual);
            case DownloadKind.NotFound:
                return new FetchOutcome(FetchResult.Deferred, "The replacement file is not on the CDN yet; trying again later.", DateTimeOffset.UtcNow.AddHours(1));
            default:
                return new FetchOutcome(FetchResult.Failed, download.Detail);
        }
    }
}
