using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using OctetLedger.Core;
using OctetLedger.Core.Platform;

namespace OctetLedger.Tests;

[CollectionDefinition("Process-wide qualification state", DisableParallelization = true)]
public sealed class ProcessWideQualificationState
{
}

[Collection("Process-wide qualification state")]
public sealed class V014StorageAndEngineTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ZeroTrafficIsCompressedPerUtcHourWhilePreservingExactSemanticsAndGaps()
    {
        using var db = new TestDatabase();
        using var store = new TrafficStore(db.Path);

        // Baseline
        store.Collect([Snap("idle0", 0, 0, 0)]);

        // 120 consecutive zero minutes spanning two UTC hours (10:01..12:00 => hours 10, 11, 12)
        for (var m = 1; m <= 120; m++)
            store.Collect([Snap("idle0", 0, 0, m)]);

        var stats = store.GetStorageStatistics();
        Assert.Equal(0, stats.ActiveMinuteRows);
        Assert.Equal(3, stats.ZeroSpanRows); // 10:01..10:59 (59), 11:00..11:59 (60), 12:00 (1)
        Assert.Equal(120, stats.ZeroIntervalsCovered);
        Assert.Equal(120, store.GetStatus().StoredMinutes);

        // Sleep gap of 10 minutes with zero delta MUST stay unmerged as a standalone span.
        store.Collect([Snap("idle0", 0, 0, 130)]);
        var statsAfterGap = store.GetStorageStatistics();
        Assert.Equal(4, statsAfterGap.ZeroSpanRows);
        Assert.Equal(121, statsAfterGap.ZeroIntervalsCovered);

        var history = store.ReadCollectionHistory(BaseTime, BaseTime.AddMinutes(131));
        Assert.Contains(history.Gaps, g => g.Reason == "unknown_collection_gap");
        var day = Assert.Single(history.Days);
        Assert.Equal(121, day.ZeroTrafficIntervals);
        Assert.Equal(121, day.MeasuredIntervals);

        // Verify longest interval is preserved accurately.
        var totals = store.ReadTotalReportRows(BaseTime.AddMinutes(131));
        var row = Assert.Single(totals);
        Assert.Equal(0, row.TotalBytes);
        Assert.Equal(600, row.LongestIntervalSeconds);
    }

    [Fact]
    public void SameMinuteZeroAndPositiveTransitionsPreserveBothDurationAndTraffic()
    {
        using var db = new TestDatabase();
        using var store = new TrafficStore(db.Path);

        var t0 = BaseTime;
        store.Collect([new("eth0", "eth0", "Ethernet", "Ethernet", "Up", 1_000_000_000, 100, 0, t0)]);
        // 20s later: zero delta
        store.Collect([new("eth0", "eth0", "Ethernet", "Ethernet", "Up", 1_000_000_000, 100, 0, t0.AddSeconds(20))]);
        Assert.Equal(1, store.GetStorageStatistics().ZeroSpanRows);

        // 40s later (still same minute): positive delta
        store.Collect([new("eth0", "eth0", "Ethernet", "Ethernet", "Up", 1_000_000_000, 600, 200, t0.AddSeconds(40))]);
        var stats = store.GetStorageStatistics();
        Assert.Equal(1, stats.ActiveMinuteRows);
        Assert.Equal(0, stats.ZeroSpanRows);

        // 55s later (still same minute): zero delta should fold into the positive minute row
        store.Collect([new("eth0", "eth0", "Ethernet", "Ethernet", "Up", 1_000_000_000, 600, 200, t0.AddSeconds(55))]);
        stats = store.GetStorageStatistics();
        Assert.Equal(1, stats.ActiveMinuteRows);
        Assert.Equal(0, stats.ZeroSpanRows);

        var bucket = Assert.Single(store.ReadBuckets(DateTimeOffset.UnixEpoch));
        Assert.Equal(500, bucket.BytesReceived);
        Assert.Equal(200, bucket.BytesSent);
        Assert.Equal(55, bucket.IntervalSeconds, precision: 2);
    }

    [Fact]
    public void MigrationFromV6PreservesAllDataCreatesBackupAndCompressesZeroRows()
    {
        using var db = new TestDatabase();
        SeedLegacyV6Database(db.Path, activeMinutes: 10, idleMinutes: 120, includeGapMinute: true, includeArchive: true, useWal: false);

        var backupFilesBefore = Directory.GetFiles(Path.GetDirectoryName(db.Path)!);
        using (var store = new TrafficStore(db.Path))
        {
            Assert.Equal(7, store.ReadSchemaVersion());
            Assert.True(store.CheckIntegrity().IsHealthy);

            var stats = store.GetStorageStatistics();
            Assert.Equal(10, stats.ActiveMinuteRows);
            Assert.True(stats.ZeroSpanRows < 10); // 121 idle rows compressed to a handful of spans
            Assert.Equal(121, stats.ZeroIntervalsCovered);
            Assert.Equal(1, stats.ArchiveDayRows);

            var totals = store.ReadTotalReportRows(BaseTime.AddDays(2));
            var active = totals.Single(r => r.InterfaceId == "eth0");
            var idle = totals.Single(r => r.InterfaceId == "idle0");
            Assert.Equal(10 * 1_000L + 50_000L, active.BytesReceived); // raw + archived
            Assert.Equal(10 * 500L + 20_000L, active.BytesSent);
            Assert.Equal(0, idle.TotalBytes);
            Assert.Equal(600, idle.LongestIntervalSeconds);
        }

        // Pre-migration backup must exist and pass integrity check as a valid v6 database.
        var backups = Directory.GetFiles(Path.GetDirectoryName(db.Path)!)
            .Except(backupFilesBefore, StringComparer.OrdinalIgnoreCase)
            .Where(f => f.EndsWith(".bak", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var backup = Assert.Single(backups);
        Assert.True(TrafficStore.CheckIntegrity(backup).IsHealthy);
    }

    [Fact]
    public void MigrationFromWalV6DatabasePreservesUncheckpointedCommittedPages()
    {
        using var db = new TestDatabase();
        SeedLegacyV6Database(db.Path, activeMinutes: 5, idleMinutes: 15, includeGapMinute: false, includeArchive: false, useWal: true);

        using var store = new TrafficStore(db.Path);
        Assert.Equal(7, store.ReadSchemaVersion());
        Assert.True(store.CheckIntegrity().IsHealthy);
        var active = store.ReadTotalReportRows(BaseTime.AddDays(1)).Single(r => r.InterfaceId == "eth0");
        Assert.Equal(5 * 1_000L, active.BytesReceived);
        Assert.Equal(5 * 500L, active.BytesSent);
    }

    [Fact]
    public void MigrationFromEmptyLegacyV6DatabaseSucceedsCleanly()
    {
        using var db = new TestDatabase();
        SeedLegacyV6Database(db.Path, activeMinutes: 0, idleMinutes: 0, includeGapMinute: false, includeArchive: false, useWal: false);

        using var store = new TrafficStore(db.Path);
        Assert.Equal(7, store.ReadSchemaVersion());
        Assert.True(store.CheckIntegrity().IsHealthy);
        Assert.Empty(store.ReadBuckets(DateTimeOffset.UnixEpoch));
    }

    [Fact]
    public void FailedMigrationRollsBackAtomicallyWithoutCorruptingOriginalV6Database()
    {
        using var db = new TestDatabase();
        SeedLegacyV6Database(db.Path, activeMinutes: 5, idleMinutes: 10, includeGapMinute: false, includeArchive: false, useWal: false);

        TrafficDatabaseSchema.MigrationFaultHook = () => throw new InvalidOperationException("Simulated mid-migration failure");
        try
        {
            Assert.Throws<InvalidOperationException>(() => new TrafficStore(db.Path));
        }
        finally
        {
            TrafficDatabaseSchema.MigrationFaultHook = null;
        }

        // Database must still be at schema v6 with all original data intact.
        using (var conn = new SqliteConnection($"Data Source={db.Path};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA user_version;";
            Assert.Equal(6L, Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture));
            cmd.CommandText = "SELECT SUM(bytes_received) FROM traffic_minute;";
            Assert.Equal(5_000L, Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture));
        }
        Assert.True(TrafficStore.CheckIntegrity(db.Path).IsHealthy);

        // Retrying without fault completes migration cleanly.
        using var recovered = new TrafficStore(db.Path);
        Assert.Equal(7, recovered.ReadSchemaVersion());
        Assert.Equal(5_000L, recovered.ReadTotalReportRows(BaseTime.AddDays(1)).Single(r => r.InterfaceId == "eth0").BytesReceived);
    }

    [Fact]
    public void MigrationAbortsSafelyWhenFreeDiskSpaceIsInsufficient()
    {
        using var db = new TestDatabase();
        SeedLegacyV6Database(db.Path, activeMinutes: 3, idleMinutes: 5, includeGapMinute: false, includeArchive: false, useWal: false);

        TrafficDatabaseSchema.FreeDiskSpaceProvider = _ => 1024; // Way below 1 MiB minimum
        try
        {
            Assert.Throws<IOException>(() => new TrafficStore(db.Path));
        }
        finally
        {
            TrafficDatabaseSchema.FreeDiskSpaceProvider = null;
        }

        using var conn = new SqliteConnection($"Data Source={db.Path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        Assert.Equal(6L, Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture));
    }

    [Fact]
    public void RetentionSplitsZeroSpanAcrossCutoffAndSubHourTimeZoneMidnight()
    {
        using var db = new TestDatabase();
        using var store = new TrafficStore(db.Path);

        // IST is UTC+05:30: UTC 18:00..18:59 straddles local midnight 00:00 IST (18:30 UTC).
        var ist = TimeZoneInfo.CreateCustomTimeZone("IST-Test", TimeSpan.FromMinutes(330), "IST", "IST");
        var start = new DateTimeOffset(2026, 3, 1, 18, 0, 0, TimeSpan.Zero);
        store.Collect([new("idle0", "idle0", "Idle", "Ethernet", "Up", 1_000_000_000, 0, 0, start)]);
        for (var m = 1; m <= 59; m++)
            store.Collect([new("idle0", "idle0", "Idle", "Ethernet", "Up", 1_000_000_000, 0, 0, start.AddMinutes(m))]);

        Assert.Equal(1, store.GetStorageStatistics().ZeroSpanRows);
        Assert.Equal(59, store.GetStorageStatistics().ZeroIntervalsCovered);

        // Retention at 2026-03-02 18:30 UTC with 1 day raw cutoff = 2026-03-01 18:30 UTC (mid-span!).
        var retention = store.ApplyRetention(1, new DateTimeOffset(2026, 3, 3, 0, 0, 0, TimeSpan.Zero), ist);
        Assert.Equal(29, retention.RawMinutesArchived); // 18:01..18:29 UTC
        Assert.Equal(30, store.GetStorageStatistics().ZeroIntervalsCovered); // 18:30..18:59 UTC

        // Archive everything older than 2026-03-10 -> remaining 30 minutes archived into next local day.
        var retention2 = store.ApplyRetention(1, new DateTimeOffset(2026, 3, 10, 0, 0, 0, TimeSpan.Zero), ist);
        Assert.Equal(30, retention2.RawMinutesArchived);
        Assert.Equal(0, store.GetStorageStatistics().ZeroIntervalsCovered);
        Assert.Equal(2, store.GetStorageStatistics().ArchiveDayRows); // Mar 1 and Mar 2 IST!
    }

    [Fact]
    public void OptimizedQueryApisProvideBoundsFilteringPaginationStreamingAggregationAndQueryPlans()
    {
        using var db = new TestDatabase();
        using var store = new TrafficStore(db.Path);

        store.Collect([Snap("eth0", 0, 0, 0), Snap("idle0", 0, 0, 0)]);
        for (var m = 1; m <= 10; m++)
            store.Collect([Snap("eth0", m * 1000L, m * 500L, m), Snap("idle0", 0, 0, m)]);

        // Bounds
        var bounds = store.GetHistoryBounds();
        Assert.Equal(BaseTime.AddMinutes(1), bounds.FirstRawMinuteUtc);
        Assert.Equal(BaseTime.AddMinutes(10), bounds.LastRawMinuteUtc);
        Assert.Equal(bounds.FirstRawMinuteUtc, store.GetFirstAvailableDateUtc());
        Assert.Equal(bounds.LastRawMinuteUtc, store.GetLastAvailableDateUtc());

        // Interfaces & collection status
        Assert.Equal(2, store.ListInterfaces().Count);
        var colStatus = store.GetCollectionStatus();
        Assert.Equal(2, colStatus.TrackedInterfaces);
        Assert.Equal(2, colStatus.ActiveInterfaces);
        Assert.False(colStatus.HasOngoingGap);

        // Filtered read (exclude zero)
        var onlyEth = store.ReadBucketsRange(new TrafficQueryFilter(
            FromUtc: BaseTime.AddMinutes(3),
            ToUtc: BaseTime.AddMinutes(8),
            InterfaceIds: ["eth0"],
            IncludeZeroTraffic: false));
        Assert.Equal(5, onlyEth.Count); // minutes 3,4,5,6,7
        Assert.All(onlyEth, b => Assert.Equal("eth0", b.InterfaceId));

        // Keyset pagination across all buckets (10 positive + 1 zero span = 11)
        var collected = new List<TrafficBucket>();
        string? cursor = null;
        do
        {
            var page = store.ReadBucketsPage(new TrafficQueryFilter(), pageSize: 4, cursor: cursor);
            collected.AddRange(page.Items);
            cursor = page.NextCursor;
            Assert.True(page.Items.Count <= 4);
            Assert.Equal(page.HasMore, cursor is not null);
        } while (cursor is not null);
        Assert.Equal(11, collected.Count);

        // SQL aggregation matches TrafficReport
        var daily = store.QueryAggregated(TrafficAggregationGranularity.Day, new TrafficQueryFilter(), TimeZoneInfo.Utc);
        Assert.Equal(2, daily.Count);
        Assert.Equal(10_000L, daily.Single(r => r.InterfaceId == "eth0").BytesReceived);
        Assert.Equal(5_000L, daily.Single(r => r.InterfaceId == "eth0").BytesSent);
        Assert.Equal(0L, daily.Single(r => r.InterfaceId == "idle0").TotalBytes);

        // Verify SQLite uses indexes
        var minPlan = store.ExplainQueryPlan("SELECT * FROM traffic_minute WHERE minute_epoch >= $f;", ("$f", BaseTime.ToUnixTimeSeconds()));
        Assert.Contains(minPlan, line => line.Contains("ix_traffic_minute_time", StringComparison.OrdinalIgnoreCase));
        var zeroPlan = store.ExplainQueryPlan("SELECT * FROM traffic_zero_span WHERE end_minute_epoch >= $f;", ("$f", BaseTime.ToUnixTimeSeconds()));
        Assert.Contains(zeroPlan, line => line.Contains("ix_traffic_zero_span_end", StringComparison.OrdinalIgnoreCase));

        // Non-blocking maintenance
        var maint = store.RunMaintenance();
        Assert.True(maint.OptimizePerformed);
        Assert.False(maint.CheckpointPerformed); // DELETE journal mode
    }

    [Fact]
    public async Task StreamingEarlyExitAndCancellationReleaseSqliteResourcesCleanly()
    {
        using var db = new TestDatabase();
        using var store = new TrafficStore(db.Path);

        store.Collect([Snap("eth0", 0, 0, 0)]);
        for (var m = 1; m <= 25; m++)
            store.Collect([Snap("eth0", m * 100L, m * 50L, m)]);

        // Early break out of async stream must dispose reader cleanly.
        var count = 0;
        await foreach (var _ in store.StreamBucketsAsync(new TrafficQueryFilter()))
        {
            count++;
            if (count == 3) break;
        }
        Assert.Equal(3, count);

        // Immediate write after early break must succeed (no dangling reader lock).
        var after = store.Collect([Snap("eth0", 2_700, 1_350, 26)]);
        Assert.Equal(200, after.BytesReceived);

        // Pre-cancelled token throws OperationCanceledException.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in store.StreamBucketsAsync(new TrafficQueryFilter(), cts.Token)) { }
        });
        Assert.ThrowsAny<OperationCanceledException>(() => store.ReadBucketsRange(new TrafficQueryFilter(), cts.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => store.ReadUnmeasuredPeriods(BaseTime, BaseTime.AddHours(1), cancellationToken: cts.Token));
    }

    [Fact]
    public void LinuxSrIovMasterSlaveIsDeduplicatedWithoutExcludingBridgeSlavesOrMatchingMacs()
    {
        var now = DateTimeOffset.UtcNow;
        var eth0 = Sample("eth0", "eth0", "Ethernet", 116_361_413, 1_275_242, now, systemIndex: 2);
        var srIovSlave = Sample("enP61083s1", "enP61083s1", "Ethernet", 121_281_713, 1_293_014, now,
            systemIndex: 3, master: "eth0", isSlave: true);
        var bridgedNic = Sample("enp4s0", "enp4s0", "Ethernet", 50_000, 20_000, now,
            systemIndex: 4, master: "br0", isSlave: false);
        var bridge = Sample("br0", "br0", "Ethernet", 50_000, 20_000, now,
            systemIndex: 5, linkKind: "bridge");
        var wg0 = Sample("wg0", "wg0", "Tunnel", 10_000, 5_000, now, linkKind: "wireguard");
        var ts0 = Sample("tailscale0", "tailscale0", "Ethernet", 8_000, 4_000, now, linkKind: "tun");

        var policy = NetworkInterfaceClassifier.ApplyBoundaryPolicy([eth0, srIovSlave, bridgedNic, bridge, wg0, ts0]);

        // eth0 and bridgedNic remain counted; srIovSlave is excluded to avoid SR-IOV double counting.
        Assert.Contains(policy.CountedPhysical, s => s.Snapshot.Name == "eth0");
        Assert.Contains(policy.CountedPhysical, s => s.Snapshot.Name == "enp4s0");
        Assert.DoesNotContain(policy.CountedPhysical, s => s.Snapshot.Name == "enP61083s1");
        Assert.Contains(policy.ExcludedVirtual, s => s.Snapshot.Name == "enP61083s1");
        Assert.Contains(policy.ExcludedVirtual, s => s.Snapshot.Name == "br0");
        Assert.Equal(2, policy.ExcludedVpnTunnels.Count);
        Assert.Contains(policy.Limitations, l => l.Contains("SR-IOV", StringComparison.Ordinal));
        Assert.Contains(policy.Limitations, l => l.Contains("Multiple simultaneous VPN", StringComparison.Ordinal));

        // Sample-aware primary selection picks physical master eth0, while explicit preference still allows enP61083s1.
        Assert.Equal("eth0", NetworkInterfaceSelector.SelectPrimary([eth0, srIovSlave])?.Snapshot.Name);
        Assert.Equal("enP61083s1", NetworkInterfaceSelector.SelectPrimary([eth0, srIovSlave], "enP61083s1")?.Snapshot.Name);
    }

    [Fact]
    public void LinuxNetlinkParserReadsIffSlaveFlagAndMacOsHandlesMultiTerabyteCounters()
    {
        var attrs = new List<byte>();
        AppendAttr(attrs, LinuxNetlinkParser.IflaIfName, Encoding.UTF8.GetBytes("enP61083s1\0"));
        var master = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(master, 2);
        AppendAttr(attrs, LinuxNetlinkParser.IflaMaster, master);
        var stats64 = new byte[200];
        BinaryPrimitives.WriteUInt64LittleEndian(stats64.AsSpan(16, 8), 121_281_713UL);
        BinaryPrimitives.WriteUInt64LittleEndian(stats64.AsSpan(24, 8), 1_293_014UL);
        AppendAttr(attrs, LinuxNetlinkParser.IflaStats64, stats64);

        var len = 32 + attrs.Count;
        var msg = new byte[len];
        BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(0, 4), (uint)len);
        BinaryPrimitives.WriteUInt16LittleEndian(msg.AsSpan(4, 2), LinuxNetlinkParser.RtmNewLink);
        BinaryPrimitives.WriteUInt16LittleEndian(msg.AsSpan(18, 2), LinuxNetlinkParser.ArphrdEther);
        BinaryPrimitives.WriteInt32LittleEndian(msg.AsSpan(20, 4), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(24, 4), LinuxNetlinkParser.IffUp | LinuxNetlinkParser.IffSlave | LinuxNetlinkParser.IffLowerUp);
        attrs.CopyTo(msg, 32);

        var parsed = Assert.Single(LinuxNetlinkParser.ParseMessages(msg, out _, out var sawError, out _));
        Assert.False(sawError);
        Assert.True(parsed.IsSlave);
        Assert.Equal(2, parsed.MasterIndex);

        // Simulated >1 TiB macOS if_data64 counters (no 4 GiB truncation).
        const ulong rxTiB = 1_099_511_627_776UL + 500_000UL;
        const ulong txGiB = 12_884_901_888UL;
        var buf = new byte[MacOsMibParser.IfMibData64Size];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), 0x41);
        buf[MacOsMibParser.IfMibHeaderSize] = 6;
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(MacOsMibParser.IfMibHeaderSize + 64, 8), rxTiB);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(MacOsMibParser.IfMibHeaderSize + 72, 8), txGiB);

        Assert.True(MacOsMibParser.TryParseIfMibData(buf, out var macStats));
        Assert.Equal(NetworkCounterWidth.Bits64, macStats.Width);
        Assert.Equal(rxTiB, macStats.RxBytes);
        Assert.Equal(txGiB, macStats.TxBytes);
    }

    [Fact]
    public void CollectRebaselinesOnIdentityTypeChangeAndNegativeCounters()
    {
        using var db = new TestDatabase();
        using var store = new TrafficStore(db.Path);

        store.Collect([new("if1", "if1", "NIC", "Ethernet", "Up", 1_000_000_000, 10_000, 5_000, BaseTime)]);
        // Type switches to Tunnel under same ID (OS ID reuse).
        var changed = store.Collect([new("if1", "if1", "WG", "Tunnel", "Up", 1_000_000_000, 20_000, 6_000, BaseTime.AddMinutes(1))]);
        Assert.Equal(0, changed.BytesReceived);
        Assert.Equal(1, changed.BaselinesCreated);

        // Negative counter reading treated as unavailable gap, never subtracted.
        var neg = store.Collect([new("if1", "if1", "WG", "Tunnel", "Up", 1_000_000_000, -1, 6_500, BaseTime.AddMinutes(2))]);
        Assert.Equal(0, neg.BytesReceived + neg.BytesSent);

        // Recovery on next valid sample.
        store.Collect([new("if1", "if1", "WG", "Tunnel", "Up", 1_000_000_000, 100, 7_000, BaseTime.AddMinutes(3))]);
        var measured = store.Collect([new("if1", "if1", "WG", "Tunnel", "Up", 1_000_000_000, 300, 7_200, BaseTime.AddMinutes(4))]);
        Assert.Equal(200, measured.BytesReceived);
        Assert.Equal(200, measured.BytesSent);

        var gaps = store.ReadUnmeasuredPeriods(BaseTime, BaseTime.AddMinutes(5));
        Assert.Contains(gaps, g => g.Reason == "interface_identity_changed");
        Assert.Contains(gaps, g => g.Reason == "counter_unavailable");
    }

    private static NetworkInterfaceSnapshot Snap(string id, long rx, long tx, int minute) =>
        new(id, id, id, "Ethernet", "Up", 1_000_000_000, rx, tx, BaseTime.AddMinutes(minute));

    private static NetworkInterfaceSample Sample(
        string id, string name, string type, long rx, long tx, DateTimeOffset at,
        int? systemIndex = null, string? linkKind = null, string? master = null, bool isSlave = false) =>
        new(new NetworkInterfaceSnapshot(id, name, name, type, "Up", 1_000_000_000, rx, tx, at),
            NetworkCounterWidth.Bits64, NetworkCounterReliability.Exact, true, "test",
            SystemIndex: systemIndex, LinkKind: linkKind, MasterInterfaceName: master, IsSlave: isSlave);

    private static void AppendAttr(List<byte> target, ushort type, byte[] value)
    {
        var len = 4 + value.Length;
        var paddedLen = (len + 3) & ~3;
        var header = new byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0, 2), (ushort)len);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(2, 2), type);
        target.AddRange(header);
        target.AddRange(value);
        for (var i = len; i < paddedLen; i++) target.Add(0);
    }

    private static void SeedLegacyV6Database(
        string path, int activeMinutes, int idleMinutes, bool includeGapMinute, bool includeArchive, bool useWal)
    {
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE adapter_state (
                interface_id TEXT PRIMARY KEY, name TEXT NOT NULL, description TEXT NOT NULL,
                type TEXT NOT NULL, last_received INTEGER NOT NULL, last_sent INTEGER NOT NULL,
                last_seen_utc TEXT NOT NULL, last_observed_active INTEGER NOT NULL DEFAULT 1);
            CREATE TABLE traffic_minute (
                interface_id TEXT NOT NULL, minute_utc TEXT NOT NULL, bytes_received INTEGER NOT NULL,
                bytes_sent INTEGER NOT NULL, interval_seconds REAL NOT NULL DEFAULT 60,
                peak_bytes_per_second REAL NOT NULL DEFAULT 0, longest_interval_seconds REAL NOT NULL DEFAULT 60,
                PRIMARY KEY (interface_id, minute_utc), FOREIGN KEY (interface_id) REFERENCES adapter_state(interface_id));
            CREATE INDEX ix_traffic_minute_time ON traffic_minute(minute_utc);
            CREATE TABLE traffic_archive_day (
                interface_id TEXT NOT NULL, day_utc TEXT NOT NULL, bytes_received INTEGER NOT NULL,
                bytes_sent INTEGER NOT NULL, interval_seconds REAL NOT NULL, peak_bytes_per_second REAL NOT NULL,
                longest_interval_seconds REAL NOT NULL, PRIMARY KEY (interface_id, day_utc));
            CREATE TABLE application_traffic_hour (
                process_name TEXT NOT NULL, hour_utc TEXT NOT NULL, bytes_received INTEGER NOT NULL,
                bytes_sent INTEGER NOT NULL, PRIMARY KEY(process_name, hour_utc));
            CREATE TABLE collection_state (
                id INTEGER PRIMARY KEY CHECK (id = 1), tracking_started_utc TEXT NOT NULL,
                last_success_utc TEXT NOT NULL, raw_history_from_utc TEXT NOT NULL);
            CREATE TABLE collection_sample (
                id INTEGER PRIMARY KEY, captured_utc TEXT NOT NULL, measured_intervals INTEGER NOT NULL,
                zero_intervals INTEGER NOT NULL, no_active_interfaces INTEGER NOT NULL);
            CREATE INDEX ix_collection_sample_time ON collection_sample(captured_utc);
            CREATE TABLE collection_gap (
                id INTEGER PRIMARY KEY, start_utc TEXT NOT NULL, end_utc TEXT, reason TEXT NOT NULL,
                interface_id TEXT, interface_name TEXT);
            CREATE TABLE collection_archive_day (
                day_utc TEXT PRIMARY KEY, observations INTEGER NOT NULL, measured_intervals INTEGER NOT NULL,
                zero_intervals INTEGER NOT NULL, no_active_observations INTEGER NOT NULL);
            PRAGMA application_id = 1330398279;
            PRAGMA user_version = 6;
            """;
        cmd.ExecuteNonQuery();

        if (useWal)
        {
            cmd.CommandText = "PRAGMA journal_mode = WAL; PRAGMA wal_autocheckpoint = 0;";
            cmd.ExecuteNonQuery();
        }

        using var tx = conn.BeginTransaction();
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        var seen = BaseTime.AddMinutes(Math.Max(activeMinutes, idleMinutes)).ToString("O", CultureInfo.InvariantCulture);
        ins.CommandText = $"INSERT INTO adapter_state VALUES ('eth0','eth0','Ethernet','Ethernet',10000,5000,'{seen}',1);" +
                          $"INSERT INTO adapter_state VALUES ('idle0','idle0','Idle','Ethernet',0,0,'{seen}',1);";
        ins.ExecuteNonQuery();

        for (var m = 1; m <= activeMinutes; m++)
        {
            ins.CommandText = "INSERT INTO traffic_minute VALUES ('eth0',$t,1000,500,60,25,60);";
            ins.Parameters.Clear();
            ins.Parameters.AddWithValue("$t", BaseTime.AddMinutes(m).ToString("O", CultureInfo.InvariantCulture));
            ins.ExecuteNonQuery();
        }
        for (var m = 1; m <= idleMinutes; m++)
        {
            ins.CommandText = "INSERT INTO traffic_minute VALUES ('idle0',$t,0,0,60,0,60);";
            ins.Parameters.Clear();
            ins.Parameters.AddWithValue("$t", BaseTime.AddMinutes(m).ToString("O", CultureInfo.InvariantCulture));
            ins.ExecuteNonQuery();
        }
        if (includeGapMinute)
        {
            ins.CommandText = "INSERT INTO traffic_minute VALUES ('idle0',$t,0,0,600,0,600);";
            ins.Parameters.Clear();
            ins.Parameters.AddWithValue("$t", BaseTime.AddMinutes(idleMinutes + 10).ToString("O", CultureInfo.InvariantCulture));
            ins.ExecuteNonQuery();
        }
        if (includeArchive)
        {
            ins.CommandText = "INSERT INTO traffic_archive_day VALUES ('eth0',$d,50000,20000,86400,100,60);";
            ins.Parameters.Clear();
            ins.Parameters.AddWithValue("$d", BaseTime.AddDays(-1).ToString("O", CultureInfo.InvariantCulture));
            ins.ExecuteNonQuery();
        }
        ins.CommandText = "INSERT INTO collection_sample(captured_utc,measured_intervals,zero_intervals,no_active_interfaces) VALUES ($t,2,1,0);";
        ins.Parameters.Clear();
        ins.Parameters.AddWithValue("$t", BaseTime.AddMinutes(1).ToString("O", CultureInfo.InvariantCulture));
        ins.ExecuteNonQuery();

        ins.CommandText = "INSERT INTO collection_state VALUES (1,$s,$l,$s);";
        ins.Parameters.Clear();
        ins.Parameters.AddWithValue("$s", BaseTime.ToString("O", CultureInfo.InvariantCulture));
        ins.Parameters.AddWithValue("$l", seen);
        ins.ExecuteNonQuery();
        tx.Commit();
    }

    private sealed class TestDatabase : IDisposable
    {
        private readonly string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"octetledger-v014-{Guid.NewGuid():N}");
        public string Path => System.IO.Path.Combine(dir, "test.db");
        public TestDatabase() => Directory.CreateDirectory(dir);
        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
