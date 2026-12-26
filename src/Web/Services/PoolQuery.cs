using Microsoft.AspNetCore.Http;

namespace SpankBank.Web.Services;

/// <summary>Which pools a list page shows: this device's watched pools, e621's pools, or the suggestions waiting for a decision.</summary>
public enum PoolScope { Local, Online, Suggested }

/// <summary>
/// The search fields of the pool pages, read from the query string in one place (the local and online lists and galleries all
/// use it), plus the paging-link tail and whether a search is in effect. Local pools use Name, Artist, Pages and Category, online pools Name,
/// Description, Status, Category and Order.
/// </summary>
public sealed class PoolQuery
{
    public string Name { get; private init; } = "";
    public string Artist { get; private init; } = "";
    public string Description { get; private init; } = "";
    /// <summary>Local pools: by the pages on this device (partial, none or stuck), see <c>WatchPostStats.MatchesPages</c>; null = any.</summary>
    public string? Pages { get; private init; }
    public string? Category { get; private init; }
    public string? Status { get; private init; }
    public string Order { get; private init; } = "updated";
    /// <summary>Local pools: also list the disabled ones (<c>?show=disabled</c>).</summary>
    public bool ShowDisabled { get; private init; }

    /// <summary>The online orders the gallery's sort links offer (they use the list's <c>sort</c>/<c>dir</c> address; the search form's Order select still works).</summary>
    public static readonly string[] OnlineOrders = ["updated", "created", "name", "count"];

    public static PoolQuery From(IQueryCollection query) => new()
    {
        Name = query["name"].ToString().Trim(),
        Artist = query["artist"].ToString().Trim(),
        Description = query["description"].ToString().Trim(),
        Pages = query["pages"].ToString() is "partial" or "none" or "stuck" ? query["pages"].ToString() : null,
        Category = query["category"].ToString() is "series" or "collection" ? query["category"].ToString() : null,
        Status = query["status"].ToString() is "active" or "inactive" ? query["status"].ToString() : null,
        Order = query["order"].ToString() is "name" or "created" or "count" ? query["order"].ToString() : "updated",
        ShowDisabled = query["show"] == "disabled",
    };

    /// <summary>Any filter (or a non-default order) is in effect: the folded search form starts open.</summary>
    public bool Active(PoolScope scope) => scope switch
    {
        PoolScope.Local => Name.Length > 0 || Artist.Length > 0 || Pages is not null || Category is not null,
        PoolScope.Online => Name.Length > 0 || Description.Length > 0 || Category is not null || Status is not null || Order != "updated",
        _ => false,
    };

    /// <summary>The search part of a paging link ("&amp;name=..."), so the next page keeps the search.</summary>
    public string Extra(PoolScope scope, bool withOrder = true)
    {
        static string Part(string key, string? value) => string.IsNullOrEmpty(value) ? "" : $"&{key}={Uri.EscapeDataString(value)}";
        return scope switch
        {
            PoolScope.Local => (ShowDisabled ? "&show=disabled" : "") + Part("name", Name) + Part("artist", Artist) + Part("pages", Pages) + Part("category", Category),
            PoolScope.Online => Part("name", Name) + Part("description", Description) + Part("category", Category) + Part("status", Status) + (Order == "updated" || !withOrder ? "" : Part("order", Order)),
            _ => "",
        };
    }
}

/// <summary>
/// What the shared pool list layout (<c>Pages/Shared/_PoolListLayout.cshtml</c>) needs from a page: set as <c>ViewData["PoolList"]</c>.
/// </summary>
/// <param name="View">The list's sorting: the layout draws the sort links from it in the header, and the local search form keeps it.</param>
/// <param name="PageId">The id of the inner div (the galleries use "gallery").</param>
public sealed record PoolListFrame(PoolScope Scope, string Title, PoolQuery Query, string? Message = null, string? Error = null,
    ListView? View = null, int DisabledCount = 0, string PageId = "index")
{
    /// <summary>Pools are added to this device, so only the pages of local pools offer "Add pool".</summary>
    public bool CanAdd => Scope == PoolScope.Local;

    /// <summary>The suggestions list has nothing to search.</summary>
    public bool HasSearch => Scope != PoolScope.Suggested;

    public bool SearchActive => Query.Active(Scope);
}
