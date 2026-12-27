using SpankBank.Data;
using SpankBank.Data.Downloads;
using SpankBank.Data.Repositories;
using SpankBank.Data.RubbishBin;
using SpankBank.Worker.Progress;

namespace SpankBank.Worker;

/// <summary>
/// Carries out the rubbish bin requests the web app records (delete, restore, empty) and purges posts that have
/// been in the bin for 30 days. Sleeps until signalled; the hourly wake-up only catches the 30-day expiry.
/// </summary>
public sealed class BinService : BackgroundService
{
    private static readonly TimeSpan ExpiryCheckInterval = TimeSpan.FromHours(1);

    private readonly BinStore _bin;
    private readonly WorkerSignals _signals;
    private readonly ProgressTracker _progress;
    private readonly ILogger<BinService> _logger;

    private readonly DownloadStore _downloads;
    private readonly SettingsRepository _settings;

    public BinService(BinStore bin, DownloadStore downloads, SettingsRepository settings, WorkerSignals signals, ProgressTracker progress, ILogger<BinService> logger)
    {
        _downloads = downloads;
        _settings = settings;
        _bin = bin;
        _signals = signals;
        _progress = progress;
        _logger = logger;
    }

    /// <summary>The "delete inferior deletions" setting: posts the site deleted as inferior versions go straight to the purge.</summary>
    private void RemoveInferiorDeletions()
    {
        if (_settings.Get(WorkerSettingsKeys.BinAutoDeleteInferior) != "true") return;
        var count = _bin.RequestPurgeNow(_downloads.LocalInferiorDeletedPosts(), BinStore.InferiorReason);
        if (count > 0) _logger.LogInformation("Removing {Count:N0} post(s) the site deleted as inferior versions.", count);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                RemoveInferiorDeletions();
                var changed = _bin.Process(SpankBankPaths.Current.MediaDir, DateTimeOffset.UtcNow);
                if (changed > 0)
                {
                    _logger.LogInformation("Rubbish bin: {Count} post(s) handled.", changed);
                    _progress.ForgetRecent(); // their previews are gone
                }
                await _signals.Bin.WaitAsync(ExpiryCheckInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Rubbish bin pass failed; retrying in a minute.");
                try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }
    }
}
