using System.Text.Json;
using System.Text.Json.Serialization;
using OctetLedger.Core;
using static OctetLedger.Cli.CommandLineArguments;

namespace OctetLedger.Cli;

internal static class ApplicationTrafficCommand
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static async Task<int> RunAsync(string[] arguments)
    {
        var action = arguments.FirstOrDefault()?.ToLowerInvariant() ?? "top";
        var options = arguments.Skip(1).ToArray();
        try
        {
            return action switch
            {
                "top" or "history" => await ShowHistoryAsync(options, action == "history"),
                "monitor" => await MonitorAsync(options),
                "capabilities" or "status" or "live" => await ShowStateAsync(options, action),
                "stop" => Stop(options),
                _ => Usage()
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or
                                          InvalidOperationException or System.ComponentModel.Win32Exception or
                                          System.Runtime.InteropServices.COMException or Microsoft.Data.Sqlite.SqliteException)
        {
            Console.Error.WriteLine($"Application traffic failed: {exception.Message}");
            return 1;
        }
    }

    private static async Task<int> ShowHistoryAsync(string[] arguments, bool periods)
    {
        if (!ValidateOptions(arguments, [], ["--days", "--count", "--offset", "--sort", "--search", "--id", "--format"])) return 2;
        var days = ReadPositiveInteger(arguments, "--days", 30, 1, 3660);
        var count = ReadPositiveInteger(arguments, "--count", periods ? 100 : 20, 1, periods ? 500 : 100);
        var offset = ReadPositiveInteger(arguments, "--offset", 0, 0, int.MaxValue);
        var sortText = ReadOption(arguments, "--sort") ?? "total";
        var format = ReadOption(arguments, "--format")?.ToLowerInvariant() ?? "text";
        var name = ReadOption(arguments, "--search");
        var id = ReadOption(arguments, "--id");
        if (days is null || count is null || offset is null) return 2;
        if (sortText.ToLowerInvariant() is not ("total" or "received" or "sent" or "name") ||
            format is not ("text" or "csv" or "json") || name?.Length > 256 || id?.Length > 512 ||
            (periods && string.IsNullOrWhiteSpace(id))) return Usage();
        var to = DateTimeOffset.UtcNow;
        var query = new AppTrafficQuery(to.AddDays(-days.Value), to, count.Value, offset.Value, name, id,
            Enum.Parse<AppTrafficSort>(sortText, true));
        var history = new ApplicationTrafficHistory();
        if (periods)
        {
            var hours = await history.ReadPeriodsAsync(query);
            if (format == "json") WriteJson(new { schemaVersion = 1, query, hours });
            else if (format == "csv")
            {
                Console.WriteLine("hour_utc,mechanism,scope,bytes_received,bytes_sent");
                foreach (var row in hours)
                    Console.WriteLine(FormattableString.Invariant($"{row.HourUtc:O},{Csv(row.Mechanism)},{row.Scope},{row.BytesReceived},{row.BytesSent}"));
            }
            else
            {
                Console.WriteLine("UTC hour              Download       Upload  Source");
                foreach (var row in hours)
                    Console.WriteLine($"{row.HourUtc:yyyy-MM-dd HH:mm}  {ByteFormatter.Format(row.BytesReceived),11}  {ByteFormatter.Format(row.BytesSent),11}  {row.Mechanism}");
                if (hours.Count == 0) Console.WriteLine("No application traffic recorded for this selection.");
            }
            return 0;
        }

        var rows = await history.ReadTopAsync(query);
        if (format == "json") WriteJson(new { schemaVersion = 1, query, applications = rows });
        else if (format == "csv")
        {
            Console.WriteLine("application_id,application,kind,mechanism,scope,bytes_received,bytes_sent,last_hour_utc");
            foreach (var row in rows)
                Console.WriteLine(FormattableString.Invariant($"{Csv(row.Application.Id)},{Csv(row.Application.Name)},{row.Application.Kind},{Csv(row.Mechanism)},{row.Scope},{row.BytesReceived},{row.BytesSent},{row.LastHourUtc:O}"));
        }
        else
        {
            Console.WriteLine($"{"Application",-32} {"Download",12} {"Upload",12} {"Total",12}");
            Console.WriteLine(new string('-', 72));
            foreach (var row in rows)
                Console.WriteLine($"{Trim(row.Application.Name, 32),-32} {ByteFormatter.Format(row.BytesReceived),12} {ByteFormatter.Format(row.BytesSent),12} {ByteFormatter.Format(row.BytesReceived + row.BytesSent),12}");
            if (rows.Count == 0) Console.WriteLine("No application traffic recorded. See 'octetledger apps capabilities'.");
            else Console.WriteLine("\nObserved application traffic from explicit captures. Measurement scopes may differ from interface counters.");
        }
        return 0;
    }

    private static async Task<int> ShowStateAsync(string[] arguments, string action)
    {
        if (!ValidateOptions(arguments, ["--json"], [])) return 2;
        var json = HasFlag(arguments, "--json");
        if (action == "capabilities")
        {
            var capability = ApplicationTrafficProviders.ForCurrentPlatform().GetAvailability();
            if (json) WriteJson(new { schemaVersion = 1, capability });
            else
            {
                Console.WriteLine($"{capability.PlatformMechanism}: {capability.State} ({capability.Precision})");
                Console.WriteLine(capability.RequiredPrivileges);
                Console.WriteLine(capability.Limitations);
            }
            return 0;
        }
        var history = new ApplicationTrafficHistory();
        var running = new ApplicationTrafficControl().IsRunning;
        if (action == "live")
        {
            var rates = await history.ReadRecentRatesAsync();
            if (json) WriteJson(new { schemaVersion = 1, running, rates });
            else
            {
                foreach (var row in rates)
                    Console.WriteLine($"{row.Application.Name,-32} {ByteFormatter.Format((long)row.ObservedBytesReceivedPerSecond),12}/s down {ByteFormatter.Format((long)row.ObservedBytesSentPerSecond),12}/s up");
                if (rates.Count == 0) Console.WriteLine("Recent application rates unavailable.");
            }
            return 0;
        }

        var now = DateTimeOffset.UtcNow;
        var windows = await history.ReadCoverageAsync(DateTimeOffset.UnixEpoch, now.AddSeconds(1), 10);
        if (json) WriteJson(new { schemaVersion = 1, running, coverage = windows });
        else
        {
            Console.WriteLine(running ? "Application capture active." : "Application capture inactive.");
            if (windows.Count > 0)
            {
                var last = windows[0];
                Console.WriteLine($"Last interval ended {last.ToUtc:O} ({last.Mechanism}, {last.Precision}).");
                Console.WriteLine(last.EventsLost is { } lost ? $"Reported events lost: {lost}." : "Event loss count unavailable.");
                if (last.OverflowObservations != 0) Console.WriteLine($"Overflow or unreadable observations: {last.OverflowObservations}.");
                if (last.Interruption is not null) Console.WriteLine(last.Interruption);
            }
        }
        return 0;
    }

    private static async Task<int> MonitorAsync(string[] arguments)
    {
        if (!ValidateOptions(arguments, [], ["--seconds"])) return 2;
        var seconds = ReadPositiveInteger(arguments, "--seconds", 60, 1, 86400);
        if (seconds is null) return 2;
        var candidate = ApplicationTrafficProviders.ForCurrentPlatform();
        var availability = candidate.GetAvailability();
        if (candidate is not IApplicationTrafficCaptureProvider provider || !availability.IsAvailable)
        {
            Console.Error.WriteLine($"Per-application traffic capture is unavailable ({availability.PlatformMechanism}): {availability.Limitations}");
            return 1;
        }

        Console.WriteLine($"Capturing {availability.PlatformMechanism} application traffic for up to {seconds} seconds. Press Ctrl+C to stop.");
        Console.WriteLine("Application and interface totals cover different measurement scopes.");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(seconds.Value));
        ConsoleCancelEventHandler cancel = (_, eventArgs) => { eventArgs.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += cancel;
        var history = new ApplicationTrafficHistory();
        long bytes = 0, lost = 0, overflow = 0;
        var measured = false;
        try
        {
            await new ApplicationTrafficControl().CaptureAsync(provider, batch =>
            {
                history.Append(batch);
                bytes += batch.Buckets.Sum(row => row.BytesReceived + row.BytesSent);
                lost += batch.EventsLost ?? 0;
                overflow += batch.OverflowObservations;
                measured |= batch.Capability.Precision != AppTrafficPrecision.Unavailable;
                if (batch.Interruption is not null && !batch.IsFinal) Console.Error.WriteLine(batch.Interruption);
                return ValueTask.CompletedTask;
            }, cancellation.Token);
        }
        finally { Console.CancelKeyPress -= cancel; }
        if (!measured)
        {
            Console.Error.WriteLine("No measured application traffic interval was completed.");
            return 1;
        }
        Console.WriteLine($"Recorded {ByteFormatter.Format(bytes)} in measured application intervals.");
        if (lost != 0 || overflow != 0) Console.Error.WriteLine($"Partial capture: {lost} reported events lost; {overflow} overflow or unreadable observations.");
        return 0;
    }

    private static int Stop(string[] arguments)
    {
        if (!ValidateOptions(arguments, [], [])) return 2;
        Console.WriteLine(new ApplicationTrafficControl().RequestStop()
            ? "Application capture stop requested."
            : "Application capture is inactive.");
        return 0;
    }

    private static string Csv(string value)
    {
        var first = value.AsSpan().TrimStart();
        if (!first.IsEmpty && first[0] is '=' or '+' or '-' or '@' || value.StartsWith('\t') || value.StartsWith('\r') || value.StartsWith('\n'))
            value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private static void WriteJson<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value, Json));

    private static string Trim(string value, int width)
    {
        var safe = string.Concat(value.Select(character => char.IsControl(character) ? ' ' : character));
        return safe.Length <= width ? safe : safe[..(width - 1)] + "…";
    }

    private static int Usage()
    {
        Console.Error.WriteLine("Usage: octetledger apps [capabilities|status|live] [--json]");
        Console.Error.WriteLine("       octetledger apps monitor [--seconds N] | apps stop");
        Console.Error.WriteLine("       octetledger apps [top|history --id ID] [--days N] [--count N] [--offset N] [--format text|json|csv]");
        Console.Error.WriteLine("       Top can be filtered with --search TEXT or --id ID and ordered with --sort total|received|sent|name.");
        return 2;
    }
}
