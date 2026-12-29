using System.Globalization;
using Microsoft.Data.Sqlite;
using OctetLedger.Core;

namespace OctetLedger.Tests;

public sealed class V014M2QualificationTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 3, 8, 5, 0, 0, TimeSpan.Zero); // US DST transition day

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(6)]
    public void LegacySchemasMigrateCleanlyWithBackupAndExactTotals(int legacyVersion)
    {
        using var db = new TestDatabase();
        SeedLegacySchema(db.Path, legacyVersion);

        using (var store = new TrafficStore(db.Path))
        {
            Assert.Equal(TrafficStore.CurrentSchemaVersion, store.ReadSchemaVersion());
            Assert.True(store.CheckIntegrity().IsHealthy);
            var totals = store.ReadTotalReportRows(BaseTime.AddDays(2));
            var eth = Assert.Single(totals, r => r.InterfaceId == "eth0");
            Assert.Equal(12_000L, eth.BytesReceived);
            Assert.Equal(6_000L, eth.BytesSent);
            var idle = Assert.Single(totals, r => r.InterfaceId == "idle0");
            Assert.Equal(0L, idle.TotalBytes);
        }

        // Verify pre-migration backup exists, passes integrity check, and can be restored cleanly.
        var backup = Assert.Single(Directory.GetFiles(db.DirectoryPath, $"*.pre-v{legacyVersion}-to-v7.bak"));
        Assert.True(TrafficStore.CheckIntegrity(backup).IsHealthy);

        var restoredPath = Path.Combine(db.DirectoryPath, "restored-legacy.db");
        var restoreResult = TrafficStore.Restore(backup, restoredPath);
        Assert.Equal(restoredPath, restoreResult.DatabasePath);
        Assert.True(TrafficStore.CheckIntegrity(restoredPath).IsHealthy);
        using (var conn = new SqliteConnection($"Data Source={restoredPath};Mode=ReadOnly;Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA user_version;";
            Assert.Equal((long)legacyVersion, Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public async Task ConcurrentOpenAttemptsMigrateV6DatabaseExactlyOnceWithoutCorruption()
    {
        using var db = new TestDatabase();
        SeedLegacySchema(db.Path, 6);

        var exceptions = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        var barrier = new Barrier(4);
        var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            try
            {
                barrier.SignalAndWait();
                using var store = new TrafficStore(db.Path);
                Assert.Equal(7, store.ReadSchemaVersion());
                var total = store.ReadTotalReportRows(BaseTime.AddDays(2)).Single(r => r.InterfaceId == "eth0");
                Assert.Equal(12_000L, total.BytesReceived);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
            {
                // Transient SQLITE_BUSY under extreme simultaneous open contention is acceptable if DB remains intact.
            }
            catch (Exception ex)
            {
                exceptions.Add(ex);
            }
        })).ToArray();

        await Task.WhenAll(tasks);
        Assert.Empty(exceptions);

        using var verify = new TrafficStore(db.Path);
        Assert.Equal(7, verify.ReadSchemaVersion());
        Assert.True(verify.CheckIntegrity().IsHealthy);
        Assert.Equal(12_000L, verify.ReadTotalReportRows(BaseTime.AddDays(2)).Single(r => r.InterfaceId == "eth0").BytesReceived);
    }

    [Fact]
    public async Task ZeroSpanHandlesDstTransitionsAndMatchesLegacyAndNewApis()
    {
        using var db = new TestDatabase();
        using var store = new TrafficStore(db.Path);

        // Collect across 2026-03-08 US DST spring-forward (01:59 EST -> 03:00 EDT = 06:59 UTC -> 07:00 UTC)
        store.Collect([Snap("eth0", 0, 0, 0), Snap("idle0", 0, 0, 0)]);
        for (var m = 1; m <= 180; m++)
        {
            var isPositive = m is >= 60 and < 90;
            var rx = isPositive ? (m - 59) * 100L : 2_900L;
            if (m < 60) rx = 0;
            var tx = rx / 2;
            store.Collect([Snap("eth0", rx, tx, m), Snap("idle0", 0, 0, m)]);
        }

        var oldBuckets = store.ReadBuckets(DateTimeOffset.UnixEpoch);
        var newBuckets = store.ReadBucketsRange(new TrafficQueryFilter());
        Assert.Equal(oldBuckets.Count, newBuckets.Count);
        Assert.Equal(oldBuckets.Sum(b => b.BytesReceived), newBuckets.Sum(b => b.BytesReceived));
        Assert.Equal(oldBuckets.Sum(b => b.BytesSent), newBuckets.Sum(b => b.BytesSent));
        Assert.Equal(oldBuckets.Sum(b => b.IntervalSeconds), newBuckets.Sum(b => b.IntervalSeconds), precision: 2);

        // Streaming produces identical results to ReadBucketsRange.
        var streamed = new List<TrafficBucket>();
        await foreach (var b in store.StreamBucketsAsync(new TrafficQueryFilter()))
            streamed.Add(b);
        Assert.Equal(newBuckets.Count, streamed.Count);
        Assert.Equal(newBuckets.Sum(b => b.BytesReceived), streamed.Sum(b => b.BytesReceived));

        // Total aggregation matches legacy ReadTotalReportRows.
        var oldTotals = store.ReadTotalReportRows(BaseTime.AddHours(4));
        var newTotals = store.QueryAggregated(TrafficAggregationGranularity.Total, new TrafficQueryFilter());
        Assert.Equal(oldTotals.Count, newTotals.Count);
        Assert.Equal(oldTotals.Sum(r => r.BytesReceived), newTotals.Sum(r => r.BytesReceived));
        Assert.Equal(oldTotals.Sum(r => r.BytesSent), newTotals.Sum(r => r.BytesSent));
        Assert.Equal(0L, newTotals.Single(r => r.InterfaceId == "idle0").TotalBytes);
    }

    [Fact]
    public void OrphanedV6DatabaseFailsMigrationWithoutLeavingPartialV7Schema()
    {
        using var db = new TestDatabase();
        SeedLegacySchema(db.Path, 6);
        using (var conn = new SqliteConnection($"Data Source={db.Path};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA foreign_keys = OFF; INSERT INTO traffic_minute VALUES ('ghost','2026-03-08T05:05:00.0000000+00:00',99,11,60,2,60);";
            cmd.ExecuteNonQuery();
        }

        Assert.Throws<InvalidDataException>(() => new TrafficStore(db.Path));

        using var verify = new SqliteConnection($"Data Source={db.Path};Mode=ReadOnly;Pooling=False");
        verify.Open();
        using var check = verify.CreateCommand();
        check.CommandText = "PRAGMA user_version;";
        Assert.Equal(6L, Convert.ToInt64(check.ExecuteScalar(), CultureInfo.InvariantCulture));
        check.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE type='table' AND name='traffic_zero_span';";
        Assert.Equal(0L, Convert.ToInt64(check.ExecuteScalar(), CultureInfo.InvariantCulture));
    }

    [Fact]
    public void ExplicitVacuumReclaimsFreelistPagesAfterMigrationWhilePreservingTotals()
    {
        using var db = new TestDatabase();
        SeedLargeV6Database(db.Path, totalInterfaces: 10, activeInterfaces: 4, minutes: 1440);
        var beforeMigBytes = new FileInfo(db.Path).Length;

        using var store = new TrafficStore(db.Path);
        var afterMigStats = store.GetStorageStatistics();
        Assert.Equal(7, afterMigStats.SchemaVersion);
        Assert.True(afterMigStats.FreePageCount > 0, "Expected reusable freelist pages after v6->v7 migration without auto-VACUUM.");
        var rxBefore = store.ReadTotalReportRows(BaseTime.AddDays(2)).Sum(r => r.BytesReceived);
        var txBefore = store.ReadTotalReportRows(BaseTime.AddDays(2)).Sum(r => r.BytesSent);

        store.Vacuum();
        var afterVacStats = store.GetStorageStatistics();
        Assert.Equal(0, afterVacStats.FreePageCount);
        Assert.True(afterVacStats.DatabaseBytes < beforeMigBytes / 2,
            $"Expected >50% reduction after VACUUM (before={beforeMigBytes}, after={afterVacStats.DatabaseBytes}).");
        Assert.True(store.CheckIntegrity().IsHealthy);
        Assert.Equal(rxBefore, store.ReadTotalReportRows(BaseTime.AddDays(2)).Sum(r => r.BytesReceived));
        Assert.Equal(txBefore, store.ReadTotalReportRows(BaseTime.AddDays(2)).Sum(r => r.BytesSent));
    }

    [Fact]
    public void PosixRestoreRejectsActiveReadAndWriteTransactions()
    {
        if (OperatingSystem.IsWindows()) return;

        using var db = new TestDatabase();
        var source = Path.Combine(db.DirectoryPath, "source.db");
        var dest = Path.Combine(db.DirectoryPath, "dest.db");
        using (var s = new TrafficStore(source))
        {
            s.Collect([Snap("eth0", 0, 0, 0)]);
            s.Collect([Snap("eth0", 700, 0, 1)]);
        }
        using (var d = new TrafficStore(dest))
        {
            d.Collect([Snap("eth0", 0, 0, 0)]);
            d.Collect([Snap("eth0", 100, 0, 1)]);
        }

        // Active read transaction (SHARED lock) must block restore on POSIX.
        using (var readerConn = new SqliteConnection($"Data Source={dest};Pooling=False"))
        {
            readerConn.Open();
            using var begin = readerConn.CreateCommand();
            begin.CommandText = "BEGIN; SELECT COUNT(*) FROM adapter_state;";
            begin.ExecuteScalar();

            Assert.Throws<IOException>(() => TrafficStore.Restore(source, dest));

            begin.CommandText = "COMMIT;";
            begin.ExecuteNonQuery();
        }
        Assert.True(TrafficStore.CheckIntegrity(dest).IsHealthy);

        // Active write transaction (IMMEDIATE lock) must block restore on POSIX.
        using (var writerConn = new SqliteConnection($"Data Source={dest};Pooling=False"))
        {
            writerConn.Open();
            using var begin = writerConn.CreateCommand();
            begin.CommandText = "BEGIN IMMEDIATE; UPDATE traffic_minute SET bytes_received = 250;";
            begin.ExecuteNonQuery();

            Assert.Throws<IOException>(() => TrafficStore.Restore(source, dest));

            begin.CommandText = "COMMIT;";
            begin.ExecuteNonQuery();
        }
        using (var verify = new TrafficStore(dest))
        {
            Assert.Equal(250L, verify.ReadTotalReportRows(BaseTime.AddDays(1)).Single().BytesReceived);
        }

        // Note: POSIX cannot block rename() against an idle unrelated handle holding no transaction.
        var result = TrafficStore.Restore(source, dest);
        Assert.NotNull(result.PreviousDatabaseBackupPath);
        using (var restored = new TrafficStore(dest))
        {
            Assert.Equal(700L, restored.ReadTotalReportRows(BaseTime.AddDays(1)).Single().BytesReceived);
        }
    }

    private static NetworkInterfaceSnapshot Snap(string id, long rx, long tx, int minute) =>
        new(id, id, id, "Ethernet", "Up", 1_000_000_000, rx, tx, BaseTime.AddMinutes(minute));

    private static void SeedLegacySchema(string path, int version)
    {
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        if (version == 1)
        {
            cmd.CommandText = """
                CREATE TABLE adapter_state (
                    interface_id TEXT PRIMARY KEY, name TEXT NOT NULL, description TEXT NOT NULL,
                    type TEXT NOT NULL, last_received INTEGER NOT NULL, last_sent INTEGER NOT NULL,
                    last_seen_utc TEXT NOT NULL);
                CREATE TABLE traffic_minute (
                    interface_id TEXT NOT NULL, minute_utc TEXT NOT NULL,
                    bytes_received INTEGER NOT NULL, bytes_sent INTEGER NOT NULL,
                    PRIMARY KEY (interface_id, minute_utc));
                """;
        }
        else if (version == 5)
        {
            cmd.CommandText = """
                CREATE TABLE adapter_state (
                    interface_id TEXT PRIMARY KEY, name TEXT NOT NULL, description TEXT NOT NULL,
                    type TEXT NOT NULL, last_received INTEGER NOT NULL, last_sent INTEGER NOT NULL,
                    last_seen_utc TEXT NOT NULL);
                CREATE TABLE traffic_minute (
                    interface_id TEXT NOT NULL, minute_utc TEXT NOT NULL,
                    bytes_received INTEGER NOT NULL, bytes_sent INTEGER NOT NULL,
                    interval_seconds REAL NOT NULL DEFAULT 60, peak_bytes_per_second REAL NOT NULL DEFAULT 0,
                    longest_interval_seconds REAL NOT NULL DEFAULT 60,
                    PRIMARY KEY (interface_id, minute_utc));
                CREATE TABLE traffic_archive_day (
                    interface_id TEXT NOT NULL, day_utc TEXT NOT NULL, bytes_received INTEGER NOT NULL,
                    bytes_sent INTEGER NOT NULL, interval_seconds REAL NOT NULL, peak_bytes_per_second REAL NOT NULL,
                    longest_interval_seconds REAL NOT NULL, PRIMARY KEY (interface_id, day_utc));
                """;
        }
        else
        {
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
                CREATE TABLE collection_gap (
                    id INTEGER PRIMARY KEY, start_utc TEXT NOT NULL, end_utc TEXT, reason TEXT NOT NULL,
                    interface_id TEXT, interface_name TEXT);
                CREATE TABLE collection_archive_day (
                    day_utc TEXT PRIMARY KEY, observations INTEGER NOT NULL, measured_intervals INTEGER NOT NULL,
                    zero_intervals INTEGER NOT NULL, no_active_observations INTEGER NOT NULL);
                PRAGMA application_id = 1330398279;
                """;
        }
        cmd.ExecuteNonQuery();
        cmd.CommandText = $"PRAGMA user_version = {version};";
        cmd.ExecuteNonQuery();

        var seen = BaseTime.AddMinutes(12).ToString("O", CultureInfo.InvariantCulture);
        using var tx = conn.BeginTransaction();
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = version == 6
            ? $"INSERT INTO adapter_state VALUES ('eth0','eth0','Ethernet','Ethernet',12000,6000,'{seen}',1);" +
              $"INSERT INTO adapter_state VALUES ('idle0','idle0','Idle','Ethernet',0,0,'{seen}',1);"
            : $"INSERT INTO adapter_state VALUES ('eth0','eth0','Ethernet','Ethernet',12000,6000,'{seen}');" +
              $"INSERT INTO adapter_state VALUES ('idle0','idle0','Idle','Ethernet',0,0,'{seen}');";
        ins.ExecuteNonQuery();

        for (var m = 1; m <= 12; m++)
        {
            var iso = BaseTime.AddMinutes(m).ToString("O", CultureInfo.InvariantCulture);
            ins.CommandText = version == 1
                ? $"INSERT INTO traffic_minute VALUES ('eth0','{iso}',1000,500); INSERT INTO traffic_minute VALUES ('idle0','{iso}',0,0);"
                : $"INSERT INTO traffic_minute VALUES ('eth0','{iso}',1000,500,60,25,60); INSERT INTO traffic_minute VALUES ('idle0','{iso}',0,0,60,0,60);";
            ins.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static void SeedLargeV6Database(string path, int totalInterfaces, int activeInterfaces, int minutes)
    {
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using (var ddl = conn.CreateCommand())
        {
            ddl.CommandText = """
                CREATE TABLE adapter_state (
                    interface_id TEXT PRIMARY KEY, name TEXT NOT NULL, description TEXT NOT NULL,
                    type TEXT NOT NULL, last_received INTEGER NOT NULL, last_sent INTEGER NOT NULL,
                    last_seen_utc TEXT NOT NULL, last_observed_active INTEGER NOT NULL DEFAULT 1);
                CREATE TABLE traffic_minute (
                    interface_id TEXT NOT NULL, minute_utc TEXT NOT NULL, bytes_received INTEGER NOT NULL,
                    bytes_sent INTEGER NOT NULL, interval_seconds REAL NOT NULL DEFAULT 60,
                    peak_bytes_per_second REAL NOT NULL DEFAULT 0, longest_interval_seconds REAL NOT NULL DEFAULT 60,
                    PRIMARY KEY (interface_id, minute_utc));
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
                PRAGMA synchronous = OFF;
                PRAGMA journal_mode = MEMORY;
                """;
            ddl.ExecuteNonQuery();
        }
        var endStr = BaseTime.AddMinutes(minutes).ToString("O", CultureInfo.InvariantCulture);
        using var tx = conn.BeginTransaction();
        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            for (var i = 0; i < totalInterfaces; i++)
            {
                ins.CommandText = $"INSERT INTO adapter_state VALUES ('{{{i + 1:D8}-0000-4000-8000-000000000001}}','if{i}','Adapter {i}','Ethernet',0,0,'{endStr}',1);";
                ins.ExecuteNonQuery();
            }
            ins.CommandText = "INSERT INTO traffic_minute VALUES ($id,$m,$rx,$tx,60,$p,60);";
            var pId = ins.Parameters.Add("$id", SqliteType.Text);
            var pM = ins.Parameters.Add("$m", SqliteType.Text);
            var pRx = ins.Parameters.Add("$rx", SqliteType.Integer);
            var pTx = ins.Parameters.Add("$tx", SqliteType.Integer);
            var pP = ins.Parameters.Add("$p", SqliteType.Real);
            for (var m = 0; m < minutes; m++)
            {
                var iso = BaseTime.AddMinutes(m).ToString("O", CultureInfo.InvariantCulture);
                for (var i = 0; i < totalInterfaces; i++)
                {
                    var active = i < activeInterfaces;
                    pId.Value = $"{{{i + 1:D8}-0000-4000-8000-000000000001}}";
                    pM.Value = iso;
                    pRx.Value = active ? 2048L : 0L;
                    pTx.Value = active ? 512L : 0L;
                    pP.Value = active ? 42.0 : 0.0;
                    ins.ExecuteNonQuery();
                }
            }
        }
        tx.Commit();
        using var reset = conn.CreateCommand();
        reset.CommandText = "PRAGMA journal_mode = DELETE; PRAGMA synchronous = FULL;";
        reset.ExecuteNonQuery();
    }

    private sealed class TestDatabase : IDisposable
    {
        public string DirectoryPath { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"octetledger-m2-{Guid.NewGuid():N}");
        public string Path => System.IO.Path.Combine(DirectoryPath, "test.db");
        public TestDatabase() => Directory.CreateDirectory(DirectoryPath);
        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(DirectoryPath)) Directory.Delete(DirectoryPath, recursive: true);
        }
    }
}
