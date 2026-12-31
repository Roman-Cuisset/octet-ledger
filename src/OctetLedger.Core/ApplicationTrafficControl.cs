namespace OctetLedger.Core;

/// <summary>Coordinates one opt-in application capture per data directory.</summary>
public sealed class ApplicationTrafficControl
{
    private readonly string runPath;
    private readonly string controlPath;
    private readonly string stopPath;

    public ApplicationTrafficControl(string? dataDirectory = null)
    {
        var directory = Path.GetFullPath(dataDirectory ?? AppDataPaths.DataDirectory);
        runPath = Path.Combine(directory, "application-capture.lock");
        controlPath = Path.Combine(directory, "application-capture-control.lock");
        stopPath = Path.Combine(directory, "application-capture.stop");
    }

    public bool IsRunning
    {
        get
        {
            if (!File.Exists(runPath)) return false;
            using var available = CollectorProcessLock.TryAcquireFile(runPath);
            return available is null;
        }
    }

    /// <summary>Requests a graceful stop. The provider finishes its current publication before exiting.</summary>
    public bool RequestStop()
    {
        using var control = AcquireControl();
        if (!IsRunning) return false;
        File.WriteAllText(stopPath, string.Empty);
        return true;
    }

    /// <summary>Runs capture until cancellation, a stop request, or a provider failure.</summary>
    public async Task CaptureAsync(
        IApplicationTrafficCaptureProvider provider,
        Func<AppTrafficBatch, ValueTask> publish,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(publish);
        cancellationToken.ThrowIfCancellationRequested();
        var running = AcquireCaptureLease();
        using (running)
        using (var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            var watcher = WatchForStopAsync(stopping);
            try
            {
                if (OperatingSystem.IsWindows() && provider is WindowsApplicationTrafficProvider)
                {
                    var ownershipPath = Path.Combine(Path.GetDirectoryName(runPath)!, "windows-etw-ownership.json");
                    await WindowsApplicationTrafficProvider.CaptureAsync(publish, ownershipPath, stopping.Token).ConfigureAwait(false);
                }
                else await provider.CaptureAsync(publish, stopping.Token).ConfigureAwait(false);
            }
            finally
            {
                await stopping.CancelAsync().ConfigureAwait(false);
                await watcher.ConfigureAwait(false);
            }
        }
    }

    internal CollectorProcessLock AcquireCaptureLease()
    {
        using var control = AcquireControl();
        var running = CollectorProcessLock.TryAcquireFile(runPath)
            ?? throw new InvalidOperationException("Application traffic is already being captured in this data directory.");
        try { File.Delete(stopPath); return running; }
        catch { running.Dispose(); throw; }
    }

    private CollectorProcessLock AcquireControl() => CollectorProcessLock.TryAcquireFile(controlPath)
        ?? throw new IOException("Another application capture command is updating the capture state. Retry shortly.");

    private async Task WatchForStopAsync(CancellationTokenSource stopping)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(350));
        try
        {
            while (await timer.WaitForNextTickAsync(stopping.Token).ConfigureAwait(false))
            {
                if (!File.Exists(stopPath)) continue;
                await stopping.CancelAsync().ConfigureAwait(false);
                break;
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
    }
}
