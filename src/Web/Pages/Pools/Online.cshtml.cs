using Microsoft.AspNetCore.Mvc.RazorPages;
using SpankBank.Core.Models;
using SpankBank.Data;
using SpankBank.Data.Repositories;
using SpankBank.Web.Services;

namespace SpankBank.Web.Pages.Pools;

public class OnlineModel : PageModel
{
    private readonly CatalogBrowser _catalog;
    private readonly WatchesRepository _watches;
    private readonly SettingsRepository _settings;

    public OnlineModel(CatalogBrowser catalog, WatchesRepository watches, SettingsRepository settings)
    {
        _catalog = catalog;
        _watches = watches;
        _settings = settings;
    }

    /// <summary>Rows per page: the "Rows per page" setting, like the other lists.</summary>
    private int PageSize => ListView.PageSize(_settings.Get(WorkerSettingsKeys.ListPageSize));

    public ListView View { get; private set; } = new("/pools/online", null, null, 1, "updated", true);
    public PoolQuery Query { get; private set; } = PoolQuery.From(new Microsoft.AspNetCore.Http.QueryCollection());
    public int PageNumber { get; private set; } = 1;
    public int LastPage { get; private set; } = 1;
    public Page<PoolRow> Result { get; private set; } = new([], 0);
    public HashSet<string> Watched { get; private set; } = [];

    public void OnGet()
    {
        Query = PoolQuery.From(Request.Query);
        PageNumber = int.TryParse(Request.Query["page"], out var page) && page > 0 ? page : 1;
        View = PoolSort.Online("/pools/online", Request.Query, Query, PageNumber);

        bool? active = Query.Status == "active" ? true : Query.Status == "inactive" ? false : null;
        Result = _catalog.SearchPools(Query.Name, Query.Description, Query.Category, active, View.Sort, PageNumber, PageSize, View.Descending);
        LastPage = (int)Math.Max(1, (Result.Total + PageSize - 1) / PageSize);
        if (PageNumber > LastPage)
        {
            PageNumber = LastPage;
            Result = _catalog.SearchPools(Query.Name, Query.Description, Query.Category, active, View.Sort, PageNumber, PageSize, View.Descending);
        }
        Watched = _watches.WatchedSources(WatchedItemType.Pool);
    }

    public string PageUrl(int page) => View.PageUrl(page);
}
