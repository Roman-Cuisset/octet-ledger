using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace OctetLedger.Core;

internal static class TrafficApplicationIdentity
{
    internal static readonly TrafficApplication Unattributed = new("unattributed", "Unattributed", TrafficApplicationKind.Unattributed);
    internal static readonly TrafficApplication WindowsSystem = new("windows:system", "System", TrafficApplicationKind.System);

    internal static TrafficApplication Resolve(string platform, ProcessIdentity process)
    {
        if (process.ProcessStartTimeUtc is null) return Unattributed;
        if (!string.IsNullOrWhiteSpace(process.ExecutablePath))
        {
            var path = process.ExecutablePath;
            return new TrafficApplication(Key(platform + ":exe", path), Path.GetFileName(path), TrafficApplicationKind.Executable, path);
        }

        return new TrafficApplication(Key(platform + ":process", process.StableKey),
            process.ProcessName, TrafficApplicationKind.ProcessInstance);
    }

    internal static string Key(string prefix, string value) =>
        prefix + ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    internal static ProcessIdentity? ReadProcess(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var start = new DateTimeOffset(process.StartTime.ToUniversalTime());
            var name = process.ProcessName;
            string? path = null;
            try { path = process.MainModule?.FileName; }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            return new ProcessIdentity(pid, start, name, path);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }
}

internal sealed class ApplicationTrafficAggregation(int maximumBuckets = 16_384)
{
    private readonly object gate = new();
    private readonly Dictionary<(string Id, long Hour), Counter> counters = [];
    private long overflow;

    internal static DateTimeOffset Hour(DateTimeOffset timestamp)
    {
        var utc = timestamp.UtcDateTime;
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero);
    }

    internal void Record(DateTimeOffset timestamp, TrafficApplication application, long received, long sent)
    {
        if (received < 0 || sent < 0 || (received == 0 && sent == 0)) return;
        var hour = Hour(timestamp).ToUnixTimeSeconds();
        lock (gate)
        {
            var key = (application.Id, hour);
            if (!counters.TryGetValue(key, out var counter))
            {
                if (counters.Count >= maximumBuckets)
                {
                    overflow++;
                    // Retain the byte counts in an existing unattributed bucket where possible.
                    if (!counters.TryGetValue((TrafficApplicationIdentity.Unattributed.Id, hour), out counter)) return;
                }
                else
                {
                    counter = new Counter(application);
                    counters.Add(key, counter);
                }
            }
            counter.Received += received;
            counter.Sent += sent;
        }
    }

    internal (AppTrafficBucket[] Buckets, long Overflow) Drain()
    {
        lock (gate)
        {
            var buckets = counters.Select(pair => new AppTrafficBucket(
                pair.Value.Application, DateTimeOffset.FromUnixTimeSeconds(pair.Key.Hour),
                pair.Value.Received, pair.Value.Sent)).ToArray();
            var dropped = overflow;
            counters.Clear();
            overflow = 0;
            return (buckets, dropped);
        }
    }

    private sealed class Counter(TrafficApplication application)
    {
        internal TrafficApplication Application { get; } = application;
        internal long Received;
        internal long Sent;
    }
}
