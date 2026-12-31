using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;

namespace OctetLedger.Core;

[SupportedOSPlatform("windows")]
internal sealed class WindowsApplicationTrafficProvider : IApplicationTrafficCaptureProvider
{
    private const string Permissions = "A token permitted to create a real-time system ETW logger. Administrator normally works; local ETW policy controls delegated access.";
    private static readonly AppTrafficAvailability Capability = new(
        AppTrafficCapabilityState.Available, AppTrafficScope.ProcessTcpUdpPayload, AppTrafficPrecision.Estimated,
        Permissions, "windows-etw", "TCP/UDP IPv4/IPv6 ETW size fields. Loopback is included. Retransmit events are excluded. Permission is verified at capture start.");

    public AppTrafficAvailability GetAvailability() => Capability;

    public Task CaptureAsync(Func<AppTrafficBatch, ValueTask> publish, CancellationToken cancellationToken) =>
        CaptureAsync(publish, null, cancellationToken);

    internal static async Task CaptureAsync(Func<AppTrafficBatch, ValueTask> publish, string? ownershipPath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(publish);
        if (cancellationToken.IsCancellationRequested) return;
        if (ownershipPath is not null) WindowsEtwOwnership.Recover(ownershipPath);
        var captureId = Guid.NewGuid();
        using var session = new TraceEventSession(WindowsEtwOwnership.SessionName(Environment.ProcessId, captureId), TraceEventSessionOptions.NoRestartOnCreate)
        {
            StopOnDispose = true
        };
        try
        {
            session.EnableKernelProvider(KernelTraceEventParser.Keywords.NetworkTCPIP | KernelTraceEventParser.Keywords.Process);
        }
        catch (Exception exception) when (exception.HResult is unchecked((int)0x80070005) or unchecked((int)0x80070522))
        {
            throw new UnauthorizedAccessException(Permissions, exception);
        }
        if (ownershipPath is not null) WindowsEtwOwnership.Remember(ownershipPath, captureId);

        var source = session.Source;
        var capture = new ApplicationTrafficAggregation();
        var processes = new WindowsTrafficProcessIndex(TrafficApplicationIdentity.ReadProcess);
        void Record(DateTimeOffset timestamp, int pid, int bytes, bool received)
        {
            if (bytes <= 0) return;
            var application = processes.Find(pid, timestamp);
            capture.Record(timestamp, application, received ? bytes : 0, received ? 0 : bytes);
        }

        source.Kernel.ProcessStart += data => processes.Start(data.ProcessID, data.TimeStamp, data.ProcessName);
        source.Kernel.ProcessStop += data => processes.Stop(data.ProcessID, data.TimeStamp);
        source.Kernel.TcpIpRecv += data => Record(data.TimeStamp, data.ProcessID, data.size, true);
        source.Kernel.TcpIpSend += data => Record(data.TimeStamp, data.ProcessID, data.size, false);
        source.Kernel.UdpIpRecv += data => Record(data.TimeStamp, data.ProcessID, data.size, true);
        source.Kernel.UdpIpSend += data => Record(data.TimeStamp, data.ProcessID, data.size, false);
        source.Kernel.TcpIpRecvIPV6 += data => Record(data.TimeStamp, data.ProcessID, data.size, true);
        source.Kernel.TcpIpSendIPV6 += data => Record(data.TimeStamp, data.ProcessID, data.size, false);
        source.Kernel.UdpIpRecvIPV6 += data => Record(data.TimeStamp, data.ProcessID, data.size, true);
        source.Kernel.UdpIpSendIPV6 += data => Record(data.TimeStamp, data.ProcessID, data.size, false);

        var from = DateTimeOffset.UtcNow;
        var sequence = 0;
        long lastLost = 0;
        long? ReadLoss()
        {
            try
            {
                var total = (long)unchecked((uint)session.EventsLost);
                var difference = total >= lastLost ? total - lastLost : total + (1L << 32) - lastLost;
                lastLost = total;
                if (difference != 0) processes.Reset();
                return difference;
            }
            catch (Exception exception) when (exception is COMException or UnauthorizedAccessException or InvalidOperationException)
            {
                return null;
            }
        }

        async ValueTask PublishAsync(long? lost, bool final, string? interruption)
        {
            var to = DateTimeOffset.UtcNow;
            if (to <= from) to = from.AddTicks(1);
            var (buckets, overflow) = capture.Drain();
            var quality = lost is null or > 0 || overflow > 0 || interruption is not null
                ? Capability with { Precision = AppTrafficPrecision.Partial }
                : Capability;
            await publish(new AppTrafficBatch(captureId, sequence++, from, to, quality, buckets,
                lost, overflow, interruption, final)).ConfigureAwait(false);
            from = to;
        }

        var processing = Task.Run(source.Process);
        var stopped = false;
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            while (!cancellationToken.IsCancellationRequested)
            {
                var tick = timer.WaitForNextTickAsync(cancellationToken).AsTask();
                if (await Task.WhenAny(tick, processing).ConfigureAwait(false) == processing) break;
                try { if (!await tick.ConfigureAwait(false)) break; }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
                await PublishAsync(ReadLoss(), false, null).ConfigureAwait(false);
            }

            var interrupted = !cancellationToken.IsCancellationRequested;
            var finalLoss = ReadLoss();
            session.Stop();
            stopped = true;
            try { await processing.ConfigureAwait(false); }
            catch (Exception)
            {
                await PublishAsync(finalLoss, true, "ETW event processing failed.").ConfigureAwait(false);
                throw;
            }
            await PublishAsync(finalLoss, true, interrupted ? "The ETW session ended unexpectedly." : null).ConfigureAwait(false);
            if (interrupted) throw new InvalidOperationException("The ETW session ended unexpectedly. Start a new capture to resume.");
        }
        finally
        {
            if (!stopped)
            {
                session.Stop(noThrow: true);
                try { await processing.ConfigureAwait(false); }
                catch (Exception) { /* Preserve the original failure. */ }
            }
            if (ownershipPath is not null) WindowsEtwOwnership.ForgetAfterStop(ownershipPath, captureId);
        }
    }
}

internal sealed class WindowsTrafficProcessIndex(Func<int, ProcessIdentity?> lookup, int maximumProcesses = 32_768)
{
    private readonly object gate = new();
    private readonly Dictionary<int, Entry> entries = [];

    internal void Start(int pid, DateTimeOffset timestamp, string name)
    {
        if (pid <= 4) return;
        lock (gate)
        {
            if (entries.TryGetValue(pid, out var previous) && previous.From > timestamp) return;
            var process = lookup(pid);
            var identity = process?.ProcessStartTimeUtc is { } liveStart && liveStart <= timestamp &&
                timestamp - liveStart < TimeSpan.FromSeconds(2)
                ? process
                : new ProcessIdentity(pid, timestamp, string.IsNullOrWhiteSpace(name) ? "Unknown process" : name);
            Set(pid, new Entry(timestamp, null, TrafficApplicationIdentity.Resolve("windows", identity)));
        }
    }

    internal void Stop(int pid, DateTimeOffset timestamp)
    {
        lock (gate)
        {
            if (entries.TryGetValue(pid, out var current) && current.From <= timestamp)
                entries[pid] = current with { To = timestamp };
        }
    }

    internal TrafficApplication Find(int pid, DateTimeOffset timestamp)
    {
        if (pid == 4) return TrafficApplicationIdentity.WindowsSystem;
        if (pid <= 0) return TrafficApplicationIdentity.Unattributed;
        lock (gate)
        {
            if (!entries.TryGetValue(pid, out var current))
            {
                var process = lookup(pid);
                if (process?.ProcessStartTimeUtc is not { } start || start > timestamp)
                {
                    // Avoid repeated system lookups for unresolved events. A ProcessStart can replace this entry.
                    if (process is null) Set(pid, new Entry(timestamp, timestamp, TrafficApplicationIdentity.Unattributed));
                    return TrafficApplicationIdentity.Unattributed;
                }
                current = new Entry(start, null, TrafficApplicationIdentity.Resolve("windows", process));
                Set(pid, current);
            }
            return timestamp >= current.From && (current.To is null || timestamp <= current.To)
                ? current.Application
                : TrafficApplicationIdentity.Unattributed;
        }
    }

    internal void Reset()
    {
        lock (gate) entries.Clear();
    }

    private void Set(int pid, Entry entry)
    {
        if (entries.Count >= maximumProcesses) entries.Clear();
        entries[pid] = entry;
    }

    private sealed record Entry(DateTimeOffset From, DateTimeOffset? To, TrafficApplication Application);
}
