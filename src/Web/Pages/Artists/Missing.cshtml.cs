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

    public MissingModel(WatchesRepository watches, SettingsRepository settings)
    {
        _watches = watches;
        _settings = settings;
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
