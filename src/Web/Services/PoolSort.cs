using Microsoft.AspNetCore.Http;

namespace SpankBank.Web.Services;

/// <summary>
/// The sort links of every pool list and gallery, defined once: the layout (<c>_PoolListLayout</c>) draws them in the page header
/// from the page's <see cref="ListView"/>. Local pools sort by the list's columns, online pools by e621's orders; Type is a
/// search filter, not an order. The tables still sort by their column headers (which also have Artist, Type and Status).
/// </summary>
public static class PoolSort
{
    private static readonly CardSortKey[] LocalKeys =
    [
        new("id", "Created", Title: "When the pool was made"), new("updated", "Updated", Title: "When the pool last changed"), new("name", "Name"),
        new("pages", "# Online", Title: "Pages in the pool on the site"), new("local", "# Local", Title: "Pages on this device"),
    ];

    // "created" and "count" are the online names of the local Created and # Online.
    private static readonly CardSortKey[] OnlineKeys =
    [
        new("created", "Created", Title: "When the pool was made"), new("updated", "Updated", Title: "When the pool last changed"), new("name", "Name"),
        new("count", "# Online", Title: "Pages in the pool"),
    ];

    public static CardSortBarModel Bar(PoolScope scope, ListView view) => new(view, scope == PoolScope.Local ? LocalKeys : OnlineKeys);

    /// <summary>The order of a local list or gallery: the last updated first unless a sort link says otherwise.</summary>
    public static ListView Local(string path, IQueryCollection query, PoolQuery pools, int page)
        => new(path, query["sort"], query["dir"], page, "updated", defaultDescending: true, extraQuery: pools.Extra(PoolScope.Local));

    /// <summary>The order of an online list or gallery: a sort link's <c>sort</c>, else the search form's Order select.</summary>
    public static ListView Online(string path, IQueryCollection query, PoolQuery pools, int page)
    {
        string? sort = query["sort"];
        if (!PoolQuery.OnlineOrders.Contains(sort)) sort = pools.Order;
        return new(path, sort, query["dir"], page, "updated", defaultDescending: true, extraQuery: pools.Extra(PoolScope.Online, withOrder: false));
    }
}
