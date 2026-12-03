using System.Threading.Channels;

namespace Distributish.Storage;

public static class UploadStatuses
{
    public const string Uploading = "uploading";
    public const string Verifying = "verifying";
    public const string WaitingRetry = "waitingRetry";
    public const string Ready = "ready";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
    public const string Expired = "expired";

    public static bool IsActive(string status) =>
        status is Uploading or Verifying or WaitingRetry;
}

public interface IUploadContentStore
{
    Task<string?> GetContentPathAsync(string uploadId, CancellationToken cancellationToken);
    Task<long?> GetOffsetAsync(string uploadId, CancellationToken cancellationToken);
    Task DeleteAsync(string uploadId, CancellationToken cancellationToken);
}

public sealed class UploadMaintenanceSignal
{
    private readonly Channel<bool> channel = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            SingleWriter = false
        });

    public void Pulse() => channel.Writer.TryWrite(true);

    public async Task<bool> WaitAsync(TimeSpan fallbackInterval, CancellationToken cancellationToken)
    {
        using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var signaled = channel.Reader.WaitToReadAsync(waitCancellation.Token).AsTask();
        var fallback = Task.Delay(fallbackInterval, waitCancellation.Token);
        var completed = await Task.WhenAny(signaled, fallback);
        waitCancellation.Cancel();
        while (channel.Reader.TryRead(out _))
        {
        }
        return completed == signaled && signaled.IsCompletedSuccessfully && signaled.Result;
    }
}

public sealed class UploadOperationLeases
{
    private const int StripeCount = 128;
    private readonly SemaphoreSlim[] stripes =
        Enumerable.Range(0, StripeCount).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async ValueTask<IAsyncDisposable> AcquireAsync(
        string uploadId,
        CancellationToken cancellationToken = default)
    {
        var semaphore = GetStripe(uploadId);
        await semaphore.WaitAsync(cancellationToken);
        return new Releaser(semaphore);
    }

    public IAsyncDisposable? TryAcquire(string uploadId)
    {
        var semaphore = GetStripe(uploadId);
        return semaphore.Wait(0) ? new Releaser(semaphore) : null;
    }

    private SemaphoreSlim GetStripe(string uploadId) =>
        stripes[(StringComparer.Ordinal.GetHashCode(uploadId) & int.MaxValue) % StripeCount];

    private sealed class Releaser(SemaphoreSlim semaphore) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            semaphore.Release();
            return ValueTask.CompletedTask;
        }
    }
}

public sealed class UploadFinalizationWorker(
    UploadMaintenanceService maintenance,
    UploadMaintenanceSignal signal,
    ILogger<UploadFinalizationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var fullSweepInterval = TimeSpan.FromMinutes(5);
        var fullSweepTicks = (long)(fullSweepInterval.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
        var nextFullSweep = System.Diagnostics.Stopwatch.GetTimestamp();
        var collectOrphans = true;
        while (!stoppingToken.IsCancellationRequested)
        {
            var deferred = false;
            try
            {
                if (collectOrphans)
                {
                    // Advance before the pass so a failed full sweep still backs off.
                    nextFullSweep = System.Diagnostics.Stopwatch.GetTimestamp() + fullSweepTicks;
                }
                deferred = await maintenance.RunCoreAsync(collectOrphans, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Upload maintenance pass failed.");
            }
            var remainingTicks = Math.Max(0, nextFullSweep - System.Diagnostics.Stopwatch.GetTimestamp());
            var remaining = TimeSpan.FromSeconds((double)remainingTicks / System.Diagnostics.Stopwatch.Frequency);
            // A tus request or a status poll can still own a completed session's lease.
            // Retry that work even if no subsequent upload signals the worker.
            var retry = TimeSpan.FromSeconds(1);
            await signal.WaitAsync(deferred && retry < remaining ? retry : remaining, stoppingToken);
            collectOrphans = System.Diagnostics.Stopwatch.GetTimestamp() >= nextFullSweep;
        }
    }
}

