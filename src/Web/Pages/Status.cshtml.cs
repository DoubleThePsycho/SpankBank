using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using SpankBank.Data;
using SpankBank.Data.Import;
using SpankBank.Data.Repositories;
using SpankBank.Web.Services;

namespace SpankBank.Web.Pages;

public class StatusModel : PageModel
{
    private readonly SettingsRepository _settings;
    private readonly ImportHistoryRepository _history;
    private readonly PostsRepository _posts;
    private readonly StrayPosts _strays;
    private readonly WorkerClient _worker;

    public StatusModel(SettingsRepository settings, ImportHistoryRepository history, PostsRepository posts, StrayPosts strays, WorkerClient worker)
    {
        _strays = strays;
        _settings = settings;
        _history = history;
        _posts = posts;
        _worker = worker;
    }

    public string? LastRunStartedAt { get; private set; }
    public string? LastRunCompletedAt { get; private set; }
    public string? LastRunResult { get; private set; }
    public string DailyRunTimeUtc { get; private set; } = "04:00";
    public bool RunRequested { get; private set; }
    /// <summary>Posts in the catalog: the ones the latest export lists plus <see cref="KeptCount"/>.</summary>
    public long PostCount { get; private set; }
    /// <summary>Posts kept from earlier exports that the site has expunged since.</summary>
    public long KeptCount { get; private set; }
    /// <summary>Saved posts the export no longer lists that were not marked as expunged because there were too many at once.</summary>
    public int ExpungedHeldBack { get; private set; }
    public int StrayCount { get; private set; }
    public IReadOnlyList<ImportHistoryEntry> Imports { get; private set; } = [];

    [TempData]
    public string? Message { get; set; }

    public void OnGet() => Load();

    public async Task<IActionResult> OnPostAsync()
    {
        // The flag survives a worker restart; the command wakes the worker right away.
        _settings.RequestExportRun();
        Message = await _worker.NotifyAsync("run-export")
            ? "Started."
            : "The worker is not reachable. The refresh will start as soon as it is.";
        return RedirectToPage();
    }

    private void Load()
    {
        LastRunStartedAt = _settings.Get(WorkerSettingsKeys.LastRunStartedAt);
        LastRunCompletedAt = _settings.Get(WorkerSettingsKeys.LastRunCompletedAt);
        LastRunResult = _settings.Get(WorkerSettingsKeys.LastRunResult);
        DailyRunTimeUtc = _settings.Get(WorkerSettingsKeys.DailyRunTimeUtc) ?? "04:00";
        RunRequested = _settings.Get(WorkerSettingsKeys.RunNowRequested) is "true" or "running";
        PostCount = _posts.CountPosts();
        KeptCount = _posts.CountPostsNotInExport();
        ExpungedHeldBack = int.TryParse(_settings.Get(WorkerSettingsKeys.ExpungedHeldBack), out var held) ? held : 0;
        StrayCount = _strays.Count();
        Imports = _history.GetRecent(10);
    }
}
