using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;
using OctetLedger.Core;

namespace OctetLedger.Cli;

internal static class ApplicationTrafficCommand
{
    public static async Task<int> RunAsync(string[] arguments)
    {
        var action = arguments.FirstOrDefault()?.ToLowerInvariant() ?? "top";
        try
        {
            return action switch
            {
                "top" => ShowTop(arguments.Skip(1).ToArray()),
                "monitor" => await MonitorAsync(arguments.Skip(1).ToArray()),
                _ => Usage()
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                          InvalidOperationException or System.ComponentModel.Win32Exception or
                                          Microsoft.Data.Sqlite.SqliteException)
        {
            Console.Error.WriteLine($"Application traffic failed: {exception.Message}");
            return 1;
        }
    }

    private static int ShowTop(string[] arguments)
    {
        if (!CommandLineArguments.ValidateOptions(arguments, [], ["--days", "--count"])) return 2;
        var days = CommandLineArguments.ReadPositiveInteger(arguments, "--days", 30, 1, 3660);
        var count = CommandLineArguments.ReadPositiveInteger(arguments, "--count", 20, 1, 100);
        if (days is null || count is null) return 2;
        var rows = ApplicationTrafficStore.ReadTop(DateTimeOffset.UtcNow.AddDays(-days.Value), count.Value);
        Console.WriteLine($"{"Application",-32} {"Download",12} {"Upload",12} {"Total",12}");
        Console.WriteLine(new string('-', 72));
        foreach (var row in rows)
            Console.WriteLine($"{Trim(row.ProcessName, 32),-32} {ByteFormatter.Format(row.BytesReceived),12} {ByteFormatter.Format(row.BytesSent),12} {ByteFormatter.Format(row.TotalBytes),12}");
        if (rows.Count == 0) Console.WriteLine("No application traffic recorded. Run an elevated 'octetledger apps monitor'.");
        else Console.WriteLine("\nEstimated ETW payload bytes captured during explicit monitoring windows; totals may differ from interface counters.");
        return 0;
    }

    private static async Task<int> MonitorAsync(string[] arguments)
    {
        if (!CommandLineArguments.ValidateOptions(arguments, [], ["--seconds"])) return 2;
        var seconds = CommandLineArguments.ReadPositiveInteger(arguments, "--seconds", 60, 1, 86400);
        if (seconds is null) return 2;
        if (!OperatingSystem.IsWindows())
        {
            var availability = UnsupportedApplicationTrafficProvider.ForCurrentPlatform().GetAvailability();
            Console.Error.WriteLine($"Per-application traffic capture is unavailable on this platform ({availability.PlatformMechanism}): {availability.Limitations}");
            return 1;
        }
        if (TraceEventSession.IsElevated() != true)
        {
            Console.Error.WriteLine("Application traffic capture requires an elevated Administrator terminal because it uses Windows kernel ETW events.");
            return 1;
        }

        var capture = new ApplicationTrafficCapture();
        var names = new ConcurrentDictionary<int, string>();
        using var session = new TraceEventSession($"OctetLedger-Applications-{Environment.ProcessId}");
        session.StopOnDispose = true;
        void Add(DateTime timestamp, int processId, int size, bool received)
        {
            if (processId <= 0 || size <= 0) return;
            var name = names.GetOrAdd(processId, id =>
            {
                try
                {
                    using var process = Process.GetProcessById(id);
                    return NormalizeProcessName(process.ProcessName);
                }
                catch (ArgumentException) { return "unknown-process"; }
                catch (InvalidOperationException) { return "unknown-process"; }
                catch (System.ComponentModel.Win32Exception) { return "unknown-process"; }
            });
            capture.Record(timestamp, name, size, received);
        }
        // Accessing Source can start the session, so enable the kernel provider first.
        session.EnableKernelProvider(KernelTraceEventParser.Keywords.NetworkTCPIP | KernelTraceEventParser.Keywords.Process);
        var source = session.Source;
        source.Kernel.ProcessStart += data => names[data.ProcessID] = NormalizeProcessName(data.ProcessName);
        source.Kernel.ProcessStop += data => names.TryRemove(data.ProcessID, out _);
        source.Kernel.TcpIpRecv += data => Add(data.TimeStamp, data.ProcessID, data.size, true);
        source.Kernel.TcpIpSend += data => Add(data.TimeStamp, data.ProcessID, data.size, false);
        source.Kernel.UdpIpRecv += data => Add(data.TimeStamp, data.ProcessID, data.size, true);
        source.Kernel.UdpIpSend += data => Add(data.TimeStamp, data.ProcessID, data.size, false);
        source.Kernel.TcpIpRecvIPV6 += data => Add(data.TimeStamp, data.ProcessID, data.size, true);
        source.Kernel.TcpIpSendIPV6 += data => Add(data.TimeStamp, data.ProcessID, data.size, false);
        source.Kernel.UdpIpRecvIPV6 += data => Add(data.TimeStamp, data.ProcessID, data.size, true);
        source.Kernel.UdpIpSendIPV6 += data => Add(data.TimeStamp, data.ProcessID, data.size, false);
        Console.WriteLine($"Capturing estimated per-application payload bytes for up to {seconds} seconds. Press Ctrl+C to stop.");
        Console.WriteLine("Only this explicit monitoring window is recorded; totals may differ from interface counters.");
        var processing = Task.Run(() => source.Process());
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try
        {
            var delay = Task.Delay(TimeSpan.FromSeconds(seconds.Value), cancellation.Token);
            var completed = await Task.WhenAny(delay, processing);
            await completed;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            Console.CancelKeyPress -= cancel;
            session.Stop();
        }
        await processing;
        var rows = capture.GetRows().ToArray();
        ApplicationTrafficStore.Add(rows);
        var applications = rows.Select(entry => entry.Row.ProcessName).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        Console.WriteLine($"Recorded {ByteFormatter.Format(rows.Sum(entry => entry.Row.TotalBytes))} across {applications} applications.");
        return 0;
    }

    private static string Trim(string value, int width) => value.Length <= width ? value : value[..(width - 1)] + "…";
    private static string NormalizeProcessName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "unknown-process";
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : name + ".exe";
    }
    private static int Usage() { Console.Error.WriteLine("Usage: octetledger apps [top [--days N] [--count N]|monitor [--seconds N]]"); return 2; }
}

internal sealed class ApplicationTrafficCapture
{
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<DateTimeOffset, Counters>> applications = new(StringComparer.OrdinalIgnoreCase);

    public void Record(DateTimeOffset timestamp, string processName, int size, bool received)
    {
        var utc = timestamp.UtcDateTime;
        var hour = new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero);
        var totals = applications.GetOrAdd(processName, static _ => new());
        totals.AddOrUpdate(hour,
            _ => received ? new(size, 0) : new(0, size),
            (_, current) => received
                ? current with { Received = current.Received + size }
                : current with { Sent = current.Sent + size });
    }

    public IEnumerable<(DateTimeOffset CapturedAt, ApplicationTrafficRow Row)> GetRows() =>
        applications.SelectMany(application => application.Value.Select(hour =>
            (hour.Key, new ApplicationTrafficRow(application.Key, hour.Value.Received, hour.Value.Sent))));

    private sealed record Counters(long Received, long Sent);
}
