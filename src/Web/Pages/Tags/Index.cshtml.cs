using Microsoft.AspNetCore.Mvc.RazorPages;
using SpankBank.Data.Repositories;
using SpankBank.Web.Services;

namespace SpankBank.Web.Pages.Tags;

public class IndexModel : PageModel
{
    public const int PageSize = 75;

    private readonly CatalogBrowser _catalog;
    private readonly LocalTagCounts _localCounts;
    private IReadOnlyDictionary<string, int> _local = new Dictionary<string, int>();

    public IndexModel(CatalogBrowser catalog, LocalTagCounts localCounts)
    {
        _catalog = catalog;
        _localCounts = localCounts;
    }

    /// <summary>How many posts on this device carry the tag.</summary>
    public int LocalCount(string tag) => _local.GetValueOrDefault(tag);

    // e621's categories in the order its search form lists them.
    public static readonly (int Id, string Name)[] Categories =
        [(0, "General"), (1, "Artist"), (3, "Copyright"), (4, "Character"), (5, "Species"), (6, "Invalid"), (7, "Meta"), (8, "Lore")];

    public string? Name { get; private set; }
    public int? Category { get; private set; }
    public ListView View { get; private set; } = new("/tags", null, null, 1, "local", true);
    public bool ShowEmpty { get; private set; }

    /// <summary>The folded search form is open while a search is active.</summary>
    public bool SearchActive => !string.IsNullOrWhiteSpace(Name) || Category is not null || ShowEmpty;
    public int PageNumber { get; private set; } = 1;
    public int LastPage { get; private set; } = 1;
    public Page<TagRow> Result { get; private set; } = new([], 0);

    public void OnGet()
    {
        var query = Request.Query;
        Name = query["name"].ToString();
        Category = int.TryParse(query["category"], out var category) ? category : null;
        ShowEmpty = query["empty"] == "1";
        PageNumber = int.TryParse(query["page"], out var page) && page > 0 ? page : 1;

        // Headers sort by local count (the default), name, category, id or online count.
        var sort = query["sort"].ToString();
        if (sort is not ("local" or "name" or "category" or "id" or "posts")) sort = "local";
        View = new ListView("/tags", sort, query["dir"], PageNumber, "local", true, ListQuery());

        Result = Search();
        LastPage = (int)Math.Max(1, (Result.Total + PageSize - 1) / PageSize);
        if (PageNumber > LastPage)
        {
            PageNumber = LastPage;
            Result = Search();
            View = new ListView("/tags", View.Sort, View.Descending ? "desc" : "asc", PageNumber, "local", true, ListQuery());
        }
        _local = _localCounts.Get(Result.Rows.Select(r => r.Name));
    }

    private Page<TagRow> Search() => View.Sort == "local"
        ? _catalog.SearchTagsByLocalCount(Name, Category, View.Descending, !ShowEmpty, PageNumber, PageSize, _localCounts.All())
        : _catalog.SearchTags(Name, Category, View.Sort, View.Descending, hideEmpty: !ShowEmpty, PageNumber, PageSize);

    private string ListQuery() => $"&name={Uri.EscapeDataString(Name ?? "")}&category={Category}" + (ShowEmpty ? "&empty=1" : "");

    public string PageUrl(int page) => View.PageUrl(page);
}
