using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OctetLedger.Cli;
using OctetLedger.Core;

namespace OctetLedger.Tests;

[Collection("Process-wide qualification state")]
public class V015M2QualificationTests
{
    [Fact]
    public void DoctorDetectsCorruptSettingsAndCorruptDatabase()
    {
        var temp = Directory.CreateTempSubdirectory("ol-m2-doctor-");
        try
        {
            AppDataPaths.ConfigureDataDirectory(temp.FullName);

            // Corrupt settings JSON
            File.WriteAllText(AppDataPaths.SettingsPath, "{not-json");
            var out1 = new StringWriter();
            var err1 = new StringWriter();
            var code1 = DiagnosticsCommand.RunDoctor(new Version(0, 15, 0), ["--json"], out1, err1);
            Assert.Equal(1, code1);
            using (var json = JsonDocument.Parse(out1.ToString()))
            {
                Assert.Equal("invalid", json.RootElement.GetProperty("configuration").GetProperty("state").GetString());
                Assert.False(json.RootElement.GetProperty("networkTransferPerformed").GetBoolean());
                Assert.False(json.RootElement.GetProperty("destructive").GetBoolean());
            }

            // Valid settings + corrupt SQLite database
            File.Delete(AppDataPaths.SettingsPath);
            File.WriteAllText(AppDataPaths.DatabasePath, "this is not a sqlite database");
            var out2 = new StringWriter();
            var code2 = DiagnosticsCommand.RunDoctor(new Version(0, 15, 0), ["--json"], out2, new StringWriter());
            Assert.Equal(1, code2);
            using (var json = JsonDocument.Parse(out2.ToString()))
            {
                Assert.Equal("failed", json.RootElement.GetProperty("storage").GetProperty("state").GetString());
            }

            // Healthy v7 database + missing settings (not created)
            File.Delete(AppDataPaths.DatabasePath);
            using (var store = new TrafficStore(AppDataPaths.DatabasePath))
            {
                _ = store.GetStatus();
            }
            var out3 = new StringWriter();
            DiagnosticsCommand.RunDoctor(new Version(0, 15, 0), ["--json"], out3, new StringWriter());
            Assert.False(File.Exists(AppDataPaths.SettingsPath));
            using (var json = JsonDocument.Parse(out3.ToString()))
            {
                Assert.Equal("healthy", json.RootElement.GetProperty("storage").GetProperty("state").GetString());
                Assert.Equal(7, json.RootElement.GetProperty("storage").GetProperty("actualSchemaVersion").GetInt32());
                Assert.Equal("default_not_created", json.RootElement.GetProperty("configuration").GetProperty("state").GetString());
            }
        }
        finally
        {
            AppDataPaths.ResetDataDirectoryForTest();
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RecoveryIsIdempotentAcrossRepeatedCalls()
    {
        var temp = Directory.CreateTempSubdirectory("ol-m2-idem-");
        try
        {
            var installDir = temp.CreateSubdirectory("bin");
            var target = Path.Combine(installDir.FullName, "octetledger");
            var staged = Path.Combine(installDir.FullName, ".octetledger.new.idem1");
            var backup = Path.Combine(installDir.FullName, ".octetledger.backup.idem1");
            var rollback = Path.Combine(installDir.FullName, UnixUpdateManager.RollbackFileName);
            var txPath = Path.Combine(installDir.FullName, UnixUpdateManager.TransactionFileName);

            File.WriteAllText(target, "valid-target");
            File.WriteAllText(staged, "leftover-staged");
            File.WriteAllText(backup, "leftover-backup");
            File.WriteAllText(rollback, "keep-this-rollback");
            File.WriteAllText(txPath, JsonSerializer.Serialize(new UpdateTransactionState(
                "idem1", "replaced", "0.15.0", target, staged, backup, null, false, false, DateTimeOffset.UtcNow)));

            var hooks = new UnixUpdateHooks
            {
                VerifyVersionAsync = (_, _, _) => Task.CompletedTask,
                ResolveFinalPath = p => p
            };

            var first = await UnixUpdateManager.RecoverPendingTransactionAsync(target, Path.Combine(temp.FullName, "none.db"), hooks);
            Assert.True(first.HadPendingTransaction);
            Assert.True(first.Recovered);
            Assert.False(File.Exists(staged));
            Assert.False(File.Exists(backup));
            Assert.True(File.Exists(rollback)); // Official rollback binary must NOT be deleted.
            Assert.False(File.Exists(txPath));

            var second = await UnixUpdateManager.RecoverPendingTransactionAsync(target, Path.Combine(temp.FullName, "none.db"), hooks);
            Assert.False(second.HadPendingTransaction);
            Assert.True(second.Recovered);
            Assert.True(File.Exists(rollback));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task FailedCollectorRestartTriggersAutomaticRollback()
    {
        var temp = Directory.CreateTempSubdirectory("ol-m2-restart-fail-");
        try
        {
            var installDir = temp.CreateSubdirectory("bin");
            var target = Path.Combine(installDir.FullName, "octetledger");
            var oldBytes = MakeHeaderForCurrentPlatform(0x11);
            var newBytes = MakeHeaderForCurrentPlatform(0x22);
            File.WriteAllBytes(target, oldBytes);

            var runtime = ResolveUnixRuntimeForTest();
            var (archive, checksum) = CreateTarGz(temp.FullName, $"OctetLedger-0.15.99-{runtime}/octetledger", newBytes);

            var restoreCalls = 0;
            var hooks = new UnixUpdateHooks
            {
                RuntimeIdentifierOverride = runtime,
                DownloadAsync = (uri, dest, _) =>
                {
                    if (uri.AbsolutePath.EndsWith(".sha256", StringComparison.Ordinal))
                        File.WriteAllText(dest, checksum);
                    else
                        File.Copy(archive, dest, overwrite: true);
                    return Task.CompletedTask;
                },
                VerifyVersionAsync = (_, _, _) => Task.CompletedTask,
                GetFreeDiskBytes = _ => 1024L * 1024 * 1024,
                GetCollectorState = () => (Installed: true, Running: true),
                StopCollector = () => { },
                RestoreCollector = (_, _) =>
                {
                    restoreCalls++;
                    if (restoreCalls == 1)
                        throw new InvalidOperationException("simulated collector restart failure");
                },
                SetExecutableMode = _ => { },
                ResolveFinalPath = p => p,
                IsDirectoryWritable = _ => true
            };

            using var client = new HttpClient();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                UnixUpdateManager.InstallAsync(MakeRelease("0.15.99", runtime), client, target, Path.Combine(temp.FullName, "none.db"), hooks));

            Assert.Equal(oldBytes, File.ReadAllBytes(target));
            Assert.Equal(2, restoreCalls);
            Assert.False(File.Exists(Path.Combine(installDir.FullName, UnixUpdateManager.TransactionFileName)));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CorruptTransactionFileIsDetectedAndNeverSilentlyIgnored()
    {
        var temp = Directory.CreateTempSubdirectory("ol-m2-corrupt-tx-");
        try
        {
            var installDir = temp.CreateSubdirectory("bin");
            var target = Path.Combine(installDir.FullName, "octetledger");
            var txPath = Path.Combine(installDir.FullName, UnixUpdateManager.TransactionFileName);
            File.WriteAllBytes(target, MakeHeaderForCurrentPlatform(0x33));
            File.WriteAllText(txPath, "{corrupt-truncated-json");

            Assert.True(UnixUpdateManager.HasTransactionFile(target));
            Assert.Null(UnixUpdateManager.ReadPendingTransaction(target));

            var recovery = await UnixUpdateManager.RecoverPendingTransactionAsync(target, Path.Combine(temp.FullName, "none.db"), new UnixUpdateHooks
            {
                ResolveFinalPath = p => p
            });
            Assert.True(recovery.HadPendingTransaction);
            Assert.False(recovery.Recovered);
            Assert.True(File.Exists(txPath)); // Preserved for explicit operator inspection.
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void CollectorLockIsScopedToDataDirectoryIgnoringTmpDirChanges()
    {
        if (OperatingSystem.IsWindows()) return;
        var temp = Directory.CreateTempSubdirectory("ol-m2-lock-");
        var origTmp = Environment.GetEnvironmentVariable("TMPDIR");
        try
        {
            var tmpA = temp.CreateSubdirectory("tmp-a").FullName;
            var tmpB = temp.CreateSubdirectory("tmp-b").FullName;
            var dataDir = temp.CreateSubdirectory("data").FullName;
            var lockPath = Path.Combine(dataDir, "collector.lock");

            Environment.SetEnvironmentVariable("TMPDIR", tmpA);
            using var lockA = CollectorProcessLock.TryAcquireFile(lockPath);
            Assert.NotNull(lockA);

            Environment.SetEnvironmentVariable("TMPDIR", tmpB);
            Assert.Null(CollectorProcessLock.TryAcquireFile(lockPath));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TMPDIR", origTmp);
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task NativeUnixUpdaterEndToEndWithRealPublishedBinaries()
    {
        var currentBin = Environment.GetEnvironmentVariable("OCTETLEDGER_TEST_CURRENT_BIN");
        var nextBin = Environment.GetEnvironmentVariable("OCTETLEDGER_TEST_NEXT_BIN");
        if (OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(currentBin) || string.IsNullOrWhiteSpace(nextBin))
            return; // Runs natively on Linux/macOS CI runners when real binaries are staged.

        var runtime = UpdateChecker.ResolveRuntimeIdentifier()
            ?? throw new PlatformNotSupportedException("Unsupported runtime.");
        var temp = Directory.CreateTempSubdirectory("ol-m2-real-updater-");
        try
        {
            var installDir = temp.CreateSubdirectory("install dir with spaces");
            var target = Path.Combine(installDir.FullName, "octetledger");
            var dataDir = temp.CreateSubdirectory("data");
            var dbPath = Path.Combine(dataDir.FullName, "octetledger.db");

            File.Copy(currentBin, target, overwrite: true);
            File.SetUnixFileMode(target,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

            var previousVersionOutput = RunVersion(target);
            var previousVersion = Version.Parse(previousVersionOutput["OctetLedger ".Length..]);
            var nextVersionOutput = RunVersion(nextBin);
            var nextVersion = Version.Parse(nextVersionOutput["OctetLedger ".Length..]);
            Assert.True(nextVersion > previousVersion);

            // Create realistic v7 database with traffic & zero spans before update.
            using (var store = new TrafficStore(dbPath))
            {
                var t0 = new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero);
                store.Collect([new NetworkInterfaceSnapshot("eth0", "eth0", "eth0", "Ethernet", "Up", 1_000_000_000, 1000, 500, t0)], t0);
                store.Collect([new NetworkInterfaceSnapshot("eth0", "eth0", "eth0", "Ethernet", "Up", 1_000_000_000, 11000, 5500, t0.AddMinutes(1))], t0.AddMinutes(1));
                store.Collect([new NetworkInterfaceSnapshot("eth0", "eth0", "eth0", "Ethernet", "Up", 1_000_000_000, 11000, 5500, t0.AddMinutes(2))], t0.AddMinutes(2));
            }
            var (beforeRx, beforeTx) = ReadDbTotals(dbPath);
            Assert.Equal(10000, beforeRx);
            Assert.Equal(5000, beforeTx);

            var nextBytes = File.ReadAllBytes(nextBin);
            var (archive, checksum) = CreateTarGz(temp.FullName, $"OctetLedger-{nextVersion}-{runtime}/octetledger", nextBytes);

            var hooks = new UnixUpdateHooks
            {
                DownloadAsync = (uri, dest, _) =>
                {
                    if (uri.AbsolutePath.EndsWith(".sha256", StringComparison.Ordinal))
                        File.WriteAllText(dest, checksum);
                    else
                        File.Copy(archive, dest, overwrite: true);
                    return Task.CompletedTask;
                },
                GetCollectorState = () => (Installed: false, Running: false)
            };

            // 1. Real integrated update to the test-only next version.
            using var client = new HttpClient();
            await UnixUpdateManager.InstallAsync(MakeRelease(nextVersion.ToString(), runtime), client, target, dbPath, hooks);
            Assert.Equal(nextVersionOutput, RunVersion(target));
            var (afterUpRx, afterUpTx) = ReadDbTotals(dbPath);
            Assert.Equal(beforeRx, afterUpRx);
            Assert.Equal(beforeTx, afterUpTx);
            Assert.True(File.Exists(Path.Combine(installDir.FullName, UnixUpdateManager.RollbackFileName)));

            // 2. Real rollback to the previous binary and its compatibility check against v7.
            var restoredVersion = await UnixUpdateManager.RollbackAsync(target, dbPath, new UnixUpdateHooks
            {
                GetCollectorState = () => (Installed: false, Running: false)
            });
            Assert.Equal(previousVersion, restoredVersion);
            Assert.Equal(previousVersionOutput, RunVersion(target));
            var (afterRbRx, afterRbTx) = ReadDbTotals(dbPath);
            Assert.Equal(beforeRx, afterRbRx);
            Assert.Equal(beforeTx, afterRbTx);

            // 3. Incompatible schema rollback refusal (bump temp DB copy to user_version = 99)
            var futureDb = Path.Combine(temp.FullName, "future.db");
            File.Copy(dbPath, futureDb);
            using (var conn = new SqliteConnection($"Data Source={futureDb};Pooling=false"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA user_version = 99;";
                cmd.ExecuteNonQuery();
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                UnixUpdateManager.RollbackAsync(target, futureDb, new UnixUpdateHooks
                {
                    GetCollectorState = () => (Installed: false, Running: false)
                }));
            Assert.Equal(previousVersionOutput, RunVersion(target));

            // 4. Read-only directory refusal on Unix (skip only if running as root)
            var roDir = temp.CreateSubdirectory("readonly");
            var roTarget = Path.Combine(roDir.FullName, "octetledger");
            File.Copy(currentBin, roTarget);
            File.SetUnixFileMode(roDir.FullName, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                var info = UnixUpdateManager.DetectManagedInstallation(roTarget);
                // When non-root, directory must report not writable.
                if (Environment.UserName != "root")
                {
                    Assert.False(info.IsWritable);
                    await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                        UnixUpdateManager.InstallAsync(MakeRelease(nextVersion.ToString(), runtime), client, roTarget, dbPath, hooks));
                }
            }
            finally
            {
                File.SetUnixFileMode(roDir.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static (long Rx, long Tx) ReadDbTotals(string dbPath)
    {
        using var store = new TrafficStore(dbPath);
        var rows = store.ReadTotalReportRows(DateTimeOffset.UtcNow);
        return (rows.Sum(r => r.BytesReceived), rows.Sum(r => r.BytesSent));
    }

    private static string RunVersion(string executable)
    {
        using var proc = Process.Start(new ProcessStartInfo(executable, "version")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        })!;
        var output = proc.StandardOutput.ReadToEnd().Trim();
        proc.WaitForExit(15000);
        Assert.Equal(0, proc.ExitCode);
        return output;
    }

    private static string ResolveUnixRuntimeForTest()
    {
        var arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        return OperatingSystem.IsMacOS() ? $"osx-{arch}" : $"linux-{arch}";
    }

    private static byte[] MakeHeaderForCurrentPlatform(byte marker)
    {
        var bytes = new byte[64];
        if (OperatingSystem.IsMacOS())
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), 0xFEEDFACFu);
            var cpu = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 0x0100000Cu : 0x01000007u;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), cpu);
        }
        else
        {
            bytes[0] = 0x7F;
            bytes[1] = (byte)'E';
            bytes[2] = (byte)'L';
            bytes[3] = (byte)'F';
            bytes[4] = 2;
            bytes[5] = 1;
            var machine = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? (ushort)183 : (ushort)62;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(18, 2), machine);
        }
        bytes[40] = marker;
        return bytes;
    }

    private static (string ArchivePath, string ChecksumText) CreateTarGz(string directory, string entryName, byte[] content)
    {
        var archivePath = Path.Combine(directory, $"pkg-{Guid.NewGuid():N}.tar.gz");
        using (var file = File.Create(archivePath))
        using (var gzip = new GZipStream(file, CompressionMode.Compress))
        using (var writer = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: false))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, entryName)
            {
                DataStream = new MemoryStream(content)
            });
        }
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(archivePath))).ToLowerInvariant();
        return (archivePath, $"{hash}  {Path.GetFileName(archivePath)}\n");
    }

    private static UpdateRelease MakeRelease(string version, string runtime)
    {
        var name = $"OctetLedger-{version}-{runtime}.tar.gz";
        return new UpdateRelease(
            new Version(version),
            new Uri($"https://github.com/Roman-Cuisset/octet-ledger/releases/tag/v{version}"),
            new Uri($"https://github.com/Roman-Cuisset/octet-ledger/releases/download/v{version}/{name}"),
            new Uri($"https://github.com/Roman-Cuisset/octet-ledger/releases/download/v{version}/{name}.sha256"),
            name);
    }
}
