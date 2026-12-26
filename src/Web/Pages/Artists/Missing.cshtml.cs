using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SpankBank.Core.Models;
using SpankBank.Data;
using SpankBank.Data.Repositories;
using SpankBank.Web.Services;

namespace SpankBank.Web.Pages.Artists;

/// <summary>The artist's lost and pending posts (and, on their own list, the unwanted ones: deleted as an inferior version or low-effort edit).</summary>
public class MissingModel : PageModel
{
    private readonly WatchesRepository _watches;
    private readonly SettingsRepository _settings;
    private readonly TagsRepository _tags;

    public MissingModel(WatchesRepository watches, SettingsRepository settings, TagsRepository tags)
    {
        _watches = watches;
        _settings = settings;
        _tags = tags;
    }

    public string Name { get; private set; } = "";
    public WatchPostStats Stats { get; private set; } = WatchPostStats.None;
    public WatchPage<MissingPost> Posts { get; private set; } = new([], 0, 1, 1);
    public int PageNumber { get; private set; } = 1;
    /// <summary>Showing the unwanted posts (<c>?show=unwanted</c>) instead of the lost and pending ones.</summary>
    public bool ShowUnwanted { get; private set; }

    public string PageUrl(int page) => $"/artist/{Uri.EscapeDataString(Name)}/missing?{(ShowUnwanted ? "show=unwanted&" : "")}page={page}";

    public IActionResult OnGet(string name)
    {
        var watch = FindWatch(_watches, name);
        if (watch is null) return NotFound();

        Name = watch.SourceValue;
        ShowUnwanted = string.Equals(Request.Query["show"], "unwanted", StringComparison.OrdinalIgnoreCase);
        PageNumber = int.TryParse(Request.Query["page"], out var page) ? Math.Max(1, page) : 1;
        Stats = _watches.GetPostStats(WatchedItemType.Artist, [watch.Id]).GetValueOrDefault(watch.Id, WatchPostStats.None);
        Posts = _watches.GetMissingPosts(watch.Id, PageNumber, ListView.PageSize(_settings.Get(WorkerSettingsKeys.ListPageSize)), ShowUnwanted);
        return Page();
    }

    /// <summary>
    /// The tags of one post for the dialog of the Tags button, grouped like the post page sidebar. Fetched on click so the page
    /// carries no tags of its own.
    /// </summary>
    public IActionResult OnGetTags(string name, long id)
    {
        if (FindWatch(_watches, name) is null) return NotFound();
        if (_watches.GetCatalogTagString(id) is not { } tagString) return NotFound();

        var names = tagString.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var category = _tags.GetTagInfo(names).ToDictionary(t => t.Name, t => t.Category);
        var groups = TagCategories.SidebarOrder
            .Select(c => new
            {
                category = c.Category,
                header = c.Header,
                tags = names.Where(n => category.GetValueOrDefault(n, 0) == c.Category).Order(StringComparer.Ordinal).ToArray(),
            })
            .Where(g => g.tags.Length > 0);
        return new JsonResult(new { id, groups });
    }

    /// <summary>Why the post is not here, short: the downloader's stored text ("Deleted on e621 and not found at its sources...") is the key lost posts are counted by, so it stays as it is and only the display is shortened.</summary>
    public static string ReasonText(string? lastError)
        => lastError is not null && lastError.StartsWith("Deleted on ", StringComparison.Ordinal) && lastError.Contains(" and not found", StringComparison.Ordinal)
            ? "Deleted and unrecoverable."
            : lastError ?? "";

    public static WatchEntry? FindWatch(WatchesRepository watches, string name)
        => watches.GetAll(WatchedItemType.Artist).FirstOrDefault(w => string.Equals(w.SourceValue, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>"1.2 MB", "340 KB"...</summary>
    public static string Size(long? bytes) => bytes switch
    {
        null => "-",
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / 1024.0 / 1024.0:0.#} MB",
    };
}
