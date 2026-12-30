using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using OctetLedger.Cli;
using OctetLedger.Core;

namespace OctetLedger.Tests;

public class V015ParityAndUpdaterTests
{
    private static byte[] MakeElf64(ushort machine)
    {
        var bytes = new byte[64];
        bytes[0] = 0x7F;
        bytes[1] = (byte)'E';
        bytes[2] = (byte)'L';
        bytes[3] = (byte)'F';
        bytes[4] = 2; // 64-bit
        bytes[5] = 1; // little-endian
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(18, 2), machine);
        return bytes;
    }

    private static byte[] MakeMachO64(uint cpuType)
    {
        var bytes = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), 0xFEEDFACFu);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), cpuType);
        return bytes;
    }

    private static (string ArchivePath, string ChecksumText) CreateTarGz(
        string directory,
        params (string Name, TarEntryType Type, byte[]? Content, string? LinkTarget)[] entries)
    {
        var archivePath = Path.Combine(directory, $"pkg-{Guid.NewGuid():N}.tar.gz");
        using (var file = File.Create(archivePath))
        using (var gzip = new GZipStream(file, CompressionMode.Compress))
        using (var writer = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: false))
        {
            foreach (var (name, type, content, linkTarget) in entries)
            {
                TarEntry entry = type switch
                {
                    TarEntryType.Directory => new PaxTarEntry(TarEntryType.Directory, name),
                    TarEntryType.SymbolicLink => new PaxTarEntry(TarEntryType.SymbolicLink, name) { LinkName = linkTarget ?? "target" },
                    TarEntryType.HardLink => new PaxTarEntry(TarEntryType.HardLink, name) { LinkName = linkTarget ?? "target" },
                    _ => new PaxTarEntry(TarEntryType.RegularFile, name)
                    {
                        DataStream = new MemoryStream(content ?? [])
                    }
                };
                writer.WriteEntry(entry);
            }
        }
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(archivePath))).ToLowerInvariant();
        return (archivePath, $"{hash}  {Path.GetFileName(archivePath)}\n");
    }

    private static UpdateRelease MakeRelease(string version = "0.16.0", string runtime = "linux-x64")
    {
        var name = $"OctetLedger-{version}-{runtime}.tar.gz";
        return new UpdateRelease(
            new Version(version),
            new Uri($"https://github.com/Roman-Cuisset/octet-ledger/releases/tag/v{version}"),
            new Uri($"https://github.com/Roman-Cuisset/octet-ledger/releases/download/v{version}/{name}"),
            new Uri($"https://github.com/Roman-Cuisset/octet-ledger/releases/download/v{version}/{name}.sha256"),
            name);
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("pkg/../../escape")]
    [InlineData("/etc/passwd")]
    [InlineData("pkg\\..\\evil")]
    [InlineData("C:evil")]
    public void ValidateTarEntryNameRejectsUnsafePaths(string name)
    {
        Assert.Throws<InvalidDataException>(() => UnixUpdateManager.ValidateTarEntryName(name));
    }

    [Fact]
    public void ExtractTarGzRejectsSymlinksAndHardlinksAndTraversal()
    {
        var temp = Directory.CreateTempSubdirectory("ol-v15-tar-");
        try
        {
            var (symlinkTar, _) = CreateTarGz(temp.FullName,
                ("pkg/", TarEntryType.Directory, null, null),
                ("pkg/link", TarEntryType.SymbolicLink, null, "/etc/passwd"));
            Assert.Throws<InvalidDataException>(() =>
                UnixUpdateManager.ExtractTarGzSafely(symlinkTar, Path.Combine(temp.FullName, "out1")));

            var (hardlinkTar, _) = CreateTarGz(temp.FullName,
                ("pkg/octetledger", TarEntryType.RegularFile, MakeElf64(62), null),
                ("pkg/hard", TarEntryType.HardLink, null, "pkg/octetledger"));
            Assert.Throws<InvalidDataException>(() =>
                UnixUpdateManager.ExtractTarGzSafely(hardlinkTar, Path.Combine(temp.FullName, "out2")));

            var (traversalTar, _) = CreateTarGz(temp.FullName,
                ("../outside", TarEntryType.RegularFile, [1, 2, 3], null));
            Assert.Throws<InvalidDataException>(() =>
                UnixUpdateManager.ExtractTarGzSafely(traversalTar, Path.Combine(temp.FullName, "out3")));
            Assert.False(File.Exists(Path.Combine(temp.FullName, "outside")));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void ExtractTarGzEnforcesSizeAndEntryLimits()
    {
        var temp = Directory.CreateTempSubdirectory("ol-v15-limits-");
        try
        {
            var (bigTar, _) = CreateTarGz(temp.FullName,
                ("pkg/octetledger", TarEntryType.RegularFile, new byte[4096], null));
            Assert.Throws<InvalidDataException>(() =>
                UnixUpdateManager.ExtractTarGzSafely(bigTar, Path.Combine(temp.FullName, "out1"), maxExtractedBytes: 1024));

            var (manyTar, _) = CreateTarGz(temp.FullName,
                ("pkg/a", TarEntryType.RegularFile, [1], null),
                ("pkg/b", TarEntryType.RegularFile, [2], null),
                ("pkg/c", TarEntryType.RegularFile, [3], null));
            Assert.Throws<InvalidDataException>(() =>
                UnixUpdateManager.ExtractTarGzSafely(manyTar, Path.Combine(temp.FullName, "out2"), maxEntries: 2));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("linux-x64", 62, true)]
    [InlineData("linux-arm64", 183, true)]
    [InlineData("linux-x64", 183, false)]
    [InlineData("linux-arm64", 62, false)]
    public void ValidateExecutableHeaderChecksElfArchitecture(string runtime, ushort machine, bool shouldPass)
    {
        var temp = Directory.CreateTempSubdirectory("ol-v15-elf-");
        try
        {
            var file = Path.Combine(temp.FullName, "octetledger");
            File.WriteAllBytes(file, MakeElf64(machine));
            if (shouldPass) UnixUpdateManager.ValidateExecutableHeader(file, runtime);
            else Assert.Throws<InvalidDataException>(() => UnixUpdateManager.ValidateExecutableHeader(file, runtime));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("osx-x64", 0x01000007u, true)]
    [InlineData("osx-arm64", 0x0100000Cu, true)]
    [InlineData("osx-x64", 0x0100000Cu, false)]
    [InlineData("osx-arm64", 0x01000007u, false)]
    public void ValidateExecutableHeaderChecksMachOArchitecture(string runtime, uint cpuType, bool shouldPass)
    {
        var temp = Directory.CreateTempSubdirectory("ol-v15-macho-");
        try
        {
            var file = Path.Combine(temp.FullName, "octetledger");
            File.WriteAllBytes(file, MakeMachO64(cpuType));
            if (shouldPass) UnixUpdateManager.ValidateExecutableHeader(file, runtime);
            else Assert.Throws<InvalidDataException>(() => UnixUpdateManager.ValidateExecutableHeader(file, runtime));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("/opt/homebrew/Cellar/octetledger/0.14.0/bin/octetledger", true, "Homebrew")]
    [InlineData("/usr/local/Cellar/octetledger/0.14.0/bin/octetledger", true, "Homebrew")]
    [InlineData("/home/linuxbrew/.linuxbrew/bin/octetledger", true, "Linuxbrew")]
    [InlineData("/usr/bin/octetledger", true, "system package manager")]
    [InlineData("/snap/octetledger/current/octetledger", true, "Snap")]
    [InlineData("/var/lib/flatpak/app/octetledger/octetledger", true, "Flatpak")]
    [InlineData("/nix/store/abc123-octetledger/bin/octetledger", true, "Nix")]
    [InlineData("/home/alice/.local/bin/octetledger", false, null)]
    public void DetectManagedInstallationIdentifiesExternalPackageManagers(string resolvedPath, bool expectedManaged, string? expectedHint)
    {
        var info = UnixUpdateManager.DetectManagedInstallation(
            "/usr/local/bin/octetledger",
            resolveFinalPath: _ => resolvedPath,
            isDirectoryWritable: _ => true);

        Assert.Equal(expectedManaged, info.IsManaged);
        Assert.Equal(expectedHint, info.ManagerHint);
    }

    [Fact]
    public async Task UnixUpdateInstallSwapsAtomicallyPreservesRollbackAndRestoresCollector()
    {
        var temp = Directory.CreateTempSubdirectory("ol-v15-up-ok-");
        try
        {
            var installDir = temp.CreateSubdirectory("bin");
            var target = Path.Combine(installDir.FullName, "octetledger");
            var dbPath = Path.Combine(temp.FullName, "octetledger.db");
            var oldBytes = MakeElf64(62);
            oldBytes[40] = 0x11;
            var newBytes = MakeElf64(62);
            newBytes[40] = 0x22;
            File.WriteAllBytes(target, oldBytes);
            File.WriteAllText(dbPath, "preserved-db-content");

            var (archive, checksum) = CreateTarGz(temp.FullName,
                ("OctetLedger-0.16.0-linux-x64/octetledger", TarEntryType.RegularFile, newBytes, null));

            var events = new List<string>();
            var hooks = new UnixUpdateHooks
            {
                RuntimeIdentifierOverride = "linux-x64",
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
                StopCollector = () => events.Add("stop"),
                RestoreCollector = (_, running) => events.Add($"restore:{running}"),
                SetExecutableMode = _ => { },
                ResolveFinalPath = p => p,
                IsDirectoryWritable = _ => true
            };

            using var client = new HttpClient();
            await UnixUpdateManager.InstallAsync(MakeRelease("0.16.0", "linux-x64"), client, target, dbPath, hooks);

            Assert.Equal(newBytes, File.ReadAllBytes(target));
            Assert.Equal(oldBytes, File.ReadAllBytes(Path.Combine(installDir.FullName, UnixUpdateManager.RollbackFileName)));
            Assert.Equal("preserved-db-content", File.ReadAllText(dbPath));
            Assert.Equal(["stop", "restore:True"], events);
            Assert.False(File.Exists(Path.Combine(installDir.FullName, UnixUpdateManager.TransactionFileName)));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public async Task UnixUpdateInstallRollsBackOnPostReplaceFailureAndRejectsBadChecksumOrDiskSpace()
    {
        var temp = Directory.CreateTempSubdirectory("ol-v15-up-fail-");
        try
        {
            var installDir = temp.CreateSubdirectory("bin");
            var target = Path.Combine(installDir.FullName, "octetledger");
            var oldBytes = MakeElf64(62);
            oldBytes[40] = 0xAA;
            var newBytes = MakeElf64(62);
            newBytes[40] = 0xBB;
            File.WriteAllBytes(target, oldBytes);

            var (archive, checksum) = CreateTarGz(temp.FullName,
                ("pkg/octetledger", TarEntryType.RegularFile, newBytes, null));

            // 1. Bad SHA-256
            using var client = new HttpClient();
            await Assert.ThrowsAsync<InvalidDataException>(() => UnixUpdateManager.InstallAsync(
                MakeRelease(), client, target, Path.Combine(temp.FullName, "none.db"),
                new UnixUpdateHooks
                {
                    RuntimeIdentifierOverride = "linux-x64",
                    DownloadAsync = (uri, dest, _) =>
                    {
                        if (uri.AbsolutePath.EndsWith(".sha256", StringComparison.Ordinal))
                            File.WriteAllText(dest, new string('0', 64) + "  pkg.tar.gz\n");
                        else
                            File.Copy(archive, dest, overwrite: true);
                        return Task.CompletedTask;
                    },
                    SetExecutableMode = _ => { },
                    ResolveFinalPath = p => p,
                    IsDirectoryWritable = _ => true
                }));
            Assert.Equal(oldBytes, File.ReadAllBytes(target));

            // 2. Insufficient disk space
            await Assert.ThrowsAsync<IOException>(() => UnixUpdateManager.InstallAsync(
                MakeRelease(), client, target, Path.Combine(temp.FullName, "none.db"),
                new UnixUpdateHooks
                {
                    RuntimeIdentifierOverride = "linux-x64",
                    DownloadAsync = (uri, dest, _) =>
                    {
                        if (uri.AbsolutePath.EndsWith(".sha256", StringComparison.Ordinal))
                            File.WriteAllText(dest, checksum);
                        else
                            File.Copy(archive, dest, overwrite: true);
                        return Task.CompletedTask;
                    },
                    GetFreeDiskBytes = _ => 1024,
                    SetExecutableMode = _ => { },
                    ResolveFinalPath = p => p,
                    IsDirectoryWritable = _ => true
                }));
            Assert.Equal(oldBytes, File.ReadAllBytes(target));

            // 3. Post-replacement failure triggers automatic rollback
            var restored = false;
            await Assert.ThrowsAsync<InvalidOperationException>(() => UnixUpdateManager.InstallAsync(
                MakeRelease(), client, target, Path.Combine(temp.FullName, "none.db"),
                new UnixUpdateHooks
                {
                    RuntimeIdentifierOverride = "linux-x64",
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
                    RestoreCollector = (_, _) => restored = true,
                    FailAfterReplaceForTest = (_, _) => throw new InvalidOperationException("simulated post-replace crash"),
                    SetExecutableMode = _ => { },
                    ResolveFinalPath = p => p,
                    IsDirectoryWritable = _ => true
                }));
            Assert.Equal(oldBytes, File.ReadAllBytes(target));
            Assert.True(restored);
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public async Task UnixRollbackRefusesIncompatibleDatabaseSchemaWithoutTouchingBinary()
    {
        var temp = Directory.CreateTempSubdirectory("ol-v15-rb-compat-");
        try
        {
            var installDir = temp.CreateSubdirectory("bin");
            var target = Path.Combine(installDir.FullName, "octetledger");
            var rollback = Path.Combine(installDir.FullName, UnixUpdateManager.RollbackFileName);
            var dbPath = Path.Combine(temp.FullName, "octetledger.db");
            var currentBytes = MakeElf64(62);
            currentBytes[40] = 0x77;
            var oldBytes = MakeElf64(62);
            oldBytes[40] = 0x66;
            File.WriteAllBytes(target, currentBytes);
            File.WriteAllBytes(rollback, oldBytes);
            File.WriteAllText(dbPath, "schema-v7-data");

            var hooks = new UnixUpdateHooks
            {
                RuntimeIdentifierOverride = "linux-x64",
                ReadVersionAsync = (_, _) => Task.FromResult<Version?>(new Version(0, 13, 0)),
                CheckDatabaseCompatibilityAsync = (_, _, _) => Task.FromResult(false),
                SetExecutableMode = _ => { },
                ResolveFinalPath = p => p,
                IsDirectoryWritable = _ => true
            };

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                UnixUpdateManager.RollbackAsync(target, dbPath, hooks));
            Assert.Equal(currentBytes, File.ReadAllBytes(target));
            Assert.Equal("schema-v7-data", File.ReadAllText(dbPath));

            // Now confirm rollback succeeds when DB schema IS compatible.
            var compatibleHooks = new UnixUpdateHooks
            {
                RuntimeIdentifierOverride = "linux-x64",
                ReadVersionAsync = (_, _) => Task.FromResult<Version?>(new Version(0, 14, 0)),
                VerifyVersionAsync = (_, _, _) => Task.CompletedTask,
                CheckDatabaseCompatibilityAsync = (_, _, _) => Task.FromResult(true),
                GetCollectorState = () => (Installed: false, Running: false),
                SetExecutableMode = _ => { },
                ResolveFinalPath = p => p,
                IsDirectoryWritable = _ => true
            };

            var restoredVersion = await UnixUpdateManager.RollbackAsync(target, dbPath, compatibleHooks);
            Assert.Equal(new Version(0, 14, 0), restoredVersion);
            Assert.Equal(oldBytes, File.ReadAllBytes(target));
            Assert.Equal("schema-v7-data", File.ReadAllText(dbPath));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public async Task RecoverPendingTransactionHandlesHealthyTargetAndIncompatibleBackupSafely()
    {
        var temp = Directory.CreateTempSubdirectory("ol-v15-recover-");
        try
        {
            var installDir = temp.CreateSubdirectory("bin");
            var target = Path.Combine(installDir.FullName, "octetledger");
            var staged = Path.Combine(installDir.FullName, ".octetledger.new.tx1");
            var backup = Path.Combine(installDir.FullName, ".octetledger.backup.tx1");
            var txPath = Path.Combine(installDir.FullName, UnixUpdateManager.TransactionFileName);
            var dbPath = Path.Combine(temp.FullName, "octetledger.db");

            // Case 1: Target healthy -> clean up staged & tx
            File.WriteAllBytes(target, MakeElf64(62));
            File.WriteAllBytes(staged, [1, 2, 3]);
            File.WriteAllText(txPath, JsonSerializer.Serialize(new UpdateTransactionState(
                "tx1", "replaced", "0.15.0", target, staged, backup, null, false, false, DateTimeOffset.UtcNow)));

            var result1 = await UnixUpdateManager.RecoverPendingTransactionAsync(target, dbPath, new UnixUpdateHooks
            {
                VerifyVersionAsync = (_, _, _) => Task.CompletedTask,
                ResolveFinalPath = p => p
            });
            Assert.True(result1.HadPendingTransaction);
            Assert.True(result1.Recovered);
            Assert.False(File.Exists(staged));
            Assert.False(File.Exists(txPath));

            // Case 2: Target missing + backup incompatible with newer DB -> refuse silent downgrade
            File.Delete(target);
            File.WriteAllBytes(backup, MakeElf64(62));
            File.WriteAllText(dbPath, "newer-db");
            File.WriteAllText(txPath, JsonSerializer.Serialize(new UpdateTransactionState(
                "tx2", "replaced", "0.15.0", target, staged, backup, null, false, false, DateTimeOffset.UtcNow)));

            var result2 = await UnixUpdateManager.RecoverPendingTransactionAsync(target, dbPath, new UnixUpdateHooks
            {
                CheckDatabaseCompatibilityAsync = (_, _, _) => Task.FromResult(false),
                ResolveFinalPath = p => p
            });
            Assert.True(result2.HadPendingTransaction);
            Assert.False(result2.Recovered);
            Assert.False(File.Exists(target));
            Assert.Equal("newer-db", File.ReadAllText(dbPath));
            Assert.True(File.Exists(txPath));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public async Task UnixUpdateInstallRejectsConcurrentLockContention()
    {
        var temp = Directory.CreateTempSubdirectory("ol-v15-lock-");
        try
        {
            var installDir = temp.CreateSubdirectory("bin");
            var target = Path.Combine(installDir.FullName, "octetledger");
            File.WriteAllBytes(target, MakeElf64(62));
            var lockPath = Path.Combine(installDir.FullName, UnixUpdateManager.LockFileName);

            using var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            using var client = new HttpClient();
            await Assert.ThrowsAsync<TimeoutException>(() => UnixUpdateManager.InstallAsync(
                MakeRelease(), client, target, Path.Combine(temp.FullName, "none.db"),
                new UnixUpdateHooks
                {
                    RuntimeIdentifierOverride = "linux-x64",
                    ResolveFinalPath = p => p,
                    IsDirectoryWritable = _ => true
                }));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void SystemdAndLaunchdUnitBuildersAndParsersHandleSpecialPaths()
    {
        var exeLinux = "/home/alice/my apps/100%/octetledger";
        var systemd = CollectorTaskManager.BuildSystemdUserUnit(exeLinux, "/home/alice/my data/OctetLedger");
        Assert.Contains("SuccessExitStatus=3", systemd);
        Assert.Contains("SyslogIdentifier=octetledger-collector", systemd);
        Assert.Contains("100%%", systemd);
        Assert.Contains("Environment=\"XDG_DATA_HOME=/home/alice/my data\"", systemd);
        Assert.Equal(exeLinux, CollectorTaskManager.ParseSystemdExecStart(systemd));

        var exeMac = "/Users/alice/Applications/OctetLedger & Friends/octetledger";
        var plist = CollectorTaskManager.BuildLaunchAgentPlist(exeMac, "/Users/alice/Library/Application Support/OctetLedger/launchd.err.log");
        var doc = XDocument.Parse(plist);
        Assert.NotNull(doc.Root);
        Assert.Contains("<key>ProcessType</key>", plist);
        Assert.Contains("<string>Background</string>", plist);
        Assert.Contains("<key>ThrottleInterval</key>", plist);
        Assert.Contains("<key>ExitTimeOut</key>", plist);
        Assert.Equal(exeMac, CollectorTaskManager.ParseLaunchAgentExecutable(plist));
    }

    [Fact]
    public void DoctorJsonIsNonDestructiveAndIncludesAllRequiredSections()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = DiagnosticsCommand.RunDoctor(new Version(0, 15, 0), ["--json"], output, error);

        Assert.True(exitCode is 0 or 1);
        Assert.Equal("", error.ToString());
        using var json = JsonDocument.Parse(output.ToString());
        var root = json.RootElement;
        Assert.Equal("0.15.0", root.GetProperty("version").GetString());
        Assert.False(root.GetProperty("networkTransferPerformed").GetBoolean());
        Assert.False(root.GetProperty("destructive").GetBoolean());
        Assert.True(root.TryGetProperty("platform", out _));
        Assert.True(root.TryGetProperty("osArchitecture", out _));
        Assert.True(root.TryGetProperty("processArchitecture", out _));
        Assert.True(root.TryGetProperty("networkProvider", out _));
        Assert.True(root.TryGetProperty("paths", out _));
        Assert.True(root.TryGetProperty("configuration", out _));
        Assert.True(root.TryGetProperty("collection", out _));
        Assert.True(root.TryGetProperty("storage", out _));
        Assert.True(root.TryGetProperty("updates", out _));
        Assert.True(root.TryGetProperty("limitations", out _));

        // Invalid flags exit 2
        Assert.Equal(2, DiagnosticsCommand.RunDoctor(new Version(0, 15, 0), ["--bogus"], new StringWriter(), new StringWriter()));
    }

    [Fact]
    public void VersionFlagProducesCleanOutputWithoutDatabaseOrNetwork()
    {
        var original = Console.Out;
        try
        {
            var writer = new StringWriter();
            Console.SetOut(writer);
            var code = DiagnosticsCommand.ShowVersion(new Version(0, 15, 0), []);
            Assert.Equal(0, code);
            Assert.Equal("OctetLedger 0.15.0", writer.ToString().Trim());
        }
        finally { Console.SetOut(original); }
    }
}
