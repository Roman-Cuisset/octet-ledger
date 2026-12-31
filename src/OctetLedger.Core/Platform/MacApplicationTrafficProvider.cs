using System.Diagnostics;
using System.Globalization;

namespace OctetLedger.Core;

internal sealed class MacApplicationTrafficProvider : IApplicationTrafficCaptureProvider
{
    private const string Nettop = "/usr/bin/nettop";
    private static readonly AppTrafficAvailability Capability = new(
        AppTrafficCapabilityState.Available, AppTrafficScope.ProcessSocketCounters, AppTrafficPrecision.Partial,
        "The local user must be able to run the system nettop command. Process metadata visibility follows macOS permissions.",
        "macos-nettop", "Samples process summaries from the system nettop TCP/UDP view. Very short processes and sockets, and process details hidden by macOS, may be missed.");

    public AppTrafficAvailability GetAvailability() => File.Exists(Nettop)
        ? Capability
        : Capability with { State = AppTrafficCapabilityState.Unavailable, Precision = AppTrafficPrecision.Unavailable,
            Limitations = "The system nettop command is missing." };

    public async Task CaptureAsync(Func<AppTrafficBatch, ValueTask> publish, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(publish);
        if (cancellationToken.IsCancellationRequested) return;
        var start = new ProcessStartInfo(Nettop)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "-P", "-n", "-x", "-d", "-L", "0", "-s", "2", "-J", "bytes_in,bytes_out" })
            start.ArgumentList.Add(argument);
        start.Environment["LC_ALL"] = "C";

        using var process = Process.Start(start) ?? throw new IOException("Could not start the system nettop command.");
        var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None);
        var captureId = Guid.NewGuid();
        var sequence = 0;
        var captureStarted = DateTimeOffset.UtcNow;
        var from = captureStarted;
        var to = from;
        var headers = 0;
        string? interruption = null;
        var rows = new Dictionary<int, NettopRow>();
        var ambiguous = new HashSet<int>();
        var skipped = 0;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                string? line;
                try { line = await process.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    interruption = "nettop stopped producing results.";
                    break;
                }
                if (line is null)
                {
                    interruption = "nettop ended unexpectedly or was denied access.";
                    break;
                }

                if (IsHeader(line))
                {
                    if (headers >= 2)
                    {
                        var capture = new ApplicationTrafficAggregation();
                        foreach (var (pid, row) in rows)
                        {
                            if (ambiguous.Contains(pid)) continue;
                            var identity = pid == 0 ? null : TrafficApplicationIdentity.ReadProcess(pid);
                            var application = pid == 0
                                ? new TrafficApplication("macos:system", "kernel_task", TrafficApplicationKind.System)
                                : identity?.ProcessStartTimeUtc is { } began && began <= from
                                    ? TrafficApplicationIdentity.Resolve("macos", identity)
                                    : TrafficApplicationIdentity.Unattributed;
                            capture.Record(to.AddTicks(-1), application, row.BytesReceived, row.BytesSent);
                        }
                        var (buckets, overflow) = capture.Drain();
                        await publish(new AppTrafficBatch(captureId, sequence++, from, to, Capability, buckets,
                            OverflowObservations: overflow + skipped)).ConfigureAwait(false);
                    }
                    // In delta mode the first frame contains cumulative counters.
                    rows.Clear();
                    ambiguous.Clear();
                    skipped = 0;
                    headers++;
                    from = to;
                    to = DateTimeOffset.UtcNow;
                    continue;
                }
                if (headers < 2 || string.IsNullOrWhiteSpace(line)) continue;
                if (rows.Count >= 16_384 || !TryReadRow(line, out var parsed))
                {
                    skipped++;
                    continue;
                }
                if (!rows.TryAdd(parsed.Pid, parsed))
                {
                    ambiguous.Add(parsed.Pid);
                    skipped++;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            await stderr.ConfigureAwait(false);
        }

        await publish(new AppTrafficBatch(captureId, sequence, sequence == 0 ? captureStarted : to, DateTimeOffset.UtcNow,
            Capability with { Precision = AppTrafficPrecision.Unavailable }, [],
            Interruption: interruption ?? "Capture ended between complete nettop samples.", IsFinal: true)).ConfigureAwait(false);
        if (interruption is not null) throw new IOException(interruption);
    }

    internal static bool IsHeader(string line) =>
        line.AsSpan().Trim().TrimEnd(',').SequenceEqual(",bytes_in,bytes_out");

    internal static bool TryReadRow(string line, out NettopRow row)
    {
        row = default;
        var data = line.AsSpan().Trim().TrimEnd(',');
        var last = data.LastIndexOf(',');
        if (last < 0) return false;
        var rest = data[..last];
        var middle = rest.LastIndexOf(',');
        if (middle <= 0) return false;
        var process = rest[..middle];
        if (process.Length >= 2 && process[0] == '"' && process[^1] == '"') process = process[1..^1];
        var separator = process.LastIndexOf('.');
        if (separator <= 0 || !int.TryParse(process[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ||
            !long.TryParse(rest[(middle + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var received) ||
            !long.TryParse(data[(last + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var sent)) return false;
        row = new NettopRow(pid, received, sent);
        return true;
    }

    internal readonly record struct NettopRow(int Pid, long BytesReceived, long BytesSent);
}
