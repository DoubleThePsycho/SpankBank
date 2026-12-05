using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SpankBank.Core.Models;
using SpankBank.Data;
using SpankBank.Data.Repositories;
using SpankBank.Web.Pages.Watches;
using SpankBank.Web.Services;

namespace SpankBank.Web.Pages.Pools;

public partial class LocalModel : WatchPageModel
{
    private readonly SettingsRepository _settings;

    public LocalModel(WatchesRepository watches, SettingsRepository settings) : base(watches) => _settings = settings;

    protected override WatchedItemType ItemType => WatchedItemType.Pool;
    protected override string ModalBodyPartial => "_PoolModalBody";

    public WatchPage<WatchedPoolItem> Pools { get; private set; } = new([], 0, 1, 1);
    public ListView View { get; private set; } = new("/pools/local", null, null, 1, "id", true);
    public PoolQuery Query { get; private set; } = PoolQuery.From(new QueryCollection());
    public int DisabledCount { get; private set; }

    public void OnGet(string? sort = null, string? dir = null)
    {
        Query = PoolQuery.From(Request.Query);
        View = new ListView("/pools/local", sort, dir, int.TryParse(Request.Query["page"], out var page) ? page : 1, defaultSort: "id", defaultDescending: true, extraQuery: Query.Extra(PoolScope.Local));
        Pools = Watches.GetPoolPage(View.Sort, View.Descending, View.Page, ListView.PageSize(_settings.Get(WorkerSettingsKeys.ListPageSize)), Query.ShowDisabled, Query.Name, Query.Artist, Query.Pages);
        DisabledCount = Watches.CountDisabledPools();
    }

    /// <summary>The artist a pool was added for ("auto:name" or "suggested:name"), else null.</summary>
    public static string? OriginArtist(string? origin) => origin switch
    {
        _ when origin is not null && origin.StartsWith("auto:") && origin.Length > 5 => origin[5..],
        _ when origin is not null && origin.StartsWith("suggested:") && origin.Length > 10 => origin[10..],
        _ => null,
    };

    /// <summary>"added automatically: mostly name's work" for the pool's details (the listing shows only the artist).</summary>
    public static string? OriginText(string? origin) => origin switch
    {
        null or "" => null,
        _ when origin.StartsWith("auto:") => $"added automatically: mostly {origin[5..]}'s work",
        _ when origin.StartsWith("suggested:") => $"added from a suggestion for {origin[10..]}",
        _ => null,
    };

    /// <param name="returnUrl">The page the dialog was opened on (the gallery shares it); the list when missing.</param>
    public IActionResult OnPostAdd(string? pool, string? returnUrl)
    {
        var match = pool is null ? null : PoolReference().Match(pool.Trim());
        IActionResult result;
        if (match is null || !match.Success)
            result = Fail("Enter a pool ID or a pool URL.");
        else
        {
            var id = match.Groups["id"].Value;
            result = Watches.Add(WatchedItemType.Pool, id, $"Pool #{id}") is null
                ? Fail($"Pool #{id} is already watched.")
                : Done($"Added pool #{id}.");
        }
        return returnUrl is not null && Url.IsLocalUrl(returnUrl) && result is RedirectToPageResult ? LocalRedirect(returnUrl) : result;
    }

    public IActionResult OnPostRename(long id, string? name)
    {
        Watches.SetLocalName(id, name);
        return Updated(id);
    }

    [GeneratedRegex(@"^(?:.*/pools/)?(?<id>\d+)(?:[/?#].*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex PoolReference();
}
