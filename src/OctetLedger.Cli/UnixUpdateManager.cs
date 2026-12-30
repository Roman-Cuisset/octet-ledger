using System.Buffers.Binary;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OctetLedger.Core;

namespace OctetLedger.Cli;

internal sealed record ManagedInstallInfo(
    bool IsManaged,
    string? ManagerHint,
    bool IsWritable,
    string ResolvedExecutablePath);

internal sealed record UpdateTransactionState(
    string TransactionId,
    string Phase,
    string TargetVersion,
    string TargetExecutable,
    string StagedPath,
    string BackupPath,
    string? TempDirectory,
    bool CollectorWasInstalled,
    bool CollectorWasRunning,
    DateTimeOffset StartedUtc);

internal sealed record TransactionRecoveryResult(
    bool HadPendingTransaction,
    bool Recovered,
    string Message);

internal sealed class UnixUpdateHooks
{
    public Func<Uri, string, CancellationToken, Task>? DownloadAsync { get; init; }
    public Func<string, Version, CancellationToken, Task>? VerifyVersionAsync { get; init; }
    public Func<string, CancellationToken, Task<Version?>>? ReadVersionAsync { get; init; }
    public Func<string, string, CancellationToken, Task<bool>>? CheckDatabaseCompatibilityAsync { get; init; }
    public Func<string, long>? GetFreeDiskBytes { get; init; }
    public Func<(bool Installed, bool Running)>? GetCollectorState { get; init; }
    public Action? StopCollector { get; init; }
    public Action<string, bool>? RestoreCollector { get; init; }
    public Func<string, string?>? ResolveFinalPath { get; init; }
    public Func<string, bool>? IsDirectoryWritable { get; init; }
    public Action<string, string>? FailAfterReplaceForTest { get; init; }
    public Action<string>? SetExecutableMode { get; init; }
    public string? RuntimeIdentifierOverride { get; init; }
}

internal static class UnixUpdateManager
{
    internal const long DefaultMaximumExtractedBytes = 256L * 1024 * 1024;
    internal const int DefaultMaximumArchiveEntries = 100;
    internal const long DiskHeadroomBytes = 16L * 1024 * 1024;
    internal const string RollbackFileName = "octetledger.rollback";
    internal const string TransactionFileName = ".octetledger-update-state.json";
    internal const string LockFileName = ".octetledger-update.lock";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static readonly (string Prefix, string Manager)[] ManagedPrefixes =
    [
        ("/opt/homebrew/", "Homebrew"),
        ("/usr/local/Cellar/", "Homebrew"),
        ("/usr/local/Caskroom/", "Homebrew"),
        ("/home/linuxbrew/.linuxbrew/", "Linuxbrew"),
        ("/opt/linuxbrew/", "Linuxbrew"),
        ("/snap/", "Snap"),
        ("/var/lib/flatpak/", "Flatpak"),
        ("/nix/store/", "Nix"),
        ("/usr/bin/", "system package manager"),
        ("/usr/sbin/", "system package manager"),
        ("/usr/lib/", "system package manager"),
        ("/usr/libexec/", "system package manager"),
        ("/bin/", "system package manager"),
        ("/sbin/", "system package manager"),
        ("/lib/", "system package manager")
    ];

    internal static ManagedInstallInfo DetectManagedInstallation(
        string executablePath,
        Func<string, string?>? resolveFinalPath = null,
        Func<string, bool>? isDirectoryWritable = null)
    {
        var full = Path.GetFullPath(executablePath);
        var resolved = (resolveFinalPath ?? ResolveFinalPath)(full) ?? full;
        var directory = Path.GetDirectoryName(resolved) ?? "/";
        var normalized = resolved.Replace('\\', '/');

        foreach (var (prefix, manager) in ManagedPrefixes)
        {
            if (normalized.StartsWith(prefix, StringComparison.Ordinal))
                return new ManagedInstallInfo(true, manager, false, resolved);
        }

        // Also catch Homebrew/system symlinks even when the link itself lives in /usr/local/bin.
        var fullNormalized = full.Replace('\\', '/');
        foreach (var (prefix, manager) in ManagedPrefixes)
        {
            if (fullNormalized.StartsWith(prefix, StringComparison.Ordinal))
                return new ManagedInstallInfo(true, manager, false, resolved);
        }

        var writable = (isDirectoryWritable ?? CheckDirectoryWritable)(directory);
        if (!writable && (normalized.StartsWith("/usr/local/", StringComparison.Ordinal) ||
                          normalized.StartsWith("/opt/", StringComparison.Ordinal)))
        {
            return new ManagedInstallInfo(true, "system/root-owned installation", false, resolved);
        }

        return new ManagedInstallInfo(false, null, writable, resolved);
    }

    internal static async Task<string> InstallAsync(
        UpdateRelease release,
        HttpClient httpClient,
        string? executablePath = null,
        string? databasePath = null,
        UnixUpdateHooks? hooks = null,
        CancellationToken cancellationToken = default)
    {
        hooks ??= new UnixUpdateHooks();
        var targetExecutable = executablePath ?? Environment.ProcessPath
            ?? throw new InvalidOperationException("The current executable path is unavailable.");
        var installInfo = DetectManagedInstallation(targetExecutable, hooks.ResolveFinalPath, hooks.IsDirectoryWritable);
        if (installInfo.IsManaged)
        {
            throw new InvalidOperationException(
                $"This installation ({installInfo.ResolvedExecutablePath}) is managed by {installInfo.ManagerHint}. " +
                "Update it using that package manager instead of OctetLedger's self-updater.");
        }
        if (!installInfo.IsWritable)
        {
            throw new UnauthorizedAccessException(
                $"Install directory '{Path.GetDirectoryName(installInfo.ResolvedExecutablePath)}' is not writable by the current user. " +
                "No elevated privileges are requested automatically.");
        }

        var resolvedTarget = installInfo.ResolvedExecutablePath;
        var installDirectory = Path.GetDirectoryName(resolvedTarget)
            ?? throw new InvalidOperationException("Unable to determine install directory.");
        var rollbackPath = Path.Combine(installDirectory, RollbackFileName);
        var txPath = Path.Combine(installDirectory, TransactionFileName);
        var lockPath = Path.Combine(installDirectory, LockFileName);
        var runtime = hooks.RuntimeIdentifierOverride ?? UpdateChecker.ResolveRuntimeIdentifier()
            ?? throw new PlatformNotSupportedException("Self-update is not supported on this platform and architecture.");

        using var updateLock = TryAcquireLock(lockPath)
            ?? throw new TimeoutException("Another OctetLedger update or rollback is already in progress.");

        // Attempt to reconcile any prior interrupted transaction before starting a new one.
        if (File.Exists(txPath))
        {
            var recovery = await RecoverPendingTransactionCoreAsync(installDirectory, resolvedTarget, databasePath ?? AppDataPaths.DatabasePath, hooks, cancellationToken);
            if (!recovery.Recovered)
                throw new InvalidOperationException($"A previous interrupted update requires manual attention: {recovery.Message}");
        }

        var txId = Guid.NewGuid().ToString("N");
        var tempRoot = Path.Combine(Path.GetTempPath(), $"octetledger-update-{txId}");
        var stagedSibling = Path.Combine(installDirectory, $".octetledger.new.{txId}");
        var backupSibling = Path.Combine(installDirectory, $".octetledger.backup.{txId}");
        var collectorStopped = false;
        var replaced = false;
        var collectorState = (Installed: false, Running: false);

        CreatePrivateDirectory(tempRoot);
        try
        {
            var downloader = hooks.DownloadAsync ?? new UpdateInstaller(httpClient).DownloadAsync;
            var archivePath = Path.Combine(tempRoot, release.PackageName);
            var checksumPath = $"{archivePath}.sha256";
            await downloader(release.PackageUri, archivePath, cancellationToken);
            await downloader(release.ChecksumUri, checksumPath, cancellationToken);
            UpdateInstaller.VerifyChecksum(archivePath, await File.ReadAllTextAsync(checksumPath, cancellationToken));

            var extractRoot = Path.Combine(tempRoot, "package");
            ExtractTarGzSafely(archivePath, extractRoot, DefaultMaximumExtractedBytes, DefaultMaximumArchiveEntries);
            var extractedBinary = RequireSingleBinary(extractRoot, "octetledger");

            ValidateExecutableHeader(extractedBinary, runtime);

            var binarySize = new FileInfo(extractedBinary).Length;
            var requiredBytes = checked(binarySize * 2 + DiskHeadroomBytes);
            EnsureSufficientDiskSpace(installDirectory, requiredBytes, hooks.GetFreeDiskBytes);

            // Stage on the same filesystem so final replacement is an atomic POSIX rename.
            CopyFileExact(extractedBinary, stagedSibling);
            ApplyExecutablePermissions(stagedSibling, hooks.SetExecutableMode);

            var versionVerifier = hooks.VerifyVersionAsync ?? VerifyExecutableVersionAsync;
            await versionVerifier(stagedSibling, release.Version, cancellationToken);

            collectorState = (hooks.GetCollectorState ?? GetCurrentCollectorState)();
            var tx = new UpdateTransactionState(
                txId,
                "prepared",
                release.Version.ToString(),
                resolvedTarget,
                stagedSibling,
                backupSibling,
                tempRoot,
                collectorState.Installed,
                collectorState.Running,
                DateTimeOffset.UtcNow);
            WriteTransactionState(txPath, tx);

            if (collectorState.Running)
            {
                (hooks.StopCollector ?? CollectorTaskManager.Stop)();
                collectorStopped = true;
                tx = tx with { Phase = "collector_stopped" };
                WriteTransactionState(txPath, tx);
            }

            if (File.Exists(resolvedTarget))
            {
                CopyFileExact(resolvedTarget, backupSibling);
                ApplyExecutablePermissions(backupSibling, hooks.SetExecutableMode);
            }

            File.Move(stagedSibling, resolvedTarget, overwrite: true);
            ApplyExecutablePermissions(resolvedTarget, hooks.SetExecutableMode);
            TryFsyncDirectory(installDirectory);
            replaced = true;
            tx = tx with { Phase = "replaced" };
            WriteTransactionState(txPath, tx);

            hooks.FailAfterReplaceForTest?.Invoke(resolvedTarget, backupSibling);

            await versionVerifier(resolvedTarget, release.Version, cancellationToken);
            tx = tx with { Phase = "verified" };
            WriteTransactionState(txPath, tx);

            if (collectorState.Installed)
                (hooks.RestoreCollector ?? RestoreCollectorDefault)(resolvedTarget, collectorState.Running);

            if (File.Exists(backupSibling))
            {
                File.Move(backupSibling, rollbackPath, overwrite: true);
                ApplyExecutablePermissions(rollbackPath, hooks.SetExecutableMode);
            }

            TryDeleteFile(txPath);
            TryFsyncDirectory(installDirectory);
            TryDeleteDirectory(tempRoot);
            return resolvedTarget;
        }
        catch (Exception failure)
        {
            if (replaced)
            {
                try
                {
                    if (File.Exists(backupSibling))
                    {
                        File.Move(backupSibling, resolvedTarget, overwrite: true);
                        ApplyExecutablePermissions(resolvedTarget, hooks.SetExecutableMode);
                        TryFsyncDirectory(installDirectory);
                    }
                    if (collectorState.Installed)
                        (hooks.RestoreCollector ?? RestoreCollectorDefault)(resolvedTarget, collectorState.Running);
                    TryDeleteFile(txPath);
                }
                catch (Exception rollbackFailure)
                {
                    throw new InvalidOperationException(
                        $"Update failed ({failure.Message}) and automatic rollback encountered an error ({rollbackFailure.Message}). " +
                        $"Previous binary backup preserved at '{backupSibling}'.",
                        rollbackFailure);
                }
            }
            else
            {
                if (collectorStopped && collectorState.Installed)
                {
                    try { (hooks.RestoreCollector ?? RestoreCollectorDefault)(resolvedTarget, collectorState.Running); }
                    catch { /* Best effort restart of untouched binary */ }
                }
                TryDeleteFile(backupSibling);
                TryDeleteFile(txPath);
            }

            TryDeleteFile(stagedSibling);
            TryDeleteDirectory(tempRoot);
            throw;
        }
    }

    internal static async Task<Version?> RollbackAsync(
        string? executablePath = null,
        string? databasePath = null,
        UnixUpdateHooks? hooks = null,
        CancellationToken cancellationToken = default)
    {
        hooks ??= new UnixUpdateHooks();
        var targetExecutable = executablePath ?? Environment.ProcessPath
            ?? throw new InvalidOperationException("The current executable path is unavailable.");
        var installInfo = DetectManagedInstallation(targetExecutable, hooks.ResolveFinalPath, hooks.IsDirectoryWritable);
        if (installInfo.IsManaged)
        {
            throw new InvalidOperationException(
                $"This installation ({installInfo.ResolvedExecutablePath}) is managed by {installInfo.ManagerHint}. " +
                "Manage downgrades using that package manager.");
        }
        if (!installInfo.IsWritable)
        {
            throw new UnauthorizedAccessException(
                $"Install directory '{Path.GetDirectoryName(installInfo.ResolvedExecutablePath)}' is not writable by the current user.");
        }

        var resolvedTarget = installInfo.ResolvedExecutablePath;
        var installDirectory = Path.GetDirectoryName(resolvedTarget)
            ?? throw new InvalidOperationException("Unable to determine install directory.");
        var rollbackPath = Path.Combine(installDirectory, RollbackFileName);
        var lockPath = Path.Combine(installDirectory, LockFileName);
        var runtime = hooks.RuntimeIdentifierOverride ?? UpdateChecker.ResolveRuntimeIdentifier()
            ?? throw new PlatformNotSupportedException("Rollback is not supported on this platform and architecture.");

        if (!File.Exists(rollbackPath))
            throw new InvalidOperationException("No previous OctetLedger version is available for rollback.");

        using var updateLock = TryAcquireLock(lockPath)
            ?? throw new TimeoutException("Another OctetLedger update or rollback is already in progress.");

        ValidateExecutableHeader(rollbackPath, runtime);
        var versionReader = hooks.ReadVersionAsync ?? ReadExecutableVersionAsync;
        var previousVersion = await versionReader(rollbackPath, cancellationToken);

        var effectiveDb = databasePath ?? AppDataPaths.DatabasePath;
        if (File.Exists(effectiveDb))
        {
            var checker = hooks.CheckDatabaseCompatibilityAsync ?? CheckDatabaseCompatibilityAsync;
            var compatible = await checker(rollbackPath, effectiveDb, cancellationToken);
            if (!compatible)
            {
                throw new InvalidOperationException(
                    "The previous OctetLedger executable cannot read the current SQLite database schema. " +
                    "The current installation and database were left untouched. " +
                    "Restore a matching pre-migration backup explicitly before downgrading.");
            }
        }

        var txId = Guid.NewGuid().ToString("N");
        var stagedRollback = Path.Combine(installDirectory, $".octetledger.rb.{txId}");
        var failedBackup = Path.Combine(installDirectory, $".octetledger.failed.{txId}");
        var collectorState = (hooks.GetCollectorState ?? GetCurrentCollectorState)();
        var replaced = false;

        try
        {
            CopyFileExact(rollbackPath, stagedRollback);
            ApplyExecutablePermissions(stagedRollback, hooks.SetExecutableMode);

            if (collectorState.Running)
                (hooks.StopCollector ?? CollectorTaskManager.Stop)();

            if (File.Exists(resolvedTarget))
            {
                CopyFileExact(resolvedTarget, failedBackup);
                ApplyExecutablePermissions(failedBackup, hooks.SetExecutableMode);
            }

            File.Move(stagedRollback, resolvedTarget, overwrite: true);
            ApplyExecutablePermissions(resolvedTarget, hooks.SetExecutableMode);
            TryFsyncDirectory(installDirectory);
            replaced = true;

            if (hooks.VerifyVersionAsync is not null && previousVersion is not null)
                await hooks.VerifyVersionAsync(resolvedTarget, previousVersion, cancellationToken);
            else if (previousVersion is not null)
                await VerifyExecutableVersionAsync(resolvedTarget, previousVersion, cancellationToken);

            if (collectorState.Installed)
                (hooks.RestoreCollector ?? RestoreCollectorDefault)(resolvedTarget, collectorState.Running);

            TryDeleteFile(failedBackup);
            return previousVersion;
        }
        catch (Exception failure)
        {
            if (replaced && File.Exists(failedBackup))
            {
                try
                {
                    File.Move(failedBackup, resolvedTarget, overwrite: true);
                    ApplyExecutablePermissions(resolvedTarget, hooks.SetExecutableMode);
                    if (collectorState.Installed)
                        (hooks.RestoreCollector ?? RestoreCollectorDefault)(resolvedTarget, collectorState.Running);
                }
                catch (Exception restoreError)
                {
                    throw new InvalidOperationException(
                        $"Rollback failed ({failure.Message}) and restoring the previous binary also failed ({restoreError.Message}). " +
                        $"Current executable backup preserved at '{failedBackup}'.",
                        restoreError);
                }
            }
            TryDeleteFile(stagedRollback);
            throw;
        }
    }

    internal static bool HasTransactionFile(string executablePath)
    {
        try
        {
            var resolved = ResolveFinalPath(Path.GetFullPath(executablePath)) ?? Path.GetFullPath(executablePath);
            var directory = Path.GetDirectoryName(resolved);
            return !string.IsNullOrEmpty(directory) && File.Exists(Path.Combine(directory, TransactionFileName));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    internal static UpdateTransactionState? ReadPendingTransaction(string executablePath)
    {
        try
        {
            var resolved = ResolveFinalPath(Path.GetFullPath(executablePath)) ?? Path.GetFullPath(executablePath);
            var directory = Path.GetDirectoryName(resolved);
            if (string.IsNullOrEmpty(directory)) return null;
            var txPath = Path.Combine(directory, TransactionFileName);
            if (!File.Exists(txPath)) return null;
            return JsonSerializer.Deserialize<UpdateTransactionState>(File.ReadAllText(txPath), JsonOptions);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (JsonException) { return null; }
    }

    internal static async Task<TransactionRecoveryResult> RecoverPendingTransactionAsync(
        string executablePath,
        string? databasePath = null,
        UnixUpdateHooks? hooks = null,
        CancellationToken cancellationToken = default)
    {
        hooks ??= new UnixUpdateHooks();
        var resolved = (hooks.ResolveFinalPath ?? ResolveFinalPath)(Path.GetFullPath(executablePath)) ?? Path.GetFullPath(executablePath);
        var directory = Path.GetDirectoryName(resolved)
            ?? throw new InvalidOperationException("Unable to determine install directory.");
        var txPath = Path.Combine(directory, TransactionFileName);
        if (!File.Exists(txPath))
            return new TransactionRecoveryResult(false, true, "No pending update transaction.");

        using var updateLock = TryAcquireLock(Path.Combine(directory, LockFileName));
        if (updateLock is null)
            return new TransactionRecoveryResult(true, false, "Another update or recovery process holds the lock.");

        return await RecoverPendingTransactionCoreAsync(directory, resolved, databasePath ?? AppDataPaths.DatabasePath, hooks, cancellationToken);
    }

    private static async Task<TransactionRecoveryResult> RecoverPendingTransactionCoreAsync(
        string installDirectory,
        string resolvedTarget,
        string databasePath,
        UnixUpdateHooks hooks,
        CancellationToken cancellationToken)
    {
        var txPath = Path.Combine(installDirectory, TransactionFileName);
        UpdateTransactionState? tx;
        try
        {
            tx = JsonSerializer.Deserialize<UpdateTransactionState>(File.ReadAllText(txPath), JsonOptions);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return new TransactionRecoveryResult(true, false, $"Unable to read transaction file '{txPath}': {exception.Message}");
        }
        if (tx is null)
        {
            TryDeleteFile(txPath);
            return new TransactionRecoveryResult(true, true, "Removed empty update transaction file.");
        }

        // First, check if the target binary itself is healthy and passes its version probe.
        var targetValid = false;
        if (File.Exists(resolvedTarget))
        {
            try
            {
                if (hooks.VerifyVersionAsync is not null && Version.TryParse(tx.TargetVersion, out var targetVer))
                {
                    await hooks.VerifyVersionAsync(resolvedTarget, targetVer, cancellationToken);
                    targetValid = true;
                }
                else
                {
                    var versionReader = hooks.ReadVersionAsync ?? ReadExecutableVersionAsync;
                    var probed = await versionReader(resolvedTarget, cancellationToken);
                    targetValid = probed is not null;
                }
            }
            catch
            {
                targetValid = false;
            }
        }

        if (targetValid)
        {
            if (tx.CollectorWasInstalled && tx.CollectorWasRunning)
            {
                try { (hooks.RestoreCollector ?? RestoreCollectorDefault)(resolvedTarget, true); }
                catch { /* Report warning, do not discard valid installed binary */ }
            }
            TryDeleteFile(tx.StagedPath);
            var rollbackPath = Path.Combine(installDirectory, RollbackFileName);
            if (!string.IsNullOrEmpty(tx.BackupPath) &&
                !string.Equals(Path.GetFullPath(tx.BackupPath), Path.GetFullPath(rollbackPath), StringComparison.Ordinal))
            {
                TryDeleteFile(tx.BackupPath);
            }
            if (!string.IsNullOrEmpty(tx.TempDirectory)) TryDeleteDirectory(tx.TempDirectory);
            TryDeleteFile(txPath);
            TryFsyncDirectory(installDirectory);
            return new TransactionRecoveryResult(true, true, "Recovered interrupted update: installed executable is healthy; temporary files cleaned up.");
        }

        // Target is missing or corrupt. Only restore backup if it is compatible with the current database.
        if (File.Exists(tx.BackupPath))
        {
            if (File.Exists(databasePath))
            {
                var checker = hooks.CheckDatabaseCompatibilityAsync ?? CheckDatabaseCompatibilityAsync;
                var compatible = await checker(tx.BackupPath, databasePath, cancellationToken);
                if (!compatible)
                {
                    return new TransactionRecoveryResult(
                        true,
                        false,
                        $"Target executable is unavailable, and backup '{tx.BackupPath}' cannot read the current SQLite database '{databasePath}'. " +
                        "The database was preserved untouched; reinstall the latest version manually.");
                }
            }

            File.Move(tx.BackupPath, resolvedTarget, overwrite: true);
            ApplyExecutablePermissions(resolvedTarget, hooks.SetExecutableMode);
            if (tx.CollectorWasInstalled && tx.CollectorWasRunning)
            {
                try { (hooks.RestoreCollector ?? RestoreCollectorDefault)(resolvedTarget, true); }
                catch { /* Best effort */ }
            }
            TryDeleteFile(tx.StagedPath);
            if (!string.IsNullOrEmpty(tx.TempDirectory)) TryDeleteDirectory(tx.TempDirectory);
            TryDeleteFile(txPath);
            return new TransactionRecoveryResult(true, true, "Recovered interrupted update by restoring the verified previous executable. Data was preserved.");
        }

        return new TransactionRecoveryResult(true, false,
            $"Interrupted update transaction '{tx.TransactionId}' (phase '{tx.Phase}') has no valid target or backup executable. Reinstall OctetLedger manually; stored data was not modified.");
    }

    internal static void ExtractTarGzSafely(
        string archivePath,
        string destinationPath,
        long maxExtractedBytes = DefaultMaximumExtractedBytes,
        int maxEntries = DefaultMaximumArchiveEntries)
    {
        Directory.CreateDirectory(destinationPath);
        var destinationRoot = Path.GetFullPath(destinationPath);
        if (!destinationRoot.EndsWith(Path.DirectorySeparatorChar))
            destinationRoot += Path.DirectorySeparatorChar;

        using var fileStream = File.OpenRead(archivePath);
        using var gzip = new GZipStream(fileStream, CompressionMode.Decompress);
        using var reader = new TarReader(gzip, leaveOpen: false);

        var entryCount = 0;
        long totalBytes = 0;

        while (reader.GetNextEntry(copyData: false) is { } entry)
        {
            entryCount++;
            if (entryCount > maxEntries)
                throw new InvalidDataException($"Update archive contains more than {maxEntries} entries.");

            var name = entry.Name;
            if (string.IsNullOrWhiteSpace(name))
                continue;

            ValidateTarEntryName(name);

            // Explicitly reject symlinks, hardlinks, FIFOs, devices, and any non-regular/non-directory entries.
            if (entry.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink or
                TarEntryType.Fifo or TarEntryType.BlockDevice or TarEntryType.CharacterDevice)
            {
                throw new InvalidDataException($"Update archive entry '{name}' uses disallowed type '{entry.EntryType}'.");
            }

            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.Directory))
                throw new InvalidDataException($"Update archive entry '{name}' uses unsupported type '{entry.EntryType}'.");

            var normalizedRelative = name.Replace('/', Path.DirectorySeparatorChar);
            var targetPath = Path.GetFullPath(Path.Combine(destinationPath, normalizedRelative));
            if (!targetPath.StartsWith(destinationRoot, StringComparison.Ordinal))
            {
                // Allow the root directory itself only when normalized name is ".".
                if (entry.EntryType != TarEntryType.Directory || !string.Equals(targetPath + Path.DirectorySeparatorChar, destinationRoot, StringComparison.Ordinal))
                    throw new InvalidDataException($"Update archive entry '{name}' escapes the extraction directory.");
            }

            if (entry.EntryType == TarEntryType.Directory)
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            if (entry.Length < 0)
                throw new InvalidDataException($"Update archive entry '{name}' has a negative size.");
            if (totalBytes + entry.Length > maxExtractedBytes)
                throw new InvalidDataException($"Update archive exceeds the {maxExtractedBytes} byte extracted size limit.");

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            using var output = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920);
            if (entry.DataStream is not null)
            {
                var buffer = new byte[81920];
                long entryBytes = 0;
                int read;
                while ((read = entry.DataStream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    entryBytes += read;
                    totalBytes += read;
                    if (totalBytes > maxExtractedBytes)
                        throw new InvalidDataException($"Update archive exceeds the {maxExtractedBytes} byte extracted size limit.");
                    output.Write(buffer, 0, read);
                }
            }
        }
    }

    internal static void ValidateTarEntryName(string name)
    {
        if (name.Contains('\0'))
            throw new InvalidDataException("Update archive entry contains a NUL byte.");
        if (name.Contains('\\'))
            throw new InvalidDataException($"Update archive entry '{name}' contains a disallowed backslash.");
        if (name.StartsWith('/'))
            throw new InvalidDataException($"Update archive entry '{name}' uses an absolute path.");
        if (name.Length >= 2 && char.IsLetter(name[0]) && name[1] == ':')
            throw new InvalidDataException($"Update archive entry '{name}' uses a drive-qualified path.");

        foreach (var segment in name.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == "..")
                throw new InvalidDataException($"Update archive entry '{name}' attempts path traversal.");
        }
    }

    internal static void ValidateExecutableHeader(string filePath, string expectedRuntime)
    {
        Span<byte> header = stackalloc byte[20];
        using var stream = File.OpenRead(filePath);
        var bytesRead = stream.Read(header);
        if (bytesRead < 20)
            throw new InvalidDataException($"Downloaded executable '{Path.GetFileName(filePath)}' is truncated or invalid.");

        if (expectedRuntime.StartsWith("linux-", StringComparison.OrdinalIgnoreCase))
        {
            // ELF magic: 0x7F 'E' 'L' 'F', class 2 = 64-bit, e_machine at offset 18.
            if (header[0] != 0x7F || header[1] != (byte)'E' || header[2] != (byte)'L' || header[3] != (byte)'F')
                throw new InvalidDataException("Downloaded Linux update is not a valid ELF executable.");
            var isBigEndian = header[5] == 2;
            var machine = isBigEndian
                ? BinaryPrimitives.ReadUInt16BigEndian(header.Slice(18, 2))
                : BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(18, 2));
            var expectedMachine = expectedRuntime.EndsWith("-arm64", StringComparison.OrdinalIgnoreCase) ? (ushort)183 : (ushort)62;
            if (machine != expectedMachine)
                throw new InvalidDataException($"Downloaded ELF architecture (e_machine={machine}) does not match expected runtime '{expectedRuntime}'.");
            return;
        }

        if (expectedRuntime.StartsWith("osx-", StringComparison.OrdinalIgnoreCase))
        {
            // Mach-O 64-bit little-endian magic: 0xFEEDFACF, cputype at offset 4.
            var magic = BinaryPrimitives.ReadUInt32LittleEndian(header[..4]);
            if (magic != 0xFEEDFACFu)
                throw new InvalidDataException("Downloaded macOS update is not a valid 64-bit Mach-O executable.");
            var cpuType = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(4, 4));
            var expectedCpu = expectedRuntime.EndsWith("-arm64", StringComparison.OrdinalIgnoreCase) ? 0x0100000Cu : 0x01000007u;
            if (cpuType != expectedCpu)
                throw new InvalidDataException($"Downloaded Mach-O architecture (cputype=0x{cpuType:X8}) does not match expected runtime '{expectedRuntime}'.");
            return;
        }

        throw new PlatformNotSupportedException($"Executable header validation is not defined for '{expectedRuntime}'.");
    }

    internal static void EnsureSufficientDiskSpace(
        string directory,
        long requiredBytes,
        Func<string, long>? getFreeDiskBytes = null)
    {
        var freeBytes = (getFreeDiskBytes ?? GetAvailableDiskBytes)(directory);
        if (freeBytes < requiredBytes)
            throw new IOException($"Insufficient disk space in '{directory}': {requiredBytes} bytes required, {freeBytes} bytes available.");
    }

    private static long GetAvailableDiskBytes(string directory)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(directory)) ?? directory;
        return new DriveInfo(root).AvailableFreeSpace;
    }

    private static string RequireSingleBinary(string root, string fileName)
    {
        var matches = Directory.GetFiles(root, fileName, SearchOption.AllDirectories);
        return matches.Length == 1
            ? matches[0]
            : throw new InvalidDataException($"The update package must contain exactly one '{fileName}' executable.");
    }

    private static void CopyFileExact(string source, string destination)
    {
        long sourceLength;
        using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920))
        using (var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 81920))
        {
            sourceLength = input.Length;
            input.CopyTo(output, 81920);
            output.Flush(flushToDisk: true);
        }
        var destinationLength = new FileInfo(destination).Length;
        if (sourceLength != destinationLength)
            throw new IOException($"Staged file size mismatch for '{destination}'.");
    }

    private static void ApplyExecutablePermissions(string path, Action<string>? customSetter)
    {
        if (customSetter is not null)
        {
            customSetter(path);
            return;
        }
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }

    private static void CreatePrivateDirectory(string path)
    {
        if (!OperatingSystem.IsWindows())
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        else
            Directory.CreateDirectory(path);
    }

    private static void WriteTransactionState(string txPath, UpdateTransactionState state)
    {
        var temp = $"{txPath}.{Environment.ProcessId}.tmp";
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(state, JsonOptions));
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temp, txPath, overwrite: true);
        var directory = Path.GetDirectoryName(txPath);
        if (!string.IsNullOrEmpty(directory))
            TryFsyncDirectory(directory);
    }

    private static void TryFsyncDirectory(string directory)
    {
        if (OperatingSystem.IsWindows() || !Directory.Exists(directory)) return;
        const int openReadOnly = 0; // O_RDONLY is 0 across Linux (x64/arm64) and macOS (x64/arm64); avoids arch-specific O_DIRECTORY values.
        var fd = -1;
        try
        {
            var utf8Path = new byte[Encoding.UTF8.GetByteCount(directory) + 1];
            Encoding.UTF8.GetBytes(directory, utf8Path);
            fd = PosixOpen(utf8Path, openReadOnly);
            if (fd >= 0) _ = PosixFsync(fd);
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        finally
        {
            if (fd >= 0) _ = PosixClose(fd);
        }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int PosixOpen(byte[] path, int oflag);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int PosixFsync(int fd);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int PosixClose(int fd);

    private static FileStream? TryAcquireLock(string lockPath)
    {
        try
        {
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static (bool Installed, bool Running) GetCurrentCollectorState()
    {
        var status = CollectorTaskManager.GetStatus();
        var running = status.Installed && (status.State.StartsWith("Running", StringComparison.Ordinal) ||
            status.State == "Starting, first collection pending");
        return (status.Installed, running);
    }

    private static void RestoreCollectorDefault(string installedExecutable, bool shouldRun)
    {
        var startInfo = new ProcessStartInfo(installedExecutable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("collector");
        startInfo.ArgumentList.Add(shouldRun ? "install" : "status");
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not invoke installed executable to restore collector state.");
        var (_, error) = UpdateInstaller.ReadProcessOutputAsync(
            process,
            TimeSpan.FromSeconds(OctetLedgerDefaults.ExternalProcessTimeoutSeconds)).GetAwaiter().GetResult();
        if (shouldRun && process.ExitCode != 0)
            throw new InvalidOperationException($"Collector could not be restarted after update: {error.Trim()}");
    }

    private static async Task VerifyExecutableVersionAsync(string executable, Version expected, CancellationToken cancellationToken)
    {
        var version = await ReadExecutableVersionAsync(executable, cancellationToken);
        if (version != expected)
            throw new InvalidDataException($"The downloaded executable does not match release {expected} (reported: {version?.ToString() ?? "invalid"}).");
    }

    private static async Task<Version?> ReadExecutableVersionAsync(string executable, CancellationToken cancellationToken)
    {
        using var process = Process.Start(new ProcessStartInfo(executable, "version")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException($"Executable '{executable}' could not be started for version validation.");
        var (output, _) = await UpdateInstaller.ReadProcessOutputAsync(
            process,
            TimeSpan.FromSeconds(OctetLedgerDefaults.ExternalProcessTimeoutSeconds),
            cancellationToken);
        if (process.ExitCode != 0) return null;
        var trimmed = output.Trim();
        if (!trimmed.StartsWith("OctetLedger ", StringComparison.Ordinal)) return null;
        return Version.TryParse(trimmed["OctetLedger ".Length..].Trim(), out var parsed) ? parsed : null;
    }

    private static async Task<bool> CheckDatabaseCompatibilityAsync(string executable, string databasePath, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("database");
        startInfo.ArgumentList.Add("check");
        startInfo.ArgumentList.Add(databasePath);
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Executable '{executable}' could not be started for database compatibility check.");
        _ = await UpdateInstaller.ReadProcessOutputAsync(
            process,
            TimeSpan.FromSeconds(OctetLedgerDefaults.ExternalProcessTimeoutSeconds),
            cancellationToken);
        return process.ExitCode == 0;
    }

    private static string? ResolveFinalPath(string path)
    {
        try
        {
            var info = new FileInfo(path);
            var resolved = info.LinkTarget is null ? null : info.ResolveLinkTarget(returnFinalTarget: true);
            return resolved?.FullName ?? path;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return path;
        }
    }

    private static bool CheckDirectoryWritable(string directory)
    {
        if (!Directory.Exists(directory)) return false;
        var probe = Path.Combine(directory, $".ol-write-probe-{Guid.NewGuid():N}");
        try
        {
            using var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        finally { TryDeleteFile(probe); }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
