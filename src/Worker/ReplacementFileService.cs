using SpankBank.Data;
using SpankBank.Data.Downloads;
using SpankBank.Worker.Progress;

namespace SpankBank.Worker;

/// <summary>
/// Records the files e621 replaced posts with as extra files of those posts (see <see cref="ReplacementFiles"/>). Runs when the
/// worker starts and after each export import (the daily scheduler signals), and otherwise only retries what failed, every few hours.
/// </summary>
public sealed class ReplacementFileService : BackgroundService
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromHours(6);
    private static readonly TimeSpan PauseBetweenFiles = TimeSpan.FromSeconds(1);

    private readonly ReplacementFiles _replacements;
    private readonly WorkerSignals _signals;
    private readonly ILogger<ReplacementFileService> _logger;

    public ReplacementFileService(ReplacementFiles replacements, WorkerSignals signals, ILogger<ReplacementFileService> logger)
    {
        _replacements = replacements;
        _signals = signals;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the worker settle first: the downloader and the import go before a handful of extra files.
        try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); }
        catch (OperationCanceledException) { return; }

        using var fetcher = new PostFetcher();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var recorded = await _replacements.SyncAsync(async (post, token) =>
                {
                    var outcome = await fetcher.FetchFileAsync(post.Md5, post.Ext, SpankBankPaths.Current.MediaDir, token);
                    await Task.Delay(PauseBetweenFiles, token);
                    return outcome;
                }, stoppingToken, log: message => _logger.LogInformation("{Message}", message));
                if (recorded > 0) _logger.LogInformation("Recorded {Count} replacement file(s) as extra files.", recorded);

                await _signals.Replacements.WaitAsync(RetryInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Recording replacement files failed; retrying in ten minutes.");
                try { await Task.Delay(TimeSpan.FromMinutes(10), stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }
    }
}
