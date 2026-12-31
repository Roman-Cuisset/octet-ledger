using System.Globalization;
using System.Reflection;
using System.Text.Json;
using OctetLedger.Core;
using OctetLedger.Cli;
using static OctetLedger.Cli.CommandLineArguments;

Console.OutputEncoding = System.Text.Encoding.UTF8;
var effectiveArgs = args.ToList();
var dataDirectoryIndex = effectiveArgs.FindIndex(value => string.Equals(value, "--data-dir", StringComparison.OrdinalIgnoreCase));
if (dataDirectoryIndex >= 0)
{
    if (dataDirectoryIndex + 1 >= effectiveArgs.Count ||
        string.IsNullOrWhiteSpace(effectiveArgs[dataDirectoryIndex + 1]) ||
        effectiveArgs[dataDirectoryIndex + 1].StartsWith('-') ||
        effectiveArgs.Count(value => string.Equals(value, "--data-dir", StringComparison.OrdinalIgnoreCase)) != 1)
    {
        Console.Error.WriteLine("--data-dir requires a directory path.");
        return 2;
    }
    try
    {
        AppDataPaths.ConfigureDataDirectory(effectiveArgs[dataDirectoryIndex + 1]);
    }
    catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
    {
        Console.Error.WriteLine($"Invalid --data-dir: {exception.Message}");
        return 2;
    }
    effectiveArgs.RemoveRange(dataDirectoryIndex, 2);
}
var command = effectiveArgs.FirstOrDefault()?.ToLowerInvariant() ?? "summary";
var rest = effectiveArgs.Skip(1).ToArray();
int exitCode;
try
{
    if (command is not ("collector" or "monitor" or "version" or "--version" or "help" or "--help" or "-h"))
        CollectorTaskManager.MigratePortableRegistration();
    exitCode = command switch
    {
        "summary" => ShowSummary(rest),
        "interfaces" or "iflist" => ShowInterfaces(rest),
        "interface" => ManageInterface(rest),
        "live" => await ShowLiveAsync(rest),
        "collect" => rest.Length == 0 ? CollectOnce() : UnexpectedArguments("collect"),
        "monitor" => await MonitorAsync(rest),
        "today" => ShowReport(ReportKind.Today, rest),
        "total" => ShowReport(ReportKind.Total, rest),
        "hourly" => ShowReport(ReportKind.Hourly, rest),
        "daily" => ShowReport(ReportKind.Daily, rest),
        "weekly" => ShowReport(ReportKind.Weekly, rest),
        "monthly" => ShowReport(ReportKind.Monthly, rest),
        "top" => ShowReport(ReportKind.Top, rest),
        "collector" => ManageCollector(rest),
        "database" or "db" => ManageDatabase(rest),
        "update" => await UpdateCommand.RunAsync(rest, GetCurrentVersion()),
        "budget" when rest.Length == 0 || rest[0].ToLowerInvariant() is "status" or "set" or "remove" => BudgetCommand.Run(rest),
        "compare" when rest.Length == 2 && rest.All(argument => !argument.StartsWith('-')) => ComparisonCommand.Run(rest),
        "stats" or "compare" or "forecast" or "budget" or "alerts" or "report" => await AnalyticsCommand.RunAsync(command, rest),
        "dashboard" => await DashboardCommand.RunAsync(rest),
        "apps" => await ApplicationTrafficCommand.RunAsync(rest),
        "status" => rest.Length == 0 ? ShowStatus() : UnexpectedArguments("status"),
        "history" => ShowHistory(rest),
        "diagnostics" => DiagnosticsCommand.RunDiagnostics(GetCurrentVersion(), rest),
        "doctor" => DiagnosticsCommand.RunDoctor(GetCurrentVersion(), rest),
        "help" or "--help" or "-h" => ShowHelp(rest),
        "version" or "--version" => DiagnosticsCommand.ShowVersion(GetCurrentVersion(), rest),
        _ => UnknownCommand(command)
    };
}
catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or
                                Microsoft.Data.Sqlite.SqliteException or System.ComponentModel.Win32Exception or TimeoutException or InvalidOperationException)
{
    Console.Error.WriteLine($"OctetLedger: {exception.Message}");
    return 1;
}
if (exitCode == 0 && command is "summary" or "status")
    await UpdateCommand.MaybeNotifyAsync(GetCurrentVersion());
return exitCode;

static int ShowSummary(string[] arguments)
{
    if (!ValidateOptions(arguments, ["--all"], ["--interface", "-i"])) return 2;
    if (HasFlag(arguments, "--all") && (ReadOption(arguments, "--interface") is not null || ReadOption(arguments, "-i") is not null))
    { Console.Error.WriteLine("Use either --all or --interface, not both."); return 2; }
    var selected = SelectSnapshots(NetworkInterfaceReader.ReadDistinct(), arguments);
    if (selected is null) return 2;
    var platformLabel = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : OperatingSystem.IsMacOS() ? "macOS" : "system";
    Console.WriteLine($"OctetLedger — current {platformLabel} interface counters\n");
    if (selected.Count == 0)
    {
        Console.Error.WriteLine("No active network interface was found.");
        return 1;
    }
    foreach (var snapshot in selected)
    {
        Console.WriteLine(snapshot.Name);
        Console.WriteLine($"  Received  {ByteFormatter.Format(snapshot.BytesReceived),12}");
        Console.WriteLine($"  Sent      {ByteFormatter.Format(snapshot.BytesSent),12}");
        Console.WriteLine($"  Total     {ByteFormatter.Format(snapshot.BytesReceived + snapshot.BytesSent),12}");
    }
    Console.WriteLine($"\nThese are live {platformLabel} counters, not OctetLedger history. They can reset after a reboot,");
    Console.WriteLine("driver restart, or adapter disable/enable. Use 'octetledger today' for recorded traffic.");
    return 0;
}

static int ShowInterfaces(string[] arguments)
{
    if (!ValidateOptions(arguments, ["--all"], [])) return 2;
    var interfaces = HasFlag(arguments, "--all") ? NetworkInterfaceReader.ReadAll() : NetworkInterfaceReader.ReadDistinct();
    var preferred = OctetLedgerSettings.Load().PreferredInterfaceId;
    Console.WriteLine($"{"Default",-7} {"Status",-10} {"Name",-28} {"Type",-18} {"Received",12} {"Sent",12}");
    Console.WriteLine(new string('-', 94));
    foreach (var snapshot in interfaces)
    {
        var marker = string.Equals(snapshot.Id, preferred, StringComparison.OrdinalIgnoreCase) ? "*" : "";
        Console.WriteLine($"{marker,-7} {snapshot.Status,-10} {Trim(snapshot.Name, 28),-28} {Trim(snapshot.Type, 18),-18} " +
                          $"{ByteFormatter.Format(snapshot.BytesReceived),12} {ByteFormatter.Format(snapshot.BytesSent),12}");
    }
    var platformLabel = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : OperatingSystem.IsMacOS() ? "macOS" : "system";
    Console.WriteLine($"\nCurrent {platformLabel} counters; values can reset independently of OctetLedger history.");
    return 0;
}

static int ManageInterface(string[] arguments)
{
    var action = arguments.FirstOrDefault()?.ToLowerInvariant() ?? "show";
    var settings = OctetLedgerSettings.Load();
    var snapshots = NetworkInterfaceReader.ReadDistinct();
    switch (action)
    {
        case "show":
            if (arguments.Length > 1) { Console.Error.WriteLine("Usage: octetledger interface show"); return 2; }
            var selected = NetworkInterfaceSelector.SelectPrimary(snapshots, settings.PreferredInterfaceId);
            if (selected is null) { Console.Error.WriteLine("No active network interface was found."); return 1; }
            Console.WriteLine($"Default interface: {selected.Name}");
            Console.WriteLine(settings.PreferredInterfaceId is null ? "Selection: automatic" : "Selection: saved by user");
            return 0;
        case "set":
            var selector = string.Join(' ', arguments.Skip(1));
            if (string.IsNullOrWhiteSpace(selector)) { Console.Error.WriteLine("Usage: octetledger interface set <name-or-id>"); return 2; }
            var match = NetworkInterfaceSelector.Resolve(snapshots, selector);
            if (match is null) { Console.Error.WriteLine($"Interface '{selector}' was not found."); return 1; }
            OctetLedgerSettings.Update(current => current with { PreferredInterfaceId = match.Id });
            Console.WriteLine($"Default interface set to: {match.Name}");
            return 0;
        case "clear":
            if (arguments.Length > 1) { Console.Error.WriteLine("Usage: octetledger interface clear"); return 2; }
            OctetLedgerSettings.Update(current => current with { PreferredInterfaceId = null });
            Console.WriteLine("Default interface selection is now automatic.");
            return 0;
        default:
            Console.Error.WriteLine("Usage: octetledger interface [show|set <name-or-id>|clear]");
            return 2;
    }
}

static async Task<int> ShowLiveAsync(string[] arguments)
{
    if (!ValidateOptions(arguments, [], ["--interval", "--interface", "-i"])) return 2;
    var intervalText = ReadOption(arguments, "--interval") ?? "1";
    if (!double.TryParse(intervalText, CultureInfo.InvariantCulture, out var interval) || !double.IsFinite(interval) || interval is < 0.2 or > 60)
    { Console.Error.WriteLine("--interval must be between 0.2 and 60 seconds."); return 2; }
    var snapshots = NetworkInterfaceReader.ReadDistinct();
    var selector = ReadOption(arguments, "--interface") ?? ReadOption(arguments, "-i");
    var first = selector is null
        ? NetworkInterfaceSelector.SelectPrimary(snapshots, OctetLedgerSettings.Load().PreferredInterfaceId)
        : NetworkInterfaceSelector.Resolve(snapshots, selector);
    if (first is null)
    {
        Console.Error.WriteLine(selector is null ? "No active network interface was found." : $"Interface '{selector}' was not found.");
        return 1;
    }
    var platformLabel = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : OperatingSystem.IsMacOS() ? "macOS" : "system";
    Console.WriteLine($"Live rate on {first.Name} (measured between {platformLabel} counter reads). Press Ctrl+C to stop.");
    Console.WriteLine($"{"Time",10} {"Download",16} {"Upload",16} {"Total",16}");
    using var cancellation = CreateCancellation();
    var previous = first;
    try
    {
        while (!cancellation.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), cancellation.Token);
            var current = NetworkInterfaceReader.Find(previous.Id);
            if (current is null) { Console.Error.WriteLine("The selected interface is no longer available."); return 1; }
            var rate = TrafficRateCalculator.Calculate(previous, current);
            Console.WriteLine($"{current.CapturedAt:HH:mm:ss} {ByteFormatter.FormatRate(rate.ReceivedBytesPerSecond),16} " +
                              $"{ByteFormatter.FormatRate(rate.SentBytesPerSecond),16} {ByteFormatter.FormatRate(rate.TotalBytesPerSecond),16}");
            previous = current;
        }
    }
    catch (OperationCanceledException) { }
    return 0;
}

static int CollectOnce()
{
    using var store = new TrafficStore();
    var result = store.CollectCurrent(NetworkInterfaceReader.ReadDistinct);
    Console.WriteLine($"Collected {result.InterfacesObserved} interfaces: {ByteFormatter.Format(result.BytesReceived)} received, " +
                      $"{ByteFormatter.Format(result.BytesSent)} sent.");
    if (result.BaselinesCreated > 0) Console.WriteLine($"Initialized {result.BaselinesCreated} new interface baselines.");
    new AutomaticRetention().RunIfDue(store, DateTimeOffset.UtcNow);
    AutomaticBackup.RunIfDue(DateTimeOffset.UtcNow);
    return 0;
}

static async Task<int> MonitorAsync(string[] arguments)
{
    if (!ValidateOptions(arguments, ["--quiet", "--background"], ["--interval"])) return 2;
    var intervalText = ReadOption(arguments, "--interval") ?? OctetLedgerDefaults.CollectionIntervalSeconds.ToString(CultureInfo.InvariantCulture);
    if (!double.TryParse(intervalText, CultureInfo.InvariantCulture, out var interval) || !double.IsFinite(interval) || interval is < 1 or > 3600)
    { Console.Error.WriteLine("--interval must be between 1 and 3600 seconds."); return 2; }
    var quiet = HasFlag(arguments, "--quiet");
    var background = HasFlag(arguments, "--background");
    if (background && CollectorTaskManager.StopRequested) return 0;
    var backgroundClaimed = false;
    if (background)
    {
        try
        {
            if (!CollectorTaskManager.TryClaimBackgroundProcess()) return 3; // Another collector already owns this data directory.
            backgroundClaimed = true;
        }
        catch (Exception exception)
        {
            CollectorTaskManager.RecordBackgroundError(exception);
            return 1;
        }
    }
    try
    {
        using var cancellation = CreateCancellation();
        var wake = background ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        using var stopWatcher = wake is not null ? CollectorTaskManager.WatchStopRequests(wake) : null;
        var retention = new AutomaticRetention();
        if (!quiet) Console.WriteLine($"Collecting every {interval:0.##} seconds. Press Ctrl+C to stop.");
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                if (background && CollectorTaskManager.StopRequested) return 0;
                try
                {
                    using var store = new TrafficStore();
                    var result = store.CollectCurrent(NetworkInterfaceReader.ReadDistinct);
                    if (background) CollectorTaskManager.MarkBackgroundReady();
                    if (!quiet) Console.WriteLine($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}  ↓ {ByteFormatter.Format(result.BytesReceived),10}  ↑ {ByteFormatter.Format(result.BytesSent),10}");
                    retention.RunIfDue(store, DateTimeOffset.UtcNow);
                    AutomaticBackup.RunIfDue(DateTimeOffset.UtcNow);
                }
                catch (Exception exception) when (background)
                {
                    CollectorTaskManager.RecordBackgroundError(exception);
                }
                var delay = Task.Delay(TimeSpan.FromSeconds(interval), cancellation.Token);
                if (wake is not null && await Task.WhenAny(delay, wake.Task) == wake.Task) return 0;
                await delay;
            }
        }
        catch (OperationCanceledException) { }
        return 0;
    }
    finally
    {
        if (backgroundClaimed)
        {
            try
            {
                CollectorTaskManager.ReleaseBackgroundProcess();
            }
            catch (Exception exception)
            {
                CollectorTaskManager.RecordBackgroundError(exception);
            }
        }
    }
}

static int ShowReport(ReportKind kind, string[] arguments)
{
    var countOption = kind switch
    {
        ReportKind.Hourly => "--hours",
        ReportKind.Daily or ReportKind.Top => "--days",
        ReportKind.Weekly => "--weeks",
        ReportKind.Monthly => "--months",
        _ => null
    };
    var valueOptions = new List<string> { "--interface", "-i", "--csv" };
    if (countOption is not null) valueOptions.Add(countOption);
    if (!ValidateOptions(arguments, ["--all", "--json"], valueOptions)) return 2;
    if (HasFlag(arguments, "--json") && ReadOption(arguments, "--csv") is not null)
    { Console.Error.WriteLine("Use either --json or --csv, not both."); return 2; }
    if (HasFlag(arguments, "--all") && (ReadOption(arguments, "--interface") is not null || ReadOption(arguments, "-i") is not null))
    { Console.Error.WriteLine("Use either --all or --interface, not both."); return 2; }

    var now = DateTimeOffset.Now;
    int? count;
    DateTimeOffset startUtc;
    switch (kind)
    {
        case ReportKind.Total:
            count = 1; startUtc = DateTimeOffset.UnixEpoch; break;
        case ReportKind.Today:
            count = 1; startUtc = LocalTimeToUtc(now.Date); break;
        case ReportKind.Hourly:
            count = ReadPositiveInteger(arguments, "--hours", 24, 1, 744);
            startUtc = LocalTimeToUtc(new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0).AddHours(-(count.GetValueOrDefault() - 1))); break;
        case ReportKind.Daily:
            count = ReadPositiveInteger(arguments, "--days", 30, 1, 3660);
            startUtc = LocalTimeToUtc(now.Date.AddDays(-(count.GetValueOrDefault() - 1))); break;
        case ReportKind.Weekly:
            count = ReadPositiveInteger(arguments, "--weeks", 12, 1, 520);
            var monday = now.Date.AddDays(-(((int)now.DayOfWeek + 6) % 7));
            startUtc = LocalTimeToUtc(monday.AddDays(-7 * (count.GetValueOrDefault() - 1))); break;
        case ReportKind.Monthly:
            count = ReadPositiveInteger(arguments, "--months", 12, 1, 120);
            startUtc = LocalTimeToUtc(new DateTime(now.Year, now.Month, 1).AddMonths(-(count.GetValueOrDefault() - 1))); break;
        default:
            count = ReadPositiveInteger(arguments, "--days", 10, 1, 1000);
            startUtc = LocalTimeToUtc(now.Date.AddYears(-10)); break;
    }
    if (count is null) return 2;
    using var store = new TrafficStore();
    var preferred = OctetLedgerSettings.Load().PreferredInterfaceId;
    if (kind == ReportKind.Total)
    {
        IReadOnlyList<TrafficReportRow> totalRows = store.ReadTotalReportRows(DateTimeOffset.UtcNow);
        string totalScope;
        if (HasFlag(arguments, "--all"))
        {
            totalScope = "all stored interfaces";
        }
        else
        {
            var selector = ReadOption(arguments, "--interface") ?? ReadOption(arguments, "-i");
            totalRows = TrafficReport.SelectInterfaceRows(totalRows, selector, preferred);
            totalScope = selector is not null
                ? $"interface '{selector}' across all recorded history"
                : totalRows.Any(row => string.Equals(row.InterfaceId, preferred, StringComparison.OrdinalIgnoreCase))
                    ? $"saved preference '{totalRows[0].InterfaceName}' across all recorded history"
                : totalRows.Select(row => row.InterfaceId).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).Count() > 1
                    ? "physical interfaces across all recorded history"
                    : totalRows.Count > 0 ? $"historical interface '{totalRows[0].InterfaceName}' across all recorded history" : "all recorded history";
        }
        return OutputReport(totalRows, arguments, totalScope, store, startUtc, now.ToUniversalTime());
    }

    var allBuckets = store.ReadBuckets(startUtc);
    IReadOnlyList<TrafficBucket> buckets;
    string scope;
    if (HasFlag(arguments, "--all"))
    {
        buckets = allBuckets;
        scope = "all stored interfaces in the requested period";
    }
    else
    {
        var selector = ReadOption(arguments, "--interface") ?? ReadOption(arguments, "-i");
        buckets = TrafficReport.SelectInterface(allBuckets, selector, preferred);
        scope = selector is not null
            ? $"interface '{selector}' in the requested period"
            : buckets.Any(bucket => string.Equals(bucket.InterfaceId, preferred, StringComparison.OrdinalIgnoreCase))
                ? $"saved preference '{buckets[0].InterfaceName}' in the requested period"
            : buckets.Select(bucket => bucket.InterfaceId).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).Count() > 1
                ? "physical interfaces in the requested period"
                : buckets.Count > 0 ? $"historical interface '{buckets[0].InterfaceName}' in the requested period" : "the requested period";
    }
    IReadOnlyList<TrafficReportRow> rows = kind switch
    {
        ReportKind.Total => TrafficReport.Total(buckets),
        ReportKind.Today => TrafficReport.Daily(buckets),
        ReportKind.Hourly => TrafficReport.Hourly(buckets),
        ReportKind.Daily => TrafficReport.Daily(buckets),
        ReportKind.Weekly => TrafficReport.Weekly(buckets),
        ReportKind.Monthly => TrafficReport.Monthly(buckets),
        _ => TrafficReport.TopDays(buckets, count.Value)
    };
    return OutputReport(rows, arguments, scope, store, startUtc, now.ToUniversalTime());
}

static int OutputReport(IReadOnlyList<TrafficReportRow> rows, string[] arguments, string scope,
    TrafficStore store, DateTimeOffset fromUtc, DateTimeOffset toUtc)
{
    if (HasFlag(arguments, "--json")) { Console.WriteLine(TrafficReportExporter.ToJson(rows)); return 0; }
    var csvPath = ReadOption(arguments, "--csv");
    if (csvPath is not null)
    {
        TrafficReportExporter.WriteCsv(csvPath, rows);
        Console.WriteLine($"CSV saved to: {Path.GetFullPath(csvPath)}");
        return 0;
    }
    PrintReport(rows, scope, store.ReadCollectionHistory(fromUtc, toUtc), HasFlag(arguments, "--all"));
    return 0;
}

static void PrintReport(IReadOnlyList<TrafficReportRow> rows, string scope, CollectionHistory history, bool showAllInterfaces = false)
{
    var collector = AppDataPaths.IsPortable
        ? new CollectorTaskStatus(false, "Portable/manual collection")
        : CollectorTaskManager.GetStatus();
    ReportConsoleWriter.Write(rows, scope, collector, history, Console.Out, Console.Error, showAllInterfaces);
}


static int ShowHistory(string[] arguments)
{
    if (!ValidateOptions(arguments, ["--json"], ["--days"])) return 2;
    var days = ReadPositiveInteger(arguments, "--days", 7, 1, 3660);
    if (days is null) return 2;
    var now = DateTimeOffset.UtcNow;
    var from = LocalTimeToUtc(DateTime.Today.AddDays(-(days.Value - 1)));
    using var store = new TrafficStore();
    var history = store.ReadCollectionHistory(from, now);
    var collector = AppDataPaths.IsPortable
        ? new CollectorTaskStatus(false, "Portable/manual collection")
        : CollectorTaskManager.GetStatus();
    var lastSuccessUtc = store.GetStatus().LastCollectionUtc;
    var nextExpectedUtc = CollectionDisplay.NextExpectedUtc(collector, lastSuccessUtc);
    var events = CollectorTaskManager.ReadEvents(from, now);
    if (HasFlag(arguments, "--json"))
    {
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            generatedAt = now,
            scope = "collector-wide",
            collectorState = collector.State,
            lastSuccessUtc,
            nextExpectedUtc,
            history,
            events
        }, JsonSerializerOptions.Web));
        return 0;
    }
    Console.WriteLine($"Collector: {collector.State}");
    Console.WriteLine($"Last success: {CollectionDisplay.Timestamp(lastSuccessUtc)}");
    Console.WriteLine($"Next expected: {(nextExpectedUtc is null ? "not scheduled / first success pending" : CollectionDisplay.Timestamp(nextExpectedUtc))}");
    CollectionDisplay.WriteHistory(history, Console.Out);
    Console.WriteLine("Known collector events (bounded recent journal; no event does not establish a cause):");
    foreach (var entry in events)
        Console.WriteLine($"  {CollectionDisplay.Timestamp(entry.TimestampUtc)} -> {CollectionDisplay.Timestamp(entry.LastTimestampUtc)}: {entry.Kind} (x{entry.Count})");
    return 0;
}

static int ManageCollector(string[] arguments)
{
    var action = arguments.FirstOrDefault()?.ToLowerInvariant() ?? "status";
    if (arguments.Length > 1 && action != "log")
    { Console.Error.WriteLine("Usage: octetledger collector [install|status|start|stop|restart|uninstall]"); return 2; }
    if (AppDataPaths.IsPortable)
    {
        Console.Error.WriteLine("Collector registration cannot be combined with --data-dir. Use 'octetledger collect --data-dir <directory>' or run 'monitor' in the foreground.");
        return 2;
    }
    try
    {
        switch (action)
        {
            case "log":
                return CollectorTaskManager.RecordLauncherEvent(arguments[1..]);
            case "ensure":
                CollectorTaskManager.EnsureRunning();
                return 0;
            case "install":
                var executable = Environment.ProcessPath;
                var expectedName = OperatingSystem.IsWindows() ? "octetledger.exe" : "octetledger";
                if (string.IsNullOrEmpty(executable) || !string.Equals(Path.GetFileName(executable), expectedName, StringComparison.OrdinalIgnoreCase))
                { Console.Error.WriteLine($"Install the packaged {expectedName} first, then run this command."); return 1; }
                var installStartup = CollectorTaskManager.Start(reinstall: true);
                Console.WriteLine(installStartup == CollectorStartupState.Ready
                    ? $"Automatic collection installed and started (every {OctetLedgerDefaults.CollectionIntervalSeconds} seconds)."
                    : "Automatic collection installed; first collection is still pending.");
                return 0;
            case "status":
                CollectorTaskManager.MigratePortableRegistration();
                var status = CollectorTaskManager.GetStatus();
                var serviceManager = CollectorTaskManager.GetServiceManagerInfo();
                Console.WriteLine($"Collector: {status.State}");
                if (status.Details is not null) Console.WriteLine($"  {status.Details}");
                var autostart = serviceManager.AutostartEnabled switch { true => "enabled", false => "disabled", null => "unknown" };
                Console.WriteLine($"  Service manager: {serviceManager.Manager} ({(serviceManager.Available ? "available" : "unavailable")}, autostart: {autostart})");
                if (serviceManager.LingerEnabled is { } linger)
                    Console.WriteLine($"  systemd linger: {(linger ? "enabled" : "disabled")}");
                return status.Installed ? 0 : 1;
            case "start":
                var startup = CollectorTaskManager.Start();
                Console.WriteLine(startup == CollectorStartupState.Ready
                    ? "Collector started and collecting."
                    : "Collector started; first collection is still pending and will complete automatically.");
                return 0;
            case "stop": CollectorTaskManager.Stop(); Console.WriteLine("Collector stopped."); return 0;
            case "restart":
                var restarted = CollectorTaskManager.Restart();
                Console.WriteLine(restarted == CollectorStartupState.Ready
                    ? "Collector restarted and collecting."
                    : "Collector restarted; first collection is still pending and will complete automatically.");
                return 0;
            case "uninstall": CollectorTaskManager.Uninstall(); Console.WriteLine("Automatic collector removed. Stored statistics were preserved."); return 0;
            default: Console.Error.WriteLine("Usage: octetledger collector [install|status|start|stop|restart|uninstall]"); return 2;
        }
    }
    catch (Exception exception) when (exception is InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception)
    { Console.Error.WriteLine(exception.Message); return 1; }
}

static int ManageDatabase(string[] arguments)
{
    try
    {
        return ManageDatabaseCore(arguments);
    }
    catch (Exception exception) when (exception is ArgumentException or InvalidDataException or IOException or
                                      UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception or
                                      Microsoft.Data.Sqlite.SqliteException)
    {
        Console.Error.WriteLine(exception.Message);
        return 1;
    }
}

static int ManageDatabaseCore(string[] arguments)
{
    var action = arguments.FirstOrDefault()?.ToLowerInvariant() ?? "check";
    if (arguments.Length > 2 || action == "vacuum" && arguments.Length > 1)
    { Console.Error.WriteLine("Usage: octetledger database [check [path]|backup [path]|backup-profile <directory>|export [path]|restore|import <path>|retention [days]|vacuum|auto-backup [status|enable|disable]]"); return 2; }
    switch (action)
    {
        case "check":
            var checkedPath = arguments.Skip(1).FirstOrDefault() ?? AppDataPaths.DatabasePath;
            var result = TrafficStore.CheckIntegrity(checkedPath);
            Console.WriteLine(result.IsHealthy ? "Database integrity: OK" : "Database integrity: FAILED");
            if (!result.IsHealthy) foreach (var message in result.Messages) Console.WriteLine($"  {message}");
            return result.IsHealthy ? 0 : 1;
        case "backup":
        case "export":
            {
                var destination = arguments.Skip(1).FirstOrDefault() ?? Path.Combine(Environment.CurrentDirectory, $"OctetLedger-backup-{DateTime.Now:yyyyMMdd-HHmmss}.db");
                using var store = new TrafficStore();
                Console.WriteLine($"Database backup created: {store.Backup(destination)}");
                Console.WriteLine("Scope: interface database and legacy application rows. Use 'database backup-profile' for both databases.");
                return 0;
            }
        case "backup-profile":
            if (arguments.Length != 2 || string.IsNullOrWhiteSpace(arguments[1]))
            { Console.Error.WriteLine("Usage: octetledger database backup-profile <new-directory>"); return 2; }
            return ApplicationTrafficCommand.BackupProfile(arguments[1]);
        case "restore":
        case "import":
            {
                var source = arguments.Skip(1).FirstOrDefault();
                if (string.IsNullOrWhiteSpace(source))
                { Console.Error.WriteLine("Usage: octetledger database import <path>"); return 2; }
                var collector = AppDataPaths.IsPortable
                    ? new CollectorTaskStatus(false, "Portable/manual collection")
                    : CollectorTaskManager.GetStatus();
                var wasRunning = collector.Installed && (collector.State.StartsWith("Running", StringComparison.Ordinal) ||
                                 collector.State == "Starting, first collection pending");
                if (wasRunning) CollectorTaskManager.Stop();
                DatabaseRestoreResult restored;
                try { restored = TrafficStore.Restore(source); }
                finally { if (wasRunning && collector.Installed) CollectorTaskManager.Start(); }
                Console.WriteLine($"Database restored: {restored.DatabasePath}");
                if (restored.PreviousDatabaseBackupPath is not null)
                    Console.WriteLine($"Previous database preserved: {restored.PreviousDatabaseBackupPath}");
                if (wasRunning && collector.Installed) Console.WriteLine("Collector restarted.");
                return 0;
            }
        case "retention":
            {
                var settings = OctetLedgerSettings.Load();
                var days = settings.RetentionRawDays;
                if (arguments.Length == 2 && (!int.TryParse(arguments[1], out days) || days is < 1 or > 3660))
                { Console.Error.WriteLine("Retention days must be between 1 and 3660."); return 2; }
                using var store = new TrafficStore();
                var retention = store.ApplyRetention(days, DateTimeOffset.UtcNow);
                OctetLedgerSettings.Update(current => current with { RetentionRawDays = days });
                Console.WriteLine($"Archived {retention.RawMinutesArchived} raw minute rows into {retention.DailyRowsWritten} daily rows; retaining {days} raw days.");
                return 0;
            }
        case "auto-backup":
            {
                var setting = arguments.Skip(1).FirstOrDefault()?.ToLowerInvariant() ?? "status";
                var settings = OctetLedgerSettings.Load();
                if (setting == "status")
                {
                    Console.WriteLine($"Automatic backups: {(settings.AutomaticBackups ? "enabled" : "disabled")}");
                    Console.WriteLine($"Last backup: {settings.LastAutomaticBackupUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "never"}");
                    Console.WriteLine($"Directory: {AutomaticBackup.BackupDirectory}");
                    Console.WriteLine("Scope: interface database and legacy application rows.");
                    return 0;
                }
                if (setting is not ("enable" or "disable"))
                { Console.Error.WriteLine("Usage: octetledger database auto-backup [status|enable|disable]"); return 2; }
                OctetLedgerSettings.Update(current => current with { AutomaticBackups = setting == "enable" });
                Console.WriteLine($"Automatic daily backups {(setting == "enable" ? "enabled" : "disabled")}.");
                return 0;
            }
        case "vacuum":
            using (var store = new TrafficStore()) store.Vacuum();
            Console.WriteLine("Database vacuum completed.");
            return 0;
        default: Console.Error.WriteLine("Usage: octetledger database [check [path]|backup [path]|backup-profile <directory>|export [path]|restore|import <path>|retention [days]|vacuum|auto-backup [status|enable|disable]]"); return 2;
    }
}

static int ShowStatus()
{
    using var store = new TrafficStore();
    var status = store.GetStatus();
    var collector = AppDataPaths.IsPortable
        ? new CollectorTaskStatus(false, "Portable/manual collection", "Run 'collect' periodically or keep 'monitor' running with this --data-dir.")
        : CollectorTaskManager.GetStatus();
    var settings = OctetLedgerSettings.Load();
    var windowsInterfaces = NetworkInterfaceReader.ReadDistinct();
    var selected = NetworkInterfaceSelector.SelectPrimary(windowsInterfaces, settings.PreferredInterfaceId);
    Console.WriteLine("OctetLedger status");
    Console.WriteLine($"  Database           {status.DatabasePath}");
    Console.WriteLine($"  Database size      {ByteFormatter.Format(status.DatabaseBytes)}");
    Console.WriteLine($"  Tracked interfaces {status.TrackedInterfaces}");
    Console.WriteLine($"  Stored minutes     {status.StoredMinutes}");
    Console.WriteLine($"  Last collection    {status.LastCollectionUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "never"}");
    var nextExpected = CollectionDisplay.NextExpectedUtc(collector, status.LastCollectionUtc);
    Console.WriteLine($"  Next expected      {(nextExpected is null ? "not scheduled / first success pending" : CollectionDisplay.Timestamp(nextExpected))}");
    Console.WriteLine($"  Default interface  {selected?.Name ?? "none"}");
    Console.WriteLine($"  Saved preference   {settings.PreferredInterfaceId ?? "none (automatic)"}");
    Console.WriteLine($"  Collector          {collector.State}");
    if (collector.Details is not null) Console.WriteLine($"  Collector details  {collector.Details}");
    Console.WriteLine($"  Data mode          {(AppDataPaths.IsPortable ? "portable" : "per-user")}");
    Console.WriteLine($"  Database integrity {(store.CheckIntegrity().IsHealthy ? "healthy" : "FAILED")}");
    Console.WriteLine($"  Raw data retention {settings.RetentionRawDays} days");
    Console.WriteLine($"  Automatic backups  {(settings.AutomaticBackups ? "enabled" : "disabled")}");
    var recentHistory = store.ReadCollectionHistory(LocalTimeToUtc(DateTime.Today.AddDays(-6)), DateTimeOffset.UtcNow);
    Console.WriteLine($"  Observation detail {CollectionDisplay.Timestamp(recentHistory.RawHistoryFromUtc)} onwards; earlier coverage unknown");
    Console.WriteLine($"  Gaps / unknown     {recentHistory.Gaps.Count} interval(s) in the last 7 calendar days; see 'octetledger history'");

    var platformLabel = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : OperatingSystem.IsMacOS() ? "macOS" : "system";
    Console.WriteLine();
    Console.WriteLine($"Current {platformLabel} interfaces (live counters, not OctetLedger history):");
    var activeWindows = windowsInterfaces.Where(snapshot => snapshot.Status == "Up" && snapshot.Type is not ("Loopback" or "Tunnel")).ToArray();
    if (activeWindows.Length == 0)
        Console.WriteLine("  No active interface found.");
    else
        foreach (var iface in activeWindows)
            Console.WriteLine($"  {Trim(iface.Name, 24),-24} {Trim(iface.Type, 18),-18} {ByteFormatter.Format(iface.BytesReceived),12} recv  {ByteFormatter.Format(iface.BytesSent),12} sent");

    Console.WriteLine();
    Console.WriteLine("Stored interface history (OctetLedger recorded data):");
    var storedInterfaces = store.ReadTotalReportRows(DateTimeOffset.UtcNow);
    if (storedInterfaces.Count == 0)
        Console.WriteLine("  No recorded traffic yet. The first collection establishes a baseline.");
    else
    {
        const long significantThreshold = 1_048_576; // 1 MiB
        var significant = storedInterfaces.Where(row => row.TotalBytes >= significantThreshold ||
            NetworkInterfaceSelector.IsLikelyPhysical(row.InterfaceName, row.InterfaceDescription, row.InterfaceType)).ToArray();
        var hidden = storedInterfaces.Count - significant.Length;
        foreach (var row in significant)
            Console.WriteLine($"  {Trim(row.InterfaceName, 24),-24} {ByteFormatter.Format(row.BytesReceived),12} recv  {ByteFormatter.Format(row.BytesSent),12} sent  (all recorded history)");
        if (hidden > 0)
            Console.WriteLine($"  ({hidden} interface(s) with < 1 MiB total hidden; use 'octetledger daily --all' to see all)");
    }

    if (activeWindows.Length > 0 && storedInterfaces.Count > 0)
    {
        Console.WriteLine();
        Console.WriteLine($"{platformLabel} counters and OctetLedger history cover different time windows and can reset independently.");
        Console.WriteLine("Use 'octetledger daily --all' to see all stored interfaces or '--interface <name>' to select one.");
    }
    return 0;
}

static int ShowHelp(string[] arguments)
{
    if (arguments.Length > 1)
    {
        Console.Error.WriteLine("Usage: octetledger help [command]");
        return 2;
    }

    var topic = arguments.FirstOrDefault()?.ToLowerInvariant();
    var text = topic switch
    {
        null => """
            OctetLedger — private cross-platform network usage history

            What do you want to do?

            See current transfer rate:
              octetledger live                  Real-time rate from live OS counters

            See past usage (OctetLedger recorded history):
              octetledger today                 Today's recorded traffic
              octetledger daily --days 30       Last 30 days
              octetledger dashboard             Local web dashboard
              octetledger stats --period month  Consumption, distribution and coverage

            Check that collection works:
              octetledger status                Data source, collector health, interfaces
              octetledger doctor [--json]       Full non-destructive diagnostics
              octetledger history               Collection gaps, zero measurements, known events
              octetledger diagnostics preview   Preview a local privacy-safe support report

            First time?
              octetledger collector install      Start automatic collection every minute
              The first collection creates a baseline; traffic appears after the next sample.

            More commands:
              total, hourly, weekly, monthly, top, budget, compare, forecast, alerts, report
              interfaces, interface, collector, database, update, apps, diagnostics
              Run 'octetledger help <command>' for details.

            Key concept: 'summary', 'interfaces', and 'live' show live OS counters.
            'today', 'daily', and 'dashboard' show OctetLedger's persistent recorded history.
            These are different data sources with different lifetimes.
            """,
        "reports" or "total" or "today" or "hourly" or "daily" or "weekly" or "monthly" or "top" => """
            Usage: octetledger total|today|hourly|daily|weekly|monthly|top [options]

              --hours N, --days N, --weeks N, --months N
              --interface <name-or-id>   Choose one stored interface
              --all                      Separate rows for every interface; VPNs may overlap
              --json                     Stable camel-case JSON output
              --csv <path>               UTF-8 CSV output

            Reports include physical Wi-Fi/Ethernet history by default and exclude VPN/virtual
            adapters to avoid duplicate transport traffic. 'total' covers all recorded history.
            Each row exposes raw counter intervals, daily archives, or mixed precision.
            Long intervals include traffic observed after a gap, not an invented hourly allocation.
            Coverage is collector-wide; use 'octetledger history' for the observation timeline.
            """,
        "history" => """
            Usage: octetledger history [--days N] [--json]

            Shows collector-wide observations, measured zero intervals, no-active-interface samples,
            interruptions and bounded known collector events. Coverage before tracking or beyond
            retained observation detail is unknown. Traffic interface filters do not alter this timeline.
            Sleep/reboot causes are not guessed from elapsed time alone.
            """,
        "diagnostics" => """
            Usage: octetledger diagnostics [preview|export <path>]

            Preview the local JSON support report before exporting it. No automatic upload.
            Raw traffic history, interface names/IDs, personal paths and raw log messages are excluded
            by default. Existing destination files are not overwritten.
            """,
        "collector" => """
            Usage: octetledger collector [install|status|start|stop|restart|uninstall]

            'install' registers per-user automatic collection (Task Scheduler on Windows,
            systemd --user on Linux, launchd LaunchAgent on macOS); no root/admin required.
            Stored statistics survive collector removal and application uninstall.
            """,
        "database" or "db" => """
            Usage: octetledger database <action>

              check [path]               Validate SQLite integrity and OctetLedger schema
              export [path]              Back up the interface database and legacy application rows
              backup-profile <directory> Back up both databases and local budget configuration
              import <path>              Validate and atomically restore a backup
              retention [days]           Archive old minutes into daily totals
              vacuum                     Reclaim unused SQLite space
              auto-backup status|enable|disable
            """,
        "update" => """
            Usage: octetledger update [check|install|rollback|recover|status|enable|disable]

            Installation is always explicit. Downloads are size-limited, checksummed (SHA-256),
            validated, and rollback-capable on Windows, Linux, and macOS. Managed package
            installations (e.g., Homebrew, system packages) are never overwritten.
            Automatic checks only print an availability notice.
            """,
        "stats" or "compare" or "forecast" or "budget" or "alerts" or "report" => AnalyticsCommand.Help,
        "dashboard" => """
            Usage: octetledger dashboard [--port N] [--no-open]

            Serves the local dashboard and budget editor on 127.0.0.1 only.
            """,
        "apps" => """
            Usage: octetledger apps [top|history|capabilities|status|live|monitor|stop|database]

            Use apps capabilities to inspect the local provider, permissions, and measurement scope.
            Start a capture with apps monitor and stop it with Ctrl+C or apps stop.
            Use apps top --format json to retrieve application IDs for apps history --id.
            Use apps database check, backup, or restore to manage the separate application database.
            """,
        "doctor" => """
            Usage: octetledger doctor [--json]

            Runs non-destructive, offline diagnostics covering version, OS/architecture,
            network provider, collector and service manager state, autostart, paths,
            permissions, configuration, SQLite schema/integrity, update availability, and
            platform-specific limitations. Exit codes: 0 healthy, 1 issue(s), 2 bad args.
            """,
        "status" => """
            Usage: octetledger status

            Shows database location, collector health, last success, next expected collection,
            observation detail and interruptions, current OS counters and stored traffic.
            Live OS counters and OctetLedger history cover different time windows.
            """,
        "interfaces" or "iflist" => """
            Usage: octetledger interfaces [--all]

            Lists current OS interface counters. These are live values that can reset after
            a reboot, driver restart, or adapter disable/enable. They are not OctetLedger history.
            Use 'octetledger daily' for recorded traffic.
            """,
        "live" => """
            Usage: octetledger live [--interval N] [--interface <name-or-id>]

            Shows real-time transfer rate measured between successive OS counter reads.
            This is a live measurement, not stored data. Press Ctrl+C to stop.
            """,
        "summary" => """
            Usage: octetledger [summary] [--all] [--interface <name-or-id>]

            Shows current OS interface counters for the selected interface(s).
            These are cumulative values that can reset independently of OctetLedger history.
            Use 'octetledger today' for recorded traffic.
            """,
        _ => null
    };
    if (text is null)
    {
        Console.Error.WriteLine($"No help topic for '{topic}'. Run 'octetledger help'.");
        return 2;
    }
    Console.WriteLine(text);
    return 0;
}


static Version GetCurrentVersion()
{
    var value = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+', '-')[0];
    return Version.TryParse(value, out var version) ? version : new Version(0, 0);
}

static int UnknownCommand(string command) { Console.Error.WriteLine($"Unknown command '{command}'. Run 'octetledger help'."); return 2; }
static int UnexpectedArguments(string command) { Console.Error.WriteLine($"'{command}' does not accept additional arguments."); return 2; }

static IReadOnlyList<NetworkInterfaceSnapshot>? SelectSnapshots(IReadOnlyList<NetworkInterfaceSnapshot> snapshots, string[] arguments)
{
    if (HasFlag(arguments, "--all")) return snapshots.Where(snapshot => snapshot.Status == "Up" && snapshot.Type is not ("Loopback" or "Tunnel")).ToArray();
    var selector = ReadOption(arguments, "--interface") ?? ReadOption(arguments, "-i");
    var match = selector is null ? NetworkInterfaceSelector.SelectPrimary(snapshots, OctetLedgerSettings.Load().PreferredInterfaceId) : NetworkInterfaceSelector.Resolve(snapshots, selector);
    if (selector is not null && match is null) { Console.Error.WriteLine($"Interface '{selector}' was not found."); return null; }
    return match is null ? [] : [match];
}

static CancellationTokenSource CreateCancellation()
{
    var cancellation = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; cancellation.Cancel(); };
    return cancellation;
}

static DateTimeOffset LocalTimeToUtc(DateTime local)
{
    var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
    while (TimeZoneInfo.Local.IsInvalidTime(unspecified)) unspecified = unspecified.AddMinutes(1);
    if (TimeZoneInfo.Local.IsAmbiguousTime(unspecified))
    {
        var offset = TimeZoneInfo.Local.GetAmbiguousTimeOffsets(unspecified).Max();
        return new DateTimeOffset(unspecified, offset).ToUniversalTime();
    }
    return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(unspecified, TimeZoneInfo.Local), TimeSpan.Zero);
}

static string Trim(string value, int maximumLength) => value.Length <= maximumLength ? value : $"{value[..(maximumLength - 1)]}…";

enum ReportKind { Total, Today, Hourly, Daily, Weekly, Monthly, Top }
