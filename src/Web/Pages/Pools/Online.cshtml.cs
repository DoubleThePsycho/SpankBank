using Microsoft.AspNetCore.Mvc.RazorPages;
using SpankBank.Core.Models;
using SpankBank.Data.Repositories;
using SpankBank.Web.Services;

namespace SpankBank.Web.Pages.Pools;

public class OnlineModel : PageModel
{
    public const int PageSize = 50;

    private readonly CatalogBrowser _catalog;
    private readonly WatchesRepository _watches;

    public OnlineModel(CatalogBrowser catalog, WatchesRepository watches)
    {
        _catalog = catalog;
        _watches = watches;
    }

    public PoolQuery Query { get; private set; } = PoolQuery.From(new Microsoft.AspNetCore.Http.QueryCollection());
    public int PageNumber { get; private set; } = 1;
    public int LastPage { get; private set; } = 1;
    public Page<PoolRow> Result { get; private set; } = new([], 0);
    public HashSet<string> Watched { get; private set; } = [];

    public void OnGet()
    {
        Query = PoolQuery.From(Request.Query);
        PageNumber = int.TryParse(Request.Query["page"], out var page) && page > 0 ? page : 1;

        bool? active = Query.Status == "active" ? true : Query.Status == "inactive" ? false : null;
        Result = _catalog.SearchPools(Query.Name, Query.Description, Query.Category, active, Query.Order, PageNumber, PageSize);
        LastPage = (int)Math.Max(1, (Result.Total + PageSize - 1) / PageSize);
        if (PageNumber > LastPage)
        {
            PageNumber = LastPage;
            Result = _catalog.SearchPools(Query.Name, Query.Description, Query.Category, active, Query.Order, PageNumber, PageSize);
        }
        Watched = _watches.WatchedSources(WatchedItemType.Pool);
    }

    public string PageUrl(int page) => $"/pools/online?page={page}{Query.Extra(PoolScope.Online)}";
}
