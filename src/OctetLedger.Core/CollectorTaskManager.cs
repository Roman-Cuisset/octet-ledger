using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace OctetLedger.Core;

public sealed record CollectorTaskStatus(bool Installed, string State, string? Details = null)
{
    public bool? WatchdogInstalled { get; init; }
    public int ConsecutiveErrors { get; init; }
}

public enum CollectorStartupState
{
    Failed,
    Pending,
    Ready
}

internal sealed class CollectorProcessLock : IDisposable
{
    private FileStream? stream;

    private CollectorProcessLock(FileStream stream)
    {
        this.stream = stream;
    }

    public static CollectorProcessLock? TryAcquire(string name)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)));
        var path = Path.Combine(Path.GetTempPath(), $"octetledger-lock-{key}");
        return TryAcquireFile(path);
    }

    public static CollectorProcessLock? TryAcquireFile(string path)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            var options = OperatingSystem.IsWindows() ? FileOptions.DeleteOnClose : FileOptions.None;
            return new CollectorProcessLock(new FileStream(path, FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None, 1, options));
        }
        catch (IOException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref stream, null)?.Dispose();
    }
}

public sealed record CollectorServiceManagerInfo(
    string Manager,
    bool Available,
    bool UnitFilePresent,
    bool? AutostartEnabled,
    bool? ServiceActive,
    string? UnitPath,
    string? ConfiguredExecutable,
    bool? LingerEnabled,
    string? Notes);

public static class CollectorTaskManager
{
    private static string InstallationId => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(Path.GetFullPath(AppDataPaths.DataDirectory).ToUpperInvariant())))[..16];
    private static string CollectorLockName => $@"Local\OctetLedgerCollector.{InstallationId}";
    private static string CollectorLockPath => Path.Combine(AppDataPaths.DataDirectory, "collector.lock");
    private static string ControlLockName => $"OctetLedgerControl.{InstallationId}";
    private static string ControlLockPath => Path.Combine(AppDataPaths.DataDirectory, "collector-control.lock");
    public static string WatchdogTaskName => $"OctetLedger Watchdog {InstallationId}";
    internal static readonly TimeSpan CollectionDelayThreshold = TimeSpan.FromMinutes(OctetLedgerDefaults.DelayedCollectionMinutes);
    private static CollectorProcessLock? collectorLock;
    private const string RunKey = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run";
    private static string LegacyStartupValueName => $"OctetLedger Collector {InstallationId}";
    private static string LegacyLauncherPath => Path.Combine(AppDataPaths.DataDirectory, "collector.vbs");
    private static string LegacyWatchdogPath => Path.Combine(AppDataPaths.DataDirectory, "collector-watchdog.vbs");
    private static string LauncherPath => Path.Combine(AppDataPaths.DataDirectory, "collector-launcher.exe");
    public static string PidPath => Path.Combine(AppDataPaths.DataDirectory, "collector.pid");
    public static string ReadyPath => Path.Combine(AppDataPaths.DataDirectory, "collector.ready");
    public static string StopPath => Path.Combine(AppDataPaths.DataDirectory, "collector.stop");
    public static string LogPath => Path.Combine(AppDataPaths.DataDirectory, "collector.log");
    public static string ErrorStatePath => Path.Combine(AppDataPaths.DataDirectory, "collector.errors");
    private static BoundedCollectorLog Journal => new(LogPath, ErrorStatePath);

    /// <summary>Reads retained collector-wide events. Group counts cover their full first/last timestamp span.</summary>
    public static IReadOnlyList<CollectorEvent> ReadEvents(DateTimeOffset fromUtc, DateTimeOffset toUtc) =>
        Journal.ReadEvents(fromUtc, toUtc);

    public static int RecordLauncherEvent(string[] arguments)
    {
        if (arguments.Length != 2 || arguments[0] is not ("launcher_error" or "collector_exit") ||
            !int.TryParse(arguments[1], System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var code))
            return 2;
        Journal.Record(arguments[0], DateTimeOffset.UtcNow,
            arguments[0] == "launcher_error" ? "LauncherError" : "CollectorExit",
            code.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return 0;
    }

    private static string SystemdUnitDirectory => Path.Combine(
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } xdg && Path.IsPathRooted(xdg)
            ? xdg
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"),
        "systemd", "user");
    internal const string SystemdUnitName = "octetledger-collector.service";
    public static string SystemdUnitPath => Path.Combine(SystemdUnitDirectory, SystemdUnitName);
    internal const string LaunchAgentLabel = "io.github.romancuisset.octetledger.collector";
    public static string LaunchAgentPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Library", "LaunchAgents", $"{LaunchAgentLabel}.plist");

    public static CollectorTaskStatus GetStatus()
    {
        if (!OperatingSystem.IsWindows())
            return GetUnixStatus();

        var launcherExists = File.Exists(LauncherPath);
        var registered = TaskExists();
        var watchdogInstalled = launcherExists && registered;
        using var process = TryGetRunningProcess();
        var running = process is not null || IsCollectorLockHeld();
        var consecutiveErrors = ReadConsecutiveErrors();
        var status = DetermineStatus(registered, launcherExists, running,
            ReadLastSuccess(), DateTimeOffset.UtcNow, consecutiveErrors) with
        {
            WatchdogInstalled = watchdogInstalled,
            ConsecutiveErrors = consecutiveErrors
        };
        if (!watchdogInstalled && registered)
            return status with { Details = "Independent watchdog is missing. Run 'octetledger collector install' to repair supervision." };
        return status;
    }

    public static CollectorServiceManagerInfo GetServiceManagerInfo()
    {
        if (OperatingSystem.IsWindows())
        {
            var registered = TaskExists();
            var launcherExists = File.Exists(LauncherPath);
            return new CollectorServiceManagerInfo(
                Manager: "Windows Task Scheduler",
                Available: true,
                UnitFilePresent: launcherExists,
                AutostartEnabled: registered,
                ServiceActive: registered && launcherExists,
                UnitPath: WatchdogTaskName,
                ConfiguredExecutable: Environment.ProcessPath,
                LingerEnabled: null,
                Notes: "Per-user scheduled task (LogonTrigger + 1-minute watchdog, LeastPrivilege).");
        }

        if (OperatingSystem.IsLinux())
        {
            var available = IsSystemdUserAvailable();
            var unitExists = File.Exists(SystemdUnitPath);
            var configuredExe = unitExists ? TryReadSystemdExecStart(SystemdUnitPath) : null;
            bool? enabled = null;
            bool? active = null;
            bool? linger = null;
            string? notes;

            if (available)
            {
                var enabledResult = TryRun("systemctl", "--user", "is-enabled", SystemdUnitName);
                if (enabledResult is not null)
                    enabled = enabledResult.Value.Output.Trim() is "enabled" or "enabled-runtime" or "static";
                var activeResult = TryRun("systemctl", "--user", "is-active", SystemdUnitName);
                if (activeResult is not null)
                    active = activeResult.Value.ExitCode == 0 && activeResult.Value.Output.Trim() == "active";
                linger = TryReadLinuxLingerEnabled();
                notes = linger switch
                {
                    true => "systemd --user active; linger is enabled (collector can run without an interactive login session).",
                    false => "systemd --user active; linger is disabled (collector runs during user sessions). For headless servers, the user may explicitly run 'loginctl enable-linger \"$USER\"'.",
                    null => "systemd --user active; linger status could not be determined."
                };
            }
            else
            {
                notes = "systemd --user is unavailable in this session (e.g., non-systemd distro, container, or minimal shell). Use 'octetledger monitor' or your distro's user service manager.";
            }

            if (unitExists && !string.IsNullOrWhiteSpace(configuredExe) && !string.IsNullOrWhiteSpace(Environment.ProcessPath) &&
                !AreSameExecutablePath(configuredExe, Environment.ProcessPath))
            {
                notes += " Registered unit points to a different executable path; run 'octetledger collector install' to update it.";
            }

            return new CollectorServiceManagerInfo(
                Manager: "systemd --user",
                Available: available,
                UnitFilePresent: unitExists,
                AutostartEnabled: enabled,
                ServiceActive: active,
                UnitPath: SystemdUnitPath,
                ConfiguredExecutable: configuredExe,
                LingerEnabled: linger,
                Notes: notes);
        }

        if (OperatingSystem.IsMacOS())
        {
            var available = IsLaunchdUserAvailable();
            var plistExists = File.Exists(LaunchAgentPath);
            var configuredExe = plistExists ? TryReadLaunchAgentExecutable(LaunchAgentPath) : null;
            bool? active = null;
            if (available && plistExists)
            {
                var uid = GetUnixUserId();
                if (uid is not null)
                {
                    var printResult = TryRun("launchctl", "print", $"gui/{uid}/{LaunchAgentLabel}");
                    active = printResult is { ExitCode: 0 };
                }
            }
            var notes = available
                ? "launchd user LaunchAgent (gui/<uid>). Runs while logged in; does not run pre-login without a root LaunchDaemon."
                : "No active macOS launchd user session (gui/<uid>). Run 'octetledger monitor' in the foreground.";
            if (plistExists && !string.IsNullOrWhiteSpace(configuredExe) && !string.IsNullOrWhiteSpace(Environment.ProcessPath) &&
                !AreSameExecutablePath(configuredExe, Environment.ProcessPath))
            {
                notes += " Registered LaunchAgent points to a different executable path; run 'octetledger collector install' to update it.";
            }

            return new CollectorServiceManagerInfo(
                Manager: "launchd (user LaunchAgent)",
                Available: available,
                UnitFilePresent: plistExists,
                AutostartEnabled: plistExists && available,
                ServiceActive: active,
                UnitPath: LaunchAgentPath,
                ConfiguredExecutable: configuredExe,
                LingerEnabled: null,
                Notes: notes);
        }

        return new CollectorServiceManagerInfo("Unavailable", false, false, null, null, null, null, null, "Unsupported operating system.");
    }

    private static CollectorTaskStatus GetUnixStatus()
    {
        var info = GetServiceManagerInfo();
        var unitExists = info.UnitFilePresent;
        using var process = TryGetRunningProcess();
        var running = process is not null || IsCollectorLockHeld();
        var consecutiveErrors = ReadConsecutiveErrors();
        var status = DetermineStatus(unitExists, unitExists, running,
            ReadLastSuccess(), DateTimeOffset.UtcNow, consecutiveErrors) with
        {
            WatchdogInstalled = unitExists && info.Available,
            ConsecutiveErrors = consecutiveErrors
        };
        if (unitExists && !string.IsNullOrWhiteSpace(info.ConfiguredExecutable) &&
            !string.IsNullOrWhiteSpace(Environment.ProcessPath) &&
            !AreSameExecutablePath(info.ConfiguredExecutable, Environment.ProcessPath))
        {
            return status with
            {
                Details = status.Details is null
                    ? $"Registered {info.Manager} service points to '{info.ConfiguredExecutable}'. Run 'octetledger collector install' to update it."
                    : $"{status.Details} Registered service points to a different executable."
            };
        }
        if (!unitExists && OperatingSystem.IsLinux() && !info.Available)
            return status with { Details = "systemd --user is unavailable in this session. Use 'octetledger monitor' in the foreground or a manual service manager." };
        if (!unitExists && OperatingSystem.IsMacOS() && !info.Available)
            return status with { Details = "launchd user session is unavailable. Use 'octetledger monitor' in the foreground." };
        if (unitExists && !info.Available)
            return status with { Details = $"{info.Manager} is unavailable in this session." };
        return status;
    }

    private static bool? TryReadLinuxLingerEnabled()
    {
        try
        {
            var user = Environment.UserName;
            if (string.IsNullOrWhiteSpace(user)) return null;
            var result = TryRun("loginctl", "show-user", user, "-p", "Linger", "--value");
            if (result is null || result.Value.ExitCode != 0) return null;
            var value = result.Value.Output.Trim();
            return value.Equals("yes", StringComparison.OrdinalIgnoreCase)
                ? true
                : value.Equals("no", StringComparison.OrdinalIgnoreCase)
                    ? false
                    : null;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or TimeoutException)
        {
            return null;
        }
    }

    internal static string? TryReadSystemdExecStart(string unitPath)
    {
        try
        {
            if (!File.Exists(unitPath)) return null;
            return ParseSystemdExecStart(File.ReadAllText(unitPath));
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal static string? ParseSystemdExecStart(string unitContent)
    {
        foreach (var rawLine in unitContent.Split('\n'))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith("ExecStart=", StringComparison.Ordinal)) continue;
            var value = line["ExecStart=".Length..].Trim();
            if (value.Length == 0) return null;
            if (value[0] == '"')
            {
                var builder = new StringBuilder();
                for (var i = 1; i < value.Length; i++)
                {
                    if (value[i] == '\\' && i + 1 < value.Length)
                    {
                        builder.Append(value[++i]);
                    }
                    else if (value[i] == '"')
                    {
                        return builder.ToString().Replace("%%", "%", StringComparison.Ordinal);
                    }
                    else
                    {
                        builder.Append(value[i]);
                    }
                }
                return null;
            }
            var space = value.IndexOf(' ');
            var token = space >= 0 ? value[..space] : value;
            return token.Replace("%%", "%", StringComparison.Ordinal);
        }
        return null;
    }

    internal static string? TryReadLaunchAgentExecutable(string plistPath)
    {
        try
        {
            if (!File.Exists(plistPath)) return null;
            return ParseLaunchAgentExecutable(File.ReadAllText(plistPath));
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal static string? ParseLaunchAgentExecutable(string plistContent)
    {
        try
        {
            var doc = System.Xml.Linq.XDocument.Parse(plistContent);
            var dict = doc.Root?.Element("dict");
            if (dict is null) return null;
            var elements = dict.Elements().ToList();
            for (var i = 0; i < elements.Count - 1; i++)
            {
                if (elements[i].Name == "key" && elements[i].Value == "ProgramArguments" && elements[i + 1].Name == "array")
                    return elements[i + 1].Elements("string").FirstOrDefault()?.Value;
            }
            return null;
        }
        catch (System.Xml.XmlException) { return null; }
    }

    private static bool IsSystemdUserAvailable()
    {
        try
        {
            var result = Run("systemctl", "--user", "show-environment");
            return result.ExitCode == 0;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or TimeoutException)
        {
            return false;
        }
    }

    private static bool IsLaunchdUserAvailable()
    {
        try
        {
            var uid = GetUnixUserId();
            if (uid is null) return false;
            var result = Run("launchctl", "print", $"gui/{uid}");
            return result.ExitCode == 0;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or TimeoutException)
        {
            return false;
        }
    }

    private static string? GetUnixUserId()
    {
        try
        {
            var result = Run("id", "-u");
            return result.ExitCode == 0 ? result.Output.Trim() : null;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or TimeoutException)
        {
            return null;
        }
    }

    internal static string BuildSystemdUserUnit(string executablePath, string dataDirectory)
    {
        var escapedExec = QuoteSystemdArgument(executablePath);
        var trimmed = dataDirectory.TrimEnd('/', '\\');
        var lastSlash = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\'));
        var xdgDataHome = lastSlash > 0 ? trimmed[..lastSlash] : null;
        var envLine = string.IsNullOrWhiteSpace(xdgDataHome)
            ? string.Empty
            : $"\nEnvironment={QuoteSystemdArgument($"XDG_DATA_HOME={xdgDataHome}")}";
        return $"""
            [Unit]
            Description=OctetLedger background network traffic collector
            After=network-online.target

            [Service]
            Type=simple
            ExecStart={escapedExec} monitor --quiet --background
            Restart=on-failure
            RestartSec=15
            SuccessExitStatus=3
            SyslogIdentifier=octetledger-collector{envLine}

            [Install]
            WantedBy=default.target
            """;
    }

    internal static string BuildLaunchAgentPlist(string executablePath, string logPath)
    {
        var exe = System.Security.SecurityElement.Escape(executablePath);
        var log = System.Security.SecurityElement.Escape(logPath);
        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
              <key>Label</key>
              <string>{LaunchAgentLabel}</string>
              <key>ProgramArguments</key>
              <array>
                <string>{exe}</string>
                <string>monitor</string>
                <string>--quiet</string>
                <string>--background</string>
              </array>
              <key>ProcessType</key>
              <string>Background</string>
              <key>RunAtLoad</key>
              <true/>
              <key>KeepAlive</key>
              <dict>
                <key>SuccessfulExit</key>
                <false/>
              </dict>
              <key>ThrottleInterval</key>
              <integer>15</integer>
              <key>ExitTimeOut</key>
              <integer>20</integer>
              <key>StandardErrorPath</key>
              <string>{log}</string>
            </dict>
            </plist>
            """;
    }

    internal static string QuoteSystemdArgument(string value)
    {
        var specifierEscaped = value.Replace("%", "%%", StringComparison.Ordinal);
        var needsQuoting = specifierEscaped.Any(ch => char.IsWhiteSpace(ch) || ch is '"' or '\'' or '\\' or '$');
        if (!needsQuoting)
            return specifierEscaped;
        return $"\"{specifierEscaped.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}\"";
    }

    private static void InstallUnix(string executablePath)
    {
        Directory.CreateDirectory(AppDataPaths.DataDirectory);
        if (OperatingSystem.IsLinux())
        {
            if (!IsSystemdUserAvailable())
                throw new InvalidOperationException("systemd --user is not available in this session. Automatic background registration requires an active systemd user session; run 'octetledger monitor' in the foreground instead.");
            Directory.CreateDirectory(SystemdUnitDirectory);
            var hadUnit = File.Exists(SystemdUnitPath);
            var unitTemp = $"{SystemdUnitPath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(unitTemp, BuildSystemdUserUnit(executablePath, AppDataPaths.DataDirectory), new UTF8Encoding(false));
            File.Move(unitTemp, SystemdUnitPath, overwrite: true);
            EnsureSuccess(Run("systemctl", "--user", "daemon-reload"), "reload systemd user units");
            EnsureSuccess(Run("systemctl", "--user", "enable", "--now", SystemdUnitName), "enable OctetLedger collector unit");
            if (hadUnit)
                EnsureSuccess(Run("systemctl", "--user", "restart", SystemdUnitName), "restart OctetLedger collector unit");
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            if (!IsLaunchdUserAvailable())
                throw new InvalidOperationException("No active macOS launchd user session (gui/<uid>) was found. Run 'octetledger monitor' in the foreground instead.");
            var uid = GetUnixUserId() ?? throw new InvalidOperationException("Unable to determine current macOS user ID for LaunchAgent registration.");
            Directory.CreateDirectory(Path.GetDirectoryName(LaunchAgentPath)!);
            var plistTemp = $"{LaunchAgentPath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(plistTemp, BuildLaunchAgentPlist(executablePath, Path.Combine(AppDataPaths.DataDirectory, "launchd.err.log")), new UTF8Encoding(false));
            File.Move(plistTemp, LaunchAgentPath, overwrite: true);
            _ = Run("launchctl", "bootout", $"gui/{uid}/{LaunchAgentLabel}");
            EnsureSuccess(Run("launchctl", "bootstrap", $"gui/{uid}", LaunchAgentPath), "register macOS LaunchAgent");
            return;
        }

        throw new PlatformNotSupportedException("Automatic collector registration is supported on Windows, Linux (systemd --user), and macOS (launchd).");
    }

    private static void UninstallUnix()
    {
        if (OperatingSystem.IsLinux())
        {
            if (IsSystemdUserAvailable())
            {
                _ = Run("systemctl", "--user", "disable", "--now", SystemdUnitName);
                if (File.Exists(SystemdUnitPath)) File.Delete(SystemdUnitPath);
                _ = Run("systemctl", "--user", "daemon-reload");
            }
            else if (File.Exists(SystemdUnitPath))
            {
                File.Delete(SystemdUnitPath);
            }
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            var uid = GetUnixUserId();
            if (uid is not null && IsLaunchdUserAvailable())
                _ = Run("launchctl", "bootout", $"gui/{uid}/{LaunchAgentLabel}");
            if (File.Exists(LaunchAgentPath)) File.Delete(LaunchAgentPath);
        }
    }

    private static bool TaskExists() => Run("schtasks.exe", "/Query", "/TN", WatchdogTaskName).ExitCode == 0;

    private static void Install(string executablePath)
    {
        using var resource = System.Reflection.Assembly.GetEntryAssembly()?.GetManifestResourceStream("OctetLedger.CollectorLauncher")
            ?? throw new InvalidOperationException("Install the packaged Windows executable to register automatic collection.");
        using var launcher = new MemoryStream();
        resource.CopyTo(launcher);
        var bytes = launcher.ToArray();
        var path = LauncherPath;
        var localAppData = Path.GetDirectoryName(AppDataPaths.DataDirectory)!;
        Directory.CreateDirectory(AppDataPaths.DataDirectory);
        // Stop the old worker before removing its launcher, including if it was started by the previous WinGet target.
        if (File.Exists(LegacyLauncherPath) || File.Exists(LegacyWatchdogPath)) StopCore();
        if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
        {
            var staged = $"{path}.{Environment.ProcessId}.tmp";
            try
            {
                File.WriteAllBytes(staged, bytes);
                File.Move(staged, path, overwrite: true);
            }
            finally { File.Delete(staged); }
        }
        var taskFile = Path.Combine(AppDataPaths.DataDirectory, $"watchdog-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(taskFile, BuildWatchdogTaskXml(path, PreferWinGetAlias(executablePath, localAppData),
                localAppData, DateTime.UtcNow.AddMinutes(1)), Encoding.Unicode);
            EnsureSuccess(Run("schtasks.exe", "/Create", "/TN", WatchdogTaskName,
                "/XML", taskFile, "/F"), "register collector watchdog");
        }
        finally
        {
            File.Delete(taskFile);
        }
        RemoveLegacyStartup();
    }

    private static void RemoveLegacyStartup()
    {
        if (Run("reg.exe", "query", RunKey, "/v", LegacyStartupValueName).ExitCode == 0)
            EnsureSuccess(Run("reg.exe", "delete", RunKey, "/v", LegacyStartupValueName, "/f"), "remove previous collector startup");
        var legacy = Run("reg.exe", "query", RunKey, "/v", "OctetLedger Collector");
        if (legacy.ExitCode == 0 && legacy.Output.Contains($"\"{LegacyLauncherPath}\"", StringComparison.OrdinalIgnoreCase))
            EnsureSuccess(Run("reg.exe", "delete", RunKey, "/v", "OctetLedger Collector", "/f"), "remove previous collector startup");
        File.Delete(LegacyLauncherPath);
        File.Delete(LegacyWatchdogPath);
    }

    public static CollectorStartupState Start(bool reinstall = false)
    {
        using var control = AcquireControlLock();
        return StartCore(reinstall, fromWatchdog: false);
    }

    public static CollectorStartupState Restart()
    {
        using var control = AcquireControlLock();
        StopCore();
        return StartCore(reinstall: false, fromWatchdog: false);
    }

    private static CollectorStartupState StartCore(bool reinstall, bool fromWatchdog)
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
            throw new InvalidOperationException("Collector executable could not be located.");

        if (!OperatingSystem.IsWindows())
        {
            File.Delete(StopPath);
            var unitPath = OperatingSystem.IsMacOS() ? LaunchAgentPath : SystemdUnitPath;
            if (reinstall || !File.Exists(unitPath))
                InstallUnix(executable);
            else if (OperatingSystem.IsLinux() && IsSystemdUserAvailable())
                EnsureSuccess(Run("systemctl", "--user", "start", SystemdUnitName), "start OctetLedger collector unit");
            else if (OperatingSystem.IsMacOS() && IsLaunchdUserAvailable())
            {
                var uid = GetUnixUserId();
                if (uid is not null)
                {
                    // Re-bootstrapping starts immediately instead of stalling on ThrottleInterval=15
                    // after an explicit stop/restart (which would trip ExternalProcessTimeoutSeconds).
                    _ = TryRun("launchctl", "bootout", $"gui/{uid}/{LaunchAgentLabel}");
                    EnsureSuccess(Run("launchctl", "bootstrap", $"gui/{uid}", LaunchAgentPath), "start macOS LaunchAgent");
                }
            }
            else
            {
                throw new InvalidOperationException(OperatingSystem.IsLinux()
                    ? "systemd --user is unavailable in this session. Run 'octetledger monitor' in the foreground instead."
                    : "No active macOS launchd user session (gui/<uid>) was found. Run 'octetledger monitor' in the foreground instead.");
            }

            var unixStartup = WaitForStartup(() =>
            {
                using var proc = TryGetRunningProcess();
                var running = proc is not null || IsCollectorLockHeld();
                var success = ReadLastSuccess();
                return (running, proc is not null && success is not null &&
                    success >= proc.StartTime.ToUniversalTime() && DateTimeOffset.UtcNow - success <= CollectionDelayThreshold);
            });
            if (unixStartup is CollectorStartupState.Ready or CollectorStartupState.Pending) return unixStartup;
            throw new InvalidOperationException(DescribeStartupFailure(LogPath, executable));
        }

        if (reinstall || !File.Exists(LauncherPath) || File.Exists(LegacyLauncherPath) ||
            File.Exists(LegacyWatchdogPath) || (!fromWatchdog && !TaskExists())) Install(executable);

        if (!fromWatchdog) File.Delete(StopPath);
        var hadPid = File.Exists(PidPath);
        using var existingProcess = TryGetRunningProcess();
        var lastSuccess = ReadLastSuccess();
        if (existingProcess is not null && lastSuccess is not null &&
            lastSuccess >= existingProcess.StartTime.ToUniversalTime() && DateTimeOffset.UtcNow - lastSuccess <= CollectionDelayThreshold)
            return CollectorStartupState.Ready;
        if (existingProcess is not null && ShouldRestartCollector(lastSuccess,
            existingProcess.StartTime.ToUniversalTime(), DateTimeOffset.UtcNow))
        {
            Journal.Record("watchdog_stale_restart", DateTimeOffset.UtcNow);
            StopCore();
            File.Delete(StopPath);
        }
        if ((existingProcess is null || existingProcess.HasExited) && !IsCollectorLockHeld())
        {
            if (hadPid && existingProcess is null) Journal.Record("collector_exit", DateTimeOffset.UtcNow, "UnexpectedTermination");
            try
            {
                var launch = Run(LauncherPath, executable, Path.GetDirectoryName(AppDataPaths.DataDirectory)!, "worker");
                if (launch.ExitCode != 0) throw new System.ComponentModel.Win32Exception(launch.ExitCode);
            }
            catch (System.ComponentModel.Win32Exception exception)
            {
                Journal.Record("launcher_error", DateTimeOffset.UtcNow, "LauncherError", exception.Message);
                throw new InvalidOperationException($"{DescribeStartupFailure(LogPath, executable)} {exception.Message}", exception);
            }
        }
        var startup = WaitForStartup(() =>
        {
            using var process = TryGetRunningProcess();
            var running = process is not null || IsCollectorLockHeld();
            var success = ReadLastSuccess();
            return (running, process is not null && success is not null &&
                success >= process.StartTime.ToUniversalTime() && DateTimeOffset.UtcNow - success <= CollectionDelayThreshold);
        });
        if (startup is CollectorStartupState.Ready or CollectorStartupState.Pending) return startup;
        throw new InvalidOperationException(DescribeStartupFailure(LogPath, Environment.ProcessPath));
    }

    internal static bool ShouldRestartCollector(DateTimeOffset? lastSuccess, DateTimeOffset startedUtc, DateTimeOffset nowUtc)
    {
        var observed = lastSuccess is not null && lastSuccess >= startedUtc ? lastSuccess.Value : startedUtc;
        return nowUtc - observed > CollectionDelayThreshold;
    }

    public static void EnsureRunning()
    {
        using var control = TryAcquireControlLock();
        if (control is not null && !StopRequested) StartCore(reinstall: false, fromWatchdog: true);
    }

    private static CollectorProcessLock? TryAcquireControlLock() =>
        OperatingSystem.IsWindows()
            ? CollectorProcessLock.TryAcquire(ControlLockName)
            : CollectorProcessLock.TryAcquireFile(ControlLockPath);

    private static CollectorProcessLock? TryAcquireCollectorLock() =>
        OperatingSystem.IsWindows()
            ? CollectorProcessLock.TryAcquire(CollectorLockName)
            : CollectorProcessLock.TryAcquireFile(CollectorLockPath);

    public static void MigratePortableRegistration()
    {
        if (!OperatingSystem.IsWindows() || AppDataPaths.IsPortable ||
            (!File.Exists(LegacyLauncherPath) && !File.Exists(LegacyWatchdogPath))) return;
        var executable = Environment.ProcessPath;
        var localAppData = Path.GetDirectoryName(AppDataPaths.DataDirectory)!;
        var alias = GetWinGetAlias(localAppData);
        if (executable is null || !File.Exists(alias) || !AreSameExecutablePath(alias, executable)) return;

        using var control = AcquireControlLock();
        if (!File.Exists(LegacyLauncherPath) && !File.Exists(LegacyWatchdogPath)) return;
        if (StopRequested) Install(executable);
        else StartCore(reinstall: true, fromWatchdog: false);
    }

    private static CollectorProcessLock AcquireControlLock()
    {
        var timer = Stopwatch.StartNew();
        do
        {
            if (TryAcquireControlLock() is { } control) return control;
            Thread.Sleep(100);
        } while (timer.Elapsed < TimeSpan.FromSeconds(18));
        throw new TimeoutException("Another collector operation is still in progress.");
    }

    public static void Stop()
    {
        using var control = AcquireControlLock();
        StopCore();
    }

    private static void StopCore()
    {
        Directory.CreateDirectory(AppDataPaths.DataDirectory);
        if (!StopRequested) Journal.Record("stop_requested", DateTimeOffset.UtcNow);
        File.WriteAllText(StopPath, DateTimeOffset.UtcNow.ToString("O"));
        if (OperatingSystem.IsLinux() && File.Exists(SystemdUnitPath) && IsSystemdUserAvailable())
            _ = TryRun("systemctl", "--user", "stop", SystemdUnitName);
        using var process = TryGetRunningProcess();
        if (process is null)
        {
            if (IsCollectorLockHeld())
            {
                for (var attempt = 0; attempt < 150 && IsCollectorLockHeld(); attempt++) Thread.Sleep(100);
                if (IsCollectorLockHeld())
                    throw new InvalidOperationException(OperatingSystem.IsWindows()
                        ? "Collector did not stop cleanly and its process identity is unavailable. Sign out or restart Windows before retrying."
                        : "Collector did not stop cleanly and its process identity is unavailable. Check running 'octetledger' processes before retrying.");
            }
            TryDeletePidFile();
            return;
        }
        if (!process.WaitForExit(15000))
        {
            process.Kill(entireProcessTree: true);
            if (!process.WaitForExit(5000)) throw new TimeoutException("Collector did not exit.");
        }
        TryDeletePidFile();
    }

    public static void Uninstall()
    {
        using var control = AcquireControlLock();
        StopCore();
        if (!OperatingSystem.IsWindows())
        {
            UninstallUnix();
            TryDeletePidFile();
            TryDeleteReadyFile();
            return;
        }
        if (TaskExists())
            EnsureSuccess(Run("schtasks.exe", "/Delete", "/TN", WatchdogTaskName, "/F"), "remove collector watchdog");
        RemoveLegacyStartup();
        File.Delete(LauncherPath);
        TryDeletePidFile();
        TryDeleteReadyFile();
    }

    public static bool TryClaimBackgroundProcess()
    {
        collectorLock = TryAcquireCollectorLock();
        if (collectorLock is null) return false;
        try
        {
            Directory.CreateDirectory(AppDataPaths.DataDirectory);
            using var current = Process.GetCurrentProcess();
            var executable = Path.GetFullPath(Environment.ProcessPath ?? current.MainModule?.FileName
                ?? throw new InvalidOperationException("Collector executable path is unavailable."));
            File.WriteAllText(PidPath, string.Join('|',
                Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                current.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture),
                executable));
            Journal.Record("started", DateTimeOffset.UtcNow);
            return true;
        }
        catch
        {
            collectorLock.Dispose();
            collectorLock = null;
            throw;
        }
    }

    public static bool StopRequested => File.Exists(StopPath);

    public static FileSystemWatcher WatchStopRequests(TaskCompletionSource wake)
    {
        var watcher = new FileSystemWatcher(AppDataPaths.DataDirectory, Path.GetFileName(StopPath))
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite
        };
        watcher.Created += (_, _) => wake.TrySetResult();
        watcher.Changed += (_, _) => wake.TrySetResult();
        watcher.Renamed += (_, _) => wake.TrySetResult();
        // Exit cleanly if Windows ceases to deliver notifications. The watchdog will restart us if needed.
        watcher.Error += (_, _) => wake.TrySetResult();
        try
        {
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch
        {
            watcher.Dispose();
            throw;
        }
    }

    public static void MarkBackgroundReady()
    {
        var temporary = $"{ReadyPath}.{Environment.ProcessId}.tmp";
        try
        {
            File.WriteAllText(temporary, DateTimeOffset.UtcNow.ToString("O"));
            File.Move(temporary, ReadyPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        Journal.RecordSuccess(DateTimeOffset.UtcNow);
    }

    public static void RecordBackgroundError(Exception exception) =>
        Journal.RecordError(exception, DateTimeOffset.UtcNow);

    public static void ReleaseBackgroundProcess()
    {
        try
        {
            if (collectorLock is not null) Journal.Record("stopped", DateTimeOffset.UtcNow);
            if (File.Exists(PidPath))
            {
                var text = File.ReadAllText(PidPath).Split('|', 2)[0];
                if (int.TryParse(text, out var pid) && pid == Environment.ProcessId) TryDeletePidFile();
            }
        }
        finally
        {
            collectorLock?.Dispose();
            collectorLock = null;
        }
    }

    private static Process? TryGetRunningProcess()
    {
        if (File.Exists(PidPath))
        {
            try
            {
                var identity = File.ReadAllText(PidPath).Split('|', 3);
                if (int.TryParse(identity[0], out var pid))
                {
                    var process = Process.GetProcessById(pid);
                    if (IsExpectedCollectorProcess(process, identity, Environment.ProcessPath)) return process;
                    process.Dispose();
                }
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        return null;
    }

    internal static bool IsExpectedCollectorProcess(Process process, string[] identity, string? expectedExecutable)
    {
        try
        {
            if (process.HasExited || !string.Equals(process.ProcessName, "octetledger", StringComparison.OrdinalIgnoreCase))
                return false;
            var image = OperatingSystem.IsWindows() ? WindowsProcessImage.ReadPath(process) : process.MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(expectedExecutable) || image is null ||
                !AreSameExecutablePath(image, expectedExecutable))
                return false;

            if (identity.Length == 3)
            {
                return long.TryParse(identity[1], out var startTicks) &&
                       process.StartTime.ToUniversalTime().Ticks == startTicks &&
                       AreSameExecutablePath(identity[2], expectedExecutable);
            }

            var pidWritten = File.GetLastWriteTimeUtc(PidPath);
            return Math.Abs((pidWritten - process.StartTime.ToUniversalTime()).TotalMinutes) <= 1;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (ArgumentException) { return false; }
    }

    private static bool IsCollectorLockHeld()
    {
        if (!OperatingSystem.IsWindows() && !File.Exists(CollectorLockPath))
            return false;
        using var processLock = TryAcquireCollectorLock();
        return processLock is null;
    }

    private static DateTimeOffset? ReadLastSuccess()
    {
        try
        {
            if (!File.Exists(ReadyPath)) return null;
            return DateTimeOffset.TryParse(File.ReadAllText(ReadyPath), out var value) ? value.ToUniversalTime() : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static int ReadConsecutiveErrors() => Journal.ReadConsecutiveErrors();

    internal static CollectorTaskStatus DetermineStatus(
        bool registered,
        bool launcherExists,
        bool running,
        DateTimeOffset? lastSuccess,
        DateTimeOffset nowUtc,
        int consecutiveErrors = 0)
    {
        var installed = registered && launcherExists;
        if (!running)
        {
            var state = installed ? "Installed, stopped" : registered || launcherExists ? "Installation needs repair" : "Not installed";
            return new CollectorTaskStatus(installed, state);
        }

        if (lastSuccess is null)
            return new CollectorTaskStatus(installed, "Starting, first collection pending");

        var age = nowUtc - lastSuccess.Value;
        if (age > CollectionDelayThreshold)
            return new CollectorTaskStatus(installed, "Running, collection delayed",
                $"Last successful collection was {Math.Max(0, Math.Floor(age.TotalMinutes)):0} minutes ago." +
                (consecutiveErrors > 0 ? $" {consecutiveErrors} consecutive collection error(s)." : "") +
                $" See '{LogPath}'.");

        if (consecutiveErrors >= 2)
            return new CollectorTaskStatus(installed, "Running, retrying after errors",
                $"{consecutiveErrors} consecutive collection errors; the latest successful collection is still recent. See '{LogPath}'.");

        return new CollectorTaskStatus(installed, installed ? "Running" : "Running, startup repair needed");
    }

    private static void TryDeletePidFile()
    {
        try { if (File.Exists(PidPath)) File.Delete(PidPath); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryDeleteReadyFile()
    {
        try { if (File.Exists(ReadyPath)) File.Delete(ReadyPath); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }


    internal static CollectorStartupState WaitForStartup(
        Func<(bool Running, bool Ready)> observe,
        Action? wait = null,
        int attempts = 150)
    {
        var observedRunning = false;
        wait ??= () => Thread.Sleep(100);
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            wait();
            var observation = observe();
            observedRunning |= observation.Running;
            if (observation.Running && observation.Ready) return CollectorStartupState.Ready;
        }
        return observedRunning ? CollectorStartupState.Pending : CollectorStartupState.Failed;
    }

    /// <summary>Compares executable paths after resolving file symlinks such as WinGet command aliases.</summary>
    private static bool AreSameExecutablePath(string first, string second)
    {
        if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second)) return false;
        return string.Equals(ResolveFinalPath(first), ResolveFinalPath(second), StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveFinalPath(string path)
    {
        try
        {
            var fullPath = Path.GetFullPath(path);
            var info = new FileInfo(fullPath);
            var resolved = info.LinkTarget is null ? null : info.ResolveLinkTarget(returnFinalTarget: true);
            return resolved?.FullName ?? fullPath;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return path;
        }
    }

    internal static string DescribeStartupFailure(string logPath, string? executablePath)
    {
        var message = $"Collector could not be launched. See '{logPath}' if it was created.";
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(executablePath)) return message;

        var target = ResolveFinalPath(executablePath);
        try
        {
            using var zoneMark = File.OpenRead($"{target}:Zone.Identifier");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return message;
        }

        return $"{message} '{target}' has a Windows download zone mark. " +
               "If Windows blocked the launch, verify the package source and SHA-256 before reviewing the file in Windows. " +
               "If your organization blocks the executable, contact your administrator.";
    }

    private static string GetWinGetAlias(string localAppData) =>
        Path.Combine(localAppData, "Microsoft", "WinGet", "Links", "octetledger.exe");

    internal static string PreferWinGetAlias(string executable, string localAppData)
    {
        var alias = GetWinGetAlias(localAppData);
        return File.Exists(alias) && AreSameExecutablePath(alias, executable) ? alias : executable;
    }

    internal static string BuildWatchdogTaskXml(string launcher, string executable, string localAppData, DateTime start)
    {
        var user = System.Security.SecurityElement.Escape($"{Environment.UserDomainName}\\{Environment.UserName}");
        var command = System.Security.SecurityElement.Escape(launcher);
        var arguments = System.Security.SecurityElement.Escape($"\"{executable}\" \"{Path.TrimEndingDirectorySeparator(localAppData)}\"");
        return $"""
            <?xml version="1.0" encoding="utf-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Triggers>
                <CalendarTrigger>
                  <Repetition><Interval>PT1M</Interval><Duration>P1D</Duration><StopAtDurationEnd>false</StopAtDurationEnd></Repetition>
                  <StartBoundary>{start.ToString("yyyy-MM-ddTHH:mm:ssK", System.Globalization.CultureInfo.InvariantCulture)}</StartBoundary>
                  <Enabled>true</Enabled><ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay>
                </CalendarTrigger>
                <LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId></LogonTrigger>
              </Triggers>
              <Principals><Principal id="User"><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <StartWhenAvailable>true</StartWhenAvailable><RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <Enabled>true</Enabled><Hidden>true</Hidden><ExecutionTimeLimit>PT2M</ExecutionTimeLimit>
              </Settings>
              <Actions Context="User"><Exec><Command>{command}</Command><Arguments>{arguments}</Arguments></Exec></Actions>
            </Task>
            """;
    }

    private static (int ExitCode, string Output) Run(string fileName, params string[] arguments)
    {
        using var process = new Process { StartInfo = new ProcessStartInfo(fileName) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true } };
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        process.Start();
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromSeconds(OctetLedgerDefaults.ExternalProcessTimeoutSeconds)))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{fileName} did not exit within {OctetLedgerDefaults.ExternalProcessTimeoutSeconds} seconds.");
        }
        Task.WaitAll(outputTask, errorTask);
        return (process.ExitCode, outputTask.Result + errorTask.Result);
    }

    private static (int ExitCode, string Output)? TryRun(string fileName, params string[] arguments)
    {
        try { return Run(fileName, arguments); }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or TimeoutException)
        {
            return null;
        }
    }

    private static void EnsureSuccess((int ExitCode, string Output) result, string action)
    {
        if (result.ExitCode != 0) throw new InvalidOperationException($"Unable to {action}: {result.Output.Trim()}");
    }
}
