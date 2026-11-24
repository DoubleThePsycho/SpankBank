using SpankBank.Data;
using SpankBank.Data.Downloads;
using SpankBank.Worker.Progress;

namespace SpankBank.Worker;

/// <summary>
/// Keeps the picture hashes behind the upload page's "looks like" lookup up to date (see <see cref="SimilarImages"/>): hashes the image
/// files that have none yet, a few thousand at a time so the first pass over a big library never holds anything up. Runs shortly after
/// the worker starts, whenever files were imported, and every 10 minutes for what the downloader saved since.
/// </summary>
public sealed class ImageHashService : BackgroundService
{
    private const int BatchSize = 2000;
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    private readonly SimilarImages _similar;
    private readonly WorkerSignals _signals;
    private readonly ILogger<ImageHashService> _logger;

    public ImageHashService(SimilarImages similar, WorkerSignals signals, ILogger<ImageHashService> logger)
    {
        _similar = similar;
        _signals = signals;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(45), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var total = 0;
                int written;
                do
                {
                    written = await Task.Run(() => _similar.IndexMissing(SpankBankPaths.Current.MediaDir, BatchSize, stoppingToken), stoppingToken);
                    total += written;
                    if (written > 0) _logger.LogInformation("Picture hashes: {Count} written ({Total} this pass).", written, total);
                } while (written > 0 && !stoppingToken.IsCancellationRequested);

                await _signals.Hashes.WaitAsync(Interval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Hashing pictures failed; retrying in ten minutes.");
                try { await Task.Delay(Interval, stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }
    }
}
