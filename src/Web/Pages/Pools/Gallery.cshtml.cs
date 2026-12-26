using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SpankBank.Core;
using SpankBank.Core.Models;
using SpankBank.Data;
using SpankBank.Data.Downloads;
using SpankBank.Data.Repositories;
using SpankBank.Web.Services;

namespace SpankBank.Web.Pages.Pools;

/// <summary>One cover picture per pool: the watched pools ("local") or a search of every pool on e621 ("online").</summary>
public class GalleryModel : PageModel
{
    private readonly CatalogBrowser _catalog;
    private readonly WatchesRepository _watches;
    private readonly DownloadedPostSearch _downloaded;
    private readonly SettingsRepository _settings;

    public GalleryModel(CatalogBrowser catalog, WatchesRepository watches, DownloadedPostSearch downloaded, SettingsRepository settings)
    {
        _catalog = catalog;
        _watches = watches;
        _downloaded = downloaded;
        _settings = settings;
    }

    /// <summary>Cards per page: the "Rows per page" setting, like the lists.</summary>
    private int PageSize => ListView.PageSize(_settings.Get(WorkerSettingsKeys.ListPageSize));

    /// <param name="Missing">Pages of a local pool that are not on this device.</param>
    /// <param name="NoneHere">No page is on this device.</param>
    /// <param name="Stuck">No page is on this device and none is left to fetch (every one is lost or unwanted).</param>
    public sealed record Card(long Id, string Name, string Category, int PostCount, string? CoverUrl, string Caption, int Missing = 0, bool NoneHere = false, bool Stuck = false, string? CaptionTitle = null);

    public string Scope { get; private set; } = Routes.Local;
    public bool IsLocal => Scope == Routes.Local;
    public IReadOnlyList<Card> Cards { get; private set; } = [];
    public long Total { get; private set; }
    public int PageNumber { get; private set; } = 1;
    public int LastPage { get; private set; } = 1;

    public PoolQuery Query { get; private set; } = PoolQuery.From(new Microsoft.AspNetCore.Http.QueryCollection());

    /// <summary>The order of the gallery (the sort links; last updated first unless chosen) and its paging links.</summary>
    public ListView View { get; private set; } = new("/pools/local/gallery", null, null, 1, "updated", true);
    public int DisabledCount { get; private set; }

    // Shown by the shared layout; the Add pool dialog (local scope) comes back here with its answer.
    [TempData] public string? Message { get; set; }
    [TempData] public string? Error { get; set; }

    public IActionResult OnGet(string scope)
    {
        if (scope is not (Routes.Local or Routes.Online)) return NotFound();
        Scope = scope;
        Query = PoolQuery.From(Request.Query);
        PageNumber = int.TryParse(Request.Query["page"], out var page) && page > 0 ? page : 1;

        View = IsLocal ? PoolSort.Local("/pools/local/gallery", Request.Query, Query, PageNumber)
                       : PoolSort.Online("/pools/online/gallery", Request.Query, Query, PageNumber);
        if (IsLocal) LoadLocal(); else LoadOnline();
        LastPage = (int)Math.Max(1, (Total + PageSize - 1) / PageSize);
        return Page();
    }

    private void LoadLocal()
    {
        // The same pools, search, order and paging as the list, shown as covers.
        var found = _watches.GetPoolPage(View.Sort, View.Descending, PageNumber, PageSize, Query.ShowDisabled, Query.Name, Query.Artist, Query.Pages, Query.Category);
        Total = found.Total;
        DisabledCount = _watches.CountDisabledPools();
        PageNumber = Math.Min(PageNumber, found.LastPage);
        if (PageNumber != found.Page) found = _watches.GetPoolPage(View.Sort, View.Descending, PageNumber, PageSize, Query.ShowDisabled, Query.Name, Query.Artist, Query.Pages, Query.Category);

        var cards = new List<Card>();
        foreach (var item in found.Items)
        {
            var watch = item.Entry;
            var details = long.TryParse(watch.SourceValue, out var id) ? _catalog.GetPool(id) : null;
            var ids = details?.PostIds ?? [];
            var onDevice = ids.Count == 0 ? new Dictionary<long, PostListItem>() : _downloaded.GetPosts(ids).ToDictionary(p => p.Id);
            var cover = ids.Where(onDevice.ContainsKey).Select(i => onDevice[i]).FirstOrDefault();
            cards.Add(new Card(
                long.TryParse(watch.SourceValue, out var poolId) ? poolId : 0, watch.DisplayName, watch.Pool?.Category ?? "",
                ids.Count, cover is null ? null : Posts.IndexModel.PreviewUrl(cover),
                $"{onDevice.Count}/{ids.Count}",
                CaptionTitle: $"{onDevice.Count} of {ids.Count} pages are on this device",
                Missing: Math.Max(0, ids.Count - onDevice.Count), NoneHere: ids.Count > 0 && onDevice.Count == 0, Stuck: ids.Count > 0 && onDevice.Count == 0 && item.Stats.IsStuck(ids.Count)));
        }
        Cards = cards;
    }

    private void LoadOnline()
    {
        bool? active = Query.Status == "active" ? true : Query.Status == "inactive" ? false : null;
        var result = _catalog.SearchPools(Query.Name, Query.Description, Query.Category, active, View.Sort, PageNumber, PageSize, View.Descending);
        Total = result.Total;
        var lastPage = (int)Math.Max(1, (Total + PageSize - 1) / PageSize);
        if (PageNumber > lastPage)
        {
            PageNumber = lastPage;
            result = _catalog.SearchPools(Query.Name, Query.Description, Query.Category, active, View.Sort, PageNumber, PageSize, View.Descending);
        }

        var covers = _catalog.CoverMd5s(result.Rows.Select(r => r.Id).ToList());
        var watched = _watches.WatchedSources(WatchedItemType.Pool);
        Cards = result.Rows.Select(r => new Card(
            r.Id, r.Name.Replace('_', ' '), r.Category, r.PostCount,
            covers.TryGetValue(r.Id, out var md5) ? SiteConfig.StaticUrl($"data/preview/{md5[..2]}/{md5[2..4]}/{md5}.jpg") : null,
            $"{r.PostCount:N0} posts{(watched.Contains(r.Id.ToString()) ? " · local" : "")}")).ToList();
    }

    public string PageUrl(int page) => View.PageUrl(page);
}
