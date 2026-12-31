using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OctetLedger.Core;

namespace OctetLedger.Cli;

internal static class DiagnosticsCommand
{
    private static readonly JsonSerializerOptions DiagnosticJsonOptions = new() { WriteIndented = true };

    public static int RunDiagnostics(Version version, string[] arguments) =>
        RunDiagnostics(arguments, () => CaptureDiagnosticReport(version), Console.Out, Console.Error);

    internal static int RunDiagnostics(string[] arguments, Func<string> capture, TextWriter output, TextWriter error)
    {
        var preview = arguments.Length == 0 || arguments is ["preview"];
        if (!preview && arguments is not ["export", _])
        {
            error.WriteLine("Usage: octetledger diagnostics [preview|export <path>]");
            return 2;
        }
        try
        {
            if (!preview && !IsLocalExportPath(arguments[1]))
            {
                error.WriteLine("Diagnostics exports require a local drive; network destinations are not supported.");
                return 2;
            }
            var report = capture();
            if (preview)
            {
                // Preview is exactly the JSON payload used by export. A new invocation takes a new snapshot.
                output.Write(report);
                return 0;
            }
            using var stream = new FileStream(arguments[1], FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.Write(report);
            output.WriteLine("Diagnostics exported locally. No data was sent over the network.");
            return 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Exception messages and destination paths may contain private user or machine information.
            error.WriteLine($"Diagnostics could not be written ({exception.GetType().Name}); existing files are never overwritten.");
            return 1;
        }
    }
    internal static bool IsLocalExportPath(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            return false;
        var root = Path.GetPathRoot(Path.GetFullPath(path))!;
        var driveType = new DriveInfo(root).DriveType;
        if (driveType is DriveType.Fixed or DriveType.Removable or DriveType.Ram)
            return true;
        // On Linux containers/tmpfs/overlayfs, DriveInfo may report Unknown; still reject Network/NoRootDirectory.
        return !OperatingSystem.IsWindows() && driveType == DriveType.Unknown;
    }


    private static string CaptureDiagnosticReport(Version version)
    {
        var now = DateTimeOffset.UtcNow;
        var portable = AppDataPaths.IsPortable;
        CollectorTaskStatus collector;
        try
        {
            collector = portable
                ? new CollectorTaskStatus(false, "Portable/manual collection")
                : CollectorTaskManager.GetStatus();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            System.ComponentModel.Win32Exception or TimeoutException or InvalidOperationException)
        {
            collector = new CollectorTaskStatus(false, "Unavailable");
        }
        var database = File.Exists(AppDataPaths.DatabasePath) ? TrafficStore.CheckIntegrity(AppDataPaths.DatabasePath) : null;
        var applicationDatabase = File.Exists(AppDataPaths.ApplicationTrafficDatabasePath)
            ? ApplicationTrafficHistory.CheckIntegrity(AppDataPaths.ApplicationTrafficDatabasePath) : null;
        return SerializeDiagnosticReport(version, now, collector, portable,
            !portable && CollectorTaskManager.StopRequested, database,
            CollectorTaskManager.ReadEvents(DateTimeOffset.MinValue, now), applicationDatabase);
    }

    internal static string SerializeDiagnosticReport(Version version, DateTimeOffset snapshotUtc,
        CollectorTaskStatus collector, bool portable, bool stopRequested, DatabaseCheckResult? database,
        IReadOnlyList<CollectorEvent> events, DatabaseCheckResult? applicationDatabase = null)
    {
        var timeline = events.Select(item => new
        {
            item.TimestampUtc,
            item.LastTimestampUtc,
            Kind = SafeEventKind(item.Kind),
            item.Count,
            ErrorType = SafeErrorType(item.ErrorType)
        }).ToArray();
        var report = new
        {
            FormatVersion = 1,
            SnapshotUtc = snapshotUtc,
            ApplicationVersion = version.ToString(),
            Platform = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : OperatingSystem.IsMacOS() ? "macOS" : "Other",
            OsVersion = Environment.OSVersion.Version.ToString(),
            OsArchitecture = RuntimeInformation.OSArchitecture.ToString(),
            ProcessArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
            Collection = new
            {
                Mode = portable ? "portable_manual" : "per_user",
                collector.Installed,
                State = SafeCollectorState(collector.State),
                collector.WatchdogInstalled,
                StopRequested = stopRequested,
                collector.ConsecutiveErrors
            },
            Database = new
            {
                SupportedSchemaVersion = TrafficStore.CurrentSchemaVersion,
                Integrity = database is null ? "not_created" : database.IsHealthy ? "healthy" : "failed"
            },
            ApplicationDatabase = new
            {
                SupportedSchemaVersion = ApplicationTrafficHistory.CurrentSchemaVersion,
                Integrity = applicationDatabase is null ? "not_created" : applicationDatabase.IsHealthy ? "healthy" : "failed"
            },
            EventHistory = new
            {
                Coverage = "bounded_retained_history_not_lifetime",
                CountMeaning = "group_count_covers_full_first_to_last_timestamp_span",
                ErrorCounts = timeline.Where(item => item.Kind is "error" or "launcher_error" or "collector_exit")
                    .GroupBy(item => item.ErrorType ?? "OtherError")
                    .Select(group => new { Type = group.Key, Count = group.Sum(item => item.Count) }).ToArray(),
                Events = timeline
            },
            Privacy = new
            {
                NetworkTransfer = false,
                IncludesRawTraffic = false,
                IncludesAdapterIdentifiers = false,
                IncludesHostOrUserIdentifiers = false,
                IncludesPathsOrSettings = false,
                IncludesRawLogsOrExceptionMessages = false
            }
        };
        return JsonSerializer.Serialize(report, DiagnosticJsonOptions) + Environment.NewLine;
    }

    private static string SafeCollectorState(string state) => state switch
    {
        "Portable/manual collection" or "Unavailable" or "Installed, stopped" or "Installation needs repair" or
        "Not installed" or "Starting, first collection pending" or "Running, collection delayed" or
        "Running, retrying after errors" or "Running" or "Running, startup repair needed" => state,
        _ => "Unknown"
    };

    private static string SafeEventKind(string kind) => kind switch
    {
        "started" or "stopped" or "stop_requested" or "watchdog_stale_restart" or "error" or
        "recovery" or "launcher_error" or "collector_exit" => kind,
        _ => "other"
    };

    private static string? SafeErrorType(string? type) => type switch
    {
        null => null,
        "IOException" or "UnauthorizedAccessException" or "InvalidOperationException" or "TimeoutException" or
        "SqliteException" or "Win32Exception" or "NetworkInformationException" or "ArgumentException" or
        "InvalidDataException" or "ObjectDisposedException" or "LauncherError" or "CollectorExit" => type,
        _ => "OtherError"
    };

    public static int ShowVersion(Version version, string[] arguments)
    {
        if (arguments.Length == 0)
        {
            Console.WriteLine($"OctetLedger {version}");
            return 0;
        }
        if (arguments is not ["--verbose"])
        {
            Console.Error.WriteLine("Usage: octetledger version [--verbose]");
            return 2;
        }

        var settings = OctetLedgerSettings.Load();
        var collector = AppDataPaths.IsPortable
            ? new CollectorTaskStatus(false, "Portable/manual collection")
            : CollectorTaskManager.GetStatus();
        var serviceManager = AppDataPaths.IsPortable ? null : CollectorTaskManager.GetServiceManagerInfo();
        var platformName = GetPlatformName();
        Console.WriteLine($"OctetLedger {version}");
        Console.WriteLine($"Platform:      {platformName} ({RuntimeInformation.OSDescription})");
        Console.WriteLine($"Architecture:  {RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()} (OS: {RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()})");
        Console.WriteLine($"Runtime ID:    {UpdateChecker.ResolveRuntimeIdentifier() ?? "unsupported"}");
        Console.WriteLine($"Executable:    {Environment.ProcessPath ?? "unknown"}");
        Console.WriteLine($"Data directory:{AppDataPaths.DataDirectory}");
        Console.WriteLine($"Database:      {AppDataPaths.DatabasePath}");
        Console.WriteLine($"Schema:        v{TrafficStore.CurrentSchemaVersion}");
        Console.WriteLine($"Collector:     {collector.State}");
        if (serviceManager is not null)
            Console.WriteLine($"Service mgr:   {serviceManager.Manager} ({(serviceManager.Available ? "available" : "unavailable")})");
        Console.WriteLine($"Updates:       {(settings.CheckForUpdates ? "enabled" : "disabled")}");
        Console.WriteLine($"Latest known:  {settings.LatestKnownVersion ?? "unknown"}");
        return 0;
    }

    public static int RunDoctor(Version version, string[] arguments) =>
        RunDoctor(version, arguments, Console.Out, Console.Error);

    internal static int RunDoctor(Version version, string[] arguments, TextWriter output, TextWriter error)
    {
        if (!CommandLineArguments.ValidateOptions(arguments, ["--json"], [], error))
            return 2;
        var asJson = CommandLineArguments.HasFlag(arguments, "--json");

        var failures = 0;
        var warnings = new List<string>();
        var platformName = GetPlatformName();
        var osArch = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
        var processArch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        var runtimeId = UpdateChecker.ResolveRuntimeIdentifier();
        var provider = NetworkInterfaceReader.CreatePlatformProvider();

        var executable = Environment.ProcessPath;
        var executableOk = executable is { Length: > 0 } && File.Exists(executable);
        if (!executableOk) failures++;

        var expectedExecutableName = OperatingSystem.IsWindows() ? "octetledger.exe" : "octetledger";
        var pathMatches = FindExecutablesOnPath(expectedExecutableName);
        if (pathMatches.Count == 0) failures++;
        if (pathMatches.Count > 1)
            warnings.Add($"Duplicate PATH entries: {pathMatches.Count} OctetLedger executables found");

        var dataDirExists = Directory.Exists(AppDataPaths.DataDirectory);
        var dataDirWritable = CheckDirectoryOrAncestorWritable(AppDataPaths.DataDirectory, out var dataDirDetail);
        if (!dataDirWritable) failures++;

        var settingsState = "default_not_created";
        OctetLedgerSettings? settings = null;
        string? settingsError = null;
        if (File.Exists(AppDataPaths.SettingsPath))
        {
            try
            {
                settings = OctetLedgerSettings.Load();
                settingsState = "valid";
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                settingsState = "invalid";
                settingsError = exception.Message;
                failures++;
            }
        }
        else
        {
            settings = new OctetLedgerSettings();
        }

        var dbExists = File.Exists(AppDataPaths.DatabasePath);
        var databaseHealthy = false;
        long? dbBytes = null;
        long? walBytes = null;
        int? dbSchemaVersion = null;
        string dbState;
        string dbDetail;
        if (dbExists)
        {
            dbBytes = new FileInfo(AppDataPaths.DatabasePath).Length;
            var walPath = AppDataPaths.DatabasePath + "-wal";
            walBytes = File.Exists(walPath) ? new FileInfo(walPath).Length : 0;
            var integrity = TrafficStore.CheckIntegrity(AppDataPaths.DatabasePath);
            databaseHealthy = integrity.IsHealthy;
            dbSchemaVersion = TryReadSqliteUserVersion(AppDataPaths.DatabasePath);
            if (integrity.IsHealthy)
            {
                dbState = "healthy";
                dbDetail = $"integrity OK (schema v{dbSchemaVersion?.ToString(CultureInfo.InvariantCulture) ?? "?"}, {ByteFormatter.Format(dbBytes.Value)})";
            }
            else
            {
                dbState = "failed";
                dbDetail = string.Join("; ", integrity.Messages);
                failures++;
            }
        }
        else
        {
            dbState = "not_created";
            dbDetail = "not created yet";
            warnings.Add("Database: not created yet");
        }

        var applicationDatabase = File.Exists(AppDataPaths.ApplicationTrafficDatabasePath)
            ? ApplicationTrafficHistory.CheckIntegrity(AppDataPaths.ApplicationTrafficDatabasePath) : null;
        if (applicationDatabase is { IsHealthy: false }) failures++;
        var allInterfaces = NetworkInterfaceReader.ReadDistinct();
        var activeInterfaces = allInterfaces.Where(snapshot => snapshot.Status == "Up").ToArray();
        var physicalInterfaces = activeInterfaces.Where(snapshot => NetworkInterfaceSelector.IsLikelyPhysical(snapshot.Name, snapshot.Description, snapshot.Type)).ToArray();
        if (activeInterfaces.Length == 0) failures++;

        var portable = AppDataPaths.IsPortable;
        CollectorTaskStatus collector;
        CollectorServiceManagerInfo? serviceManager = null;
        var collectorOk = false;
        if (portable)
        {
            collector = new CollectorTaskStatus(false, "Portable/manual collection", "portable; use explicit collect or foreground monitor commands");
            collectorOk = true;
        }
        else
        {
            collector = CollectorTaskManager.GetStatus();
            serviceManager = CollectorTaskManager.GetServiceManagerInfo();
            collectorOk = collector.Installed && collector.State is "Running" or "Starting, first collection pending";
            if (!collectorOk) failures++;
            if (collector.State == "Starting, first collection pending")
                warnings.Add("First collection is still pending; check again in about one minute.");
            if (serviceManager.LingerEnabled == false)
                warnings.Add("systemd linger is disabled (collector runs only during active user sessions).");
        }

        var updaterStatus = "available";
        var updaterDetail = "GitHub Releases HTTPS + SHA-256 verification";
        var rollbackAvailable = false;
        UpdateTransactionState? pendingTx = null;
        if (!string.IsNullOrWhiteSpace(executable))
        {
            var installDir = Path.GetDirectoryName(executable);
            var rollbackName = OperatingSystem.IsWindows() ? "octetledger.rollback.exe" : UnixUpdateManager.RollbackFileName;
            rollbackAvailable = installDir is not null && File.Exists(Path.Combine(installDir, rollbackName));
            if (!OperatingSystem.IsWindows())
            {
                var installInfo = UnixUpdateManager.DetectManagedInstallation(executable);
                pendingTx = UnixUpdateManager.ReadPendingTransaction(executable);
                if (installInfo.IsManaged)
                {
                    updaterStatus = "managed_externally";
                    updaterDetail = $"managed by {installInfo.ManagerHint}; self-update disabled to avoid overwriting package manager files";
                }
                else if (!installInfo.IsWritable)
                {
                    updaterStatus = "read_only_install_dir";
                    updaterDetail = "install directory is not writable by current user";
                }
                else
                {
                    updaterStatus = "available";
                    updaterDetail = "atomic same-filesystem replacement with rollback";
                }
                if (pendingTx is not null)
                {
                    updaterStatus = "interrupted_transaction";
                    updaterDetail = $"pending transaction {pendingTx.TransactionId} at phase '{pendingTx.Phase}'; run 'octetledger update recover'";
                    warnings.Add($"Interrupted update transaction detected ({pendingTx.TransactionId}); run 'octetledger update recover'.");
                }
                else if (UnixUpdateManager.HasTransactionFile(executable))
                {
                    updaterStatus = "corrupt_transaction";
                    updaterDetail = $"unreadable transaction journal '{UnixUpdateManager.TransactionFileName}'; inspect or run 'octetledger update recover'";
                    warnings.Add($"Corrupt or unreadable update transaction file detected ({UnixUpdateManager.TransactionFileName}).");
                }
            }
        }

        var limitations = BuildPlatformLimitations(serviceManager);

        DateTimeOffset? lastCollectionUtc = null;
        int? trackedInterfaces = null;
        long? storedMinutes = null;
        TrafficReportRow[]? storedSummary = null;
        if (databaseHealthy)
        {
            using var store = new TrafficStore();
            var storeStatus = store.GetStatus();
            lastCollectionUtc = storeStatus.LastCollectionUtc;
            trackedInterfaces = storeStatus.TrackedInterfaces;
            storedMinutes = storeStatus.StoredMinutes;
            storedSummary = store.ReadTotalReportRows(DateTimeOffset.UtcNow).ToArray();
        }

        var defaultInterfaceLabel = settings?.PreferredInterfaceId is not null
            ? activeInterfaces.FirstOrDefault(snapshot =>
                string.Equals(snapshot.Id, settings.PreferredInterfaceId, StringComparison.OrdinalIgnoreCase))?.Name ?? settings.PreferredInterfaceId
            : "automatic";

        if (asJson)
        {
            var payload = new
            {
                formatVersion = 2,
                version = version.ToString(),
                platform = platformName,
                osDescription = RuntimeInformation.OSDescription,
                osArchitecture = osArch,
                processArchitecture = processArch,
                runtimeIdentifier = runtimeId,
                networkProvider = provider.SourceName,
                network = new
                {
                    healthy = activeInterfaces.Length > 0,
                    activeInterfaces = activeInterfaces.Length,
                    physicalInterfaces = physicalInterfaces.Length,
                    defaultInterface = defaultInterfaceLabel
                },
                executable = new
                {
                    healthy = executableOk,
                    path = executable,
                    pathMatches = pathMatches.ToArray()
                },
                paths = new
                {
                    dataDirectory = AppDataPaths.DataDirectory,
                    dataDirectoryExists = dataDirExists,
                    dataDirectoryWritable = dataDirWritable,
                    databasePath = AppDataPaths.DatabasePath,
                    applicationDatabasePath = AppDataPaths.ApplicationTrafficDatabasePath,
                    settingsPath = AppDataPaths.SettingsPath,
                    collectorLogPath = CollectorTaskManager.LogPath,
                    serviceUnitPath = serviceManager?.UnitPath
                },
                configuration = new
                {
                    state = settingsState,
                    error = settingsError,
                    preferredInterfaceId = settings?.PreferredInterfaceId,
                    retentionRawDays = settings?.RetentionRawDays,
                    automaticBackups = settings?.AutomaticBackups,
                    checkForUpdates = settings?.CheckForUpdates
                },
                collection = new
                {
                    mode = portable ? "portable" : "per_user",
                    healthy = collectorOk,
                    installed = collector.Installed,
                    state = collector.State,
                    details = collector.Details,
                    consecutiveErrors = collector.ConsecutiveErrors,
                    watchdogInstalled = collector.WatchdogInstalled
                },
                serviceManager = serviceManager is null ? null : new
                {
                    manager = serviceManager.Manager,
                    available = serviceManager.Available,
                    unitFilePresent = serviceManager.UnitFilePresent,
                    autostartEnabled = serviceManager.AutostartEnabled,
                    serviceActive = serviceManager.ServiceActive,
                    unitPath = serviceManager.UnitPath,
                    configuredExecutable = serviceManager.ConfiguredExecutable,
                    lingerEnabled = serviceManager.LingerEnabled,
                    notes = serviceManager.Notes
                },
                storage = new
                {
                    state = dbState,
                    supportedSchemaVersion = TrafficStore.CurrentSchemaVersion,
                    actualSchemaVersion = dbSchemaVersion,
                    databaseBytes = dbBytes,
                    walBytes,
                    lastCollectionUtc,
                    trackedInterfaces,
                    storedMinutes
                },
                applicationDatabase = new
                {
                    state = applicationDatabase is null ? "not_created" : applicationDatabase.IsHealthy ? "healthy" : "failed",
                    supportedSchemaVersion = ApplicationTrafficHistory.CurrentSchemaVersion
                },
                updates = new
                {
                    status = updaterStatus,
                    details = updaterDetail,
                    rollbackAvailable,
                    pendingTransaction = pendingTx?.TransactionId
                },
                limitations,
                warnings,
                failureCount = failures,
                healthy = failures == 0,
                networkTransferPerformed = false,
                destructive = false
            };
            output.WriteLine(JsonSerializer.Serialize(payload, DiagnosticJsonOptions));
            return failures == 0 ? 0 : 1;
        }

        output.WriteLine($"OctetLedger doctor ({version}) — {platformName} ({processArch})");
        output.WriteLine($"INFO  Runtime ID: {runtimeId ?? "unsupported"}, network provider: {provider.SourceName}");
        WriteCheck(output, "Executable", executableOk, executable ?? "unavailable");
        WriteCheck(output, "PATH", pathMatches.Count > 0, pathMatches.Count == 0 ? $"{expectedExecutableName} not found" : string.Join("; ", pathMatches));
        if (pathMatches.Count > 1)
            output.WriteLine($"WARN  Duplicate PATH entries: {pathMatches.Count} OctetLedger executables found");

        WriteCheck(output, "Data directory", dataDirWritable, dataDirDetail);
        if (settingsState == "invalid")
            WriteCheck(output, "Settings", false, $"{AppDataPaths.SettingsPath}: {settingsError}");
        else
            output.WriteLine($"INFO  Settings: {AppDataPaths.SettingsPath} ({settingsState}; retention={settings?.RetentionRawDays ?? 90}d, auto-backup={((settings?.AutomaticBackups ?? false) ? "on" : "off")}, update-check={((settings?.CheckForUpdates ?? true) ? "on" : "off")})");

        if (dbExists)
            WriteCheck(output, "Database", databaseHealthy, dbDetail);
        else
            output.WriteLine($"WARN  Database: not created yet (supported schema v{TrafficStore.CurrentSchemaVersion})");
        if (applicationDatabase is not null)
            WriteCheck(output, "Application database", applicationDatabase.IsHealthy,
                applicationDatabase.IsHealthy ? $"integrity OK (OLAP v{ApplicationTrafficHistory.CurrentSchemaVersion})" :
                "integrity check failed; run 'apps database check' for details");

        WriteCheck(output, "Network", activeInterfaces.Length > 0, $"{activeInterfaces.Length.ToString(CultureInfo.InvariantCulture)} active interface(s), {physicalInterfaces.Length} physical");
        foreach (var iface in physicalInterfaces)
            output.WriteLine($"      {iface.Name} ({iface.Type}): {ByteFormatter.Format(iface.BytesReceived)} recv, {ByteFormatter.Format(iface.BytesSent)} sent [{platformName} counter]");

        if (portable)
            WriteCheck(output, "Collection mode", true, "portable; use explicit collect or foreground monitor commands");
        else
        {
            WriteCheck(output, "Collector", collectorOk, collector.Details is null ? collector.State : $"{collector.State}: {collector.Details}");
            if (collector.State == "Starting, first collection pending")
                output.WriteLine("WARN  First collection is still pending; check again in about one minute.");
            if (serviceManager is not null)
            {
                var auto = serviceManager.AutostartEnabled switch { true => "enabled", false => "disabled", null => "unknown" };
                output.WriteLine($"INFO  Service manager: {serviceManager.Manager} ({(serviceManager.Available ? "available" : "unavailable")}, autostart: {auto})");
                if (serviceManager.UnitPath is not null)
                    output.WriteLine($"INFO  Service unit: {serviceManager.UnitPath}");
                if (serviceManager.LingerEnabled is { } linger)
                    output.WriteLine($"INFO  systemd linger: {(linger ? "enabled" : "disabled (runs during user sessions; explicit opt-in only)")}");
            }
        }

        output.WriteLine($"INFO  Updates: {updaterStatus} ({updaterDetail}; rollback: {(rollbackAvailable ? "available" : "none")})");
        output.WriteLine($"INFO  Collector log: {CollectorTaskManager.LogPath}");

        if (databaseHealthy && storedSummary is not null)
        {
            output.WriteLine($"INFO  Last collection: {lastCollectionUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "never"}");
            output.WriteLine($"INFO  Tracked interfaces: {trackedInterfaces}, stored minutes: {storedMinutes}");
            const long significantThreshold = 1_048_576; // 1 MiB
            var significant = storedSummary.Where(row => row.TotalBytes >= significantThreshold ||
                NetworkInterfaceSelector.IsLikelyPhysical(row.InterfaceName, row.InterfaceDescription, row.InterfaceType)).ToArray();
            var hidden = storedSummary.Length - significant.Length;
            foreach (var row in significant)
                output.WriteLine($"      {row.InterfaceName}: {ByteFormatter.Format(row.BytesReceived)} recv, {ByteFormatter.Format(row.BytesSent)} sent [OctetLedger history]");
            if (hidden > 0)
                output.WriteLine($"      ({hidden} nonphysical interface(s) with < 1 MiB total hidden)");
            if (storedSummary.Length > 0 && activeInterfaces.Length > 0)
                output.WriteLine($"INFO  {platformName} counters and OctetLedger history cover different time windows.");
        }

        output.WriteLine($"INFO  Default interface: {defaultInterfaceLabel}{(settings?.PreferredInterfaceId is not null ? " (saved by user)" : " selection")}");
        if (limitations.Length > 0)
        {
            output.WriteLine("INFO  Platform limitations:");
            foreach (var limitation in limitations)
                output.WriteLine($"      - {limitation}");
        }

        output.WriteLine(failures == 0 ? "Result: healthy" : $"Result: {failures} problem(s) found");
        if (failures > 0)
        {
            output.WriteLine();
            output.WriteLine("Tips: 'octetledger status' shows stored vs live interface data.");
            output.WriteLine("      'octetledger daily --all' shows all stored interfaces.");
            output.WriteLine("      'octetledger daily --interface <name>' filters one adapter.");
        }
        return failures == 0 ? 0 : 1;
    }

    private static string GetPlatformName() =>
        OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : OperatingSystem.IsMacOS() ? "macOS" : "system";

    private static string[] BuildPlatformLimitations(CollectorServiceManagerInfo? serviceManager)
    {
        var items = new List<string>();
        if (OperatingSystem.IsLinux())
        {
            if (serviceManager is { Available: false })
                items.Add("systemd --user is unavailable in this session; background collection requires a manual service manager or 'octetledger monitor'.");
            items.Add("Run 'apps capabilities' to check the local application capture mechanism and permissions.");
            items.Add("Release SHA-256 verification checks archive integrity from the same GitHub Release origin, not independent publisher signing.");
        }
        else if (OperatingSystem.IsMacOS())
        {
            items.Add("macOS IFMIB_IFDATA counters may be quantized to 1 KiB steps; live >4 GiB rollover verification remains pending hardware observation.");
            items.Add("User LaunchAgent runs inside gui/<uid> login sessions (no pre-login root LaunchDaemon).");
            items.Add("Binaries are unsigned; Gatekeeper/SIP/xattrs are never disabled automatically.");
            items.Add("Run 'apps capabilities' to check the local application capture mechanism and permissions.");
            items.Add("Release SHA-256 verification checks archive integrity from the same GitHub Release origin, not independent publisher signing.");
        }
        else if (OperatingSystem.IsWindows())
        {
            items.Add("Release binaries are currently unsigned (SmartScreen may warn on first run).");
        }
        return items.ToArray();
    }

    private static bool CheckDirectoryOrAncestorWritable(string path, out string detail)
    {
        var candidate = Path.GetFullPath(path);
        var targetExists = Directory.Exists(candidate);
        while (!targetExists && !string.IsNullOrEmpty(candidate))
        {
            var parent = Path.GetDirectoryName(candidate);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, candidate, StringComparison.Ordinal))
                break;
            candidate = parent;
            targetExists = Directory.Exists(candidate);
        }

        if (!targetExists)
        {
            detail = $"directory and ancestor do not exist: {path}";
            return false;
        }

        try
        {
            var probe = Path.Combine(candidate, $".write-test-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            detail = Directory.Exists(path) ? path : $"{path} (not created yet; parent '{candidate}' is writable)";
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            detail = exception.Message;
            return false;
        }
    }

    private static int? TryReadSqliteUserVersion(string databasePath)
    {
        try
        {
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version;";
            var result = command.ExecuteScalar();
            return result is long value ? (int)value : null;
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void WriteCheck(TextWriter output, string name, bool success, string details)
    {
        output.WriteLine($"{(success ? "OK  " : "FAIL")}  {name}: {details}");
    }

    internal static IReadOnlyList<string> FindExecutablesOnPath(string fileName)
    {
        var results = new List<string>();
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.GetFullPath(Path.Combine(entry.Trim('"'), fileName));
                if (File.Exists(candidate) && !results.Contains(candidate, StringComparer.OrdinalIgnoreCase)) results.Add(candidate);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        return results;
    }
}
