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
        try
        {
            return new CollectorProcessLock(new FileStream(path, FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose));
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

public static class CollectorTaskManager
{
    private static string InstallationId => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(Path.GetFullPath(AppDataPaths.DataDirectory).ToUpperInvariant())))[..16];
    private static string CollectorLockName => $@"Local\OctetLedgerCollector.{InstallationId}";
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

    public static CollectorTaskStatus GetStatus()
    {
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

    private static CollectorStartupState StartCore(bool reinstall, bool fromWatchdog)
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
            throw new InvalidOperationException("Collector executable could not be located.");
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
        using var control = CollectorProcessLock.TryAcquire($"OctetLedgerControl.{InstallationId}");
        if (control is not null && !StopRequested) StartCore(reinstall: false, fromWatchdog: true);
    }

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
        var name = $"OctetLedgerControl.{InstallationId}";
        var timer = Stopwatch.StartNew();
        do
        {
            if (CollectorProcessLock.TryAcquire(name) is { } control) return control;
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
        using var process = TryGetRunningProcess();
        if (process is null)
        {
            if (IsCollectorLockHeld())
            {
                for (var attempt = 0; attempt < 150 && IsCollectorLockHeld(); attempt++) Thread.Sleep(100);
                if (IsCollectorLockHeld())
                    throw new InvalidOperationException("Collector did not stop cleanly and its process identity is unavailable. Sign out or restart Windows before retrying.");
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
        if (TaskExists())
            EnsureSuccess(Run("schtasks.exe", "/Delete", "/TN", WatchdogTaskName, "/F"), "remove collector watchdog");
        RemoveLegacyStartup();
        File.Delete(LauncherPath);
        TryDeletePidFile();
        TryDeleteReadyFile();
    }

    public static bool TryClaimBackgroundProcess()
    {
        collectorLock = CollectorProcessLock.TryAcquire(CollectorLockName);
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
            if (string.IsNullOrWhiteSpace(expectedExecutable) ||
                !AreSameExecutablePath(process.MainModule?.FileName ?? "", expectedExecutable))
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
        using var processLock = CollectorProcessLock.TryAcquire(CollectorLockName);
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

    private static void EnsureSuccess((int ExitCode, string Output) result, string action)
    {
        if (result.ExitCode != 0) throw new InvalidOperationException($"Unable to {action}: {result.Output.Trim()}");
    }
}
