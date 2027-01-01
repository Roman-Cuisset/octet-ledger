using System.Globalization;
using Microsoft.Data.Sqlite;

namespace OctetLedger.Core;

internal static class TrafficDatabaseSchema
{
    internal const int CurrentVersion = 7;
    private const int ApplicationId = 0x4F4C4447; // OLDG
    private const long MinMigrationFreeBytes = 1_048_576; // 1 MiB floor

    // Internal test hooks for verifying insufficient disk space and mid-migration rollback safety.
    internal static Func<string, long>? FreeDiskSpaceProvider { get; set; }
    internal static Action? MigrationFaultHook { get; set; }

    private static readonly string[] KnownTables =
    [
        "adapter_state",
        "application_traffic_hour",
        "traffic_archive_day",
        "traffic_minute",
        "traffic_zero_span",
        "collection_state",
        "collection_sample",
        "collection_gap",
        "collection_archive_day"
    ];

    private static readonly (string Name, string[] Columns, string[] PrimaryKey)[] RequiredV7Schema =
    [
        ("adapter_state", ["interface_id", "adapter_key", "name", "description", "type", "last_received", "last_sent", "last_seen_utc", "last_observed_active"], ["interface_id"]),
        ("traffic_minute", ["adapter_key", "minute_epoch", "bytes_received", "bytes_sent", "interval_seconds", "peak_bytes_per_second", "longest_interval_seconds"], ["adapter_key", "minute_epoch"]),
        ("traffic_zero_span", ["adapter_key", "start_minute_epoch", "end_minute_epoch", "interval_count", "total_interval_seconds", "longest_interval_seconds"], ["adapter_key", "start_minute_epoch"]),
        ("traffic_archive_day", ["adapter_key", "day_epoch", "bytes_received", "bytes_sent", "interval_seconds", "peak_bytes_per_second", "longest_interval_seconds"], ["adapter_key", "day_epoch"]),
        ("application_traffic_hour", ["process_name", "hour_utc", "bytes_received", "bytes_sent"], ["process_name", "hour_utc"]),
        ("collection_state", ["id", "tracking_started_utc", "last_success_utc", "raw_history_from_utc"], ["id"]),
        ("collection_sample", ["id", "captured_epoch_ms", "measured_intervals", "zero_intervals", "no_active_interfaces"], ["id"]),
        ("collection_gap", ["id", "start_utc", "end_utc", "reason", "interface_id", "interface_name"], ["id"]),
        ("collection_archive_day", ["day_utc", "observations", "measured_intervals", "zero_intervals", "no_active_observations"], ["day_utc"])
    ];

    private static readonly (string Name, string[] Columns, string[] PrimaryKey)[] RequiredLegacySchema =
    [
        ("adapter_state", ["interface_id", "name", "description", "type", "last_received", "last_sent", "last_seen_utc"], ["interface_id"]),
        ("traffic_minute", ["interface_id", "minute_utc", "bytes_received", "bytes_sent"], ["interface_id", "minute_utc"]),
        ("traffic_archive_day", ["interface_id", "day_utc", "bytes_received", "bytes_sent", "interval_seconds", "peak_bytes_per_second", "longest_interval_seconds"], ["interface_id", "day_utc"]),
        ("application_traffic_hour", ["process_name", "hour_utc", "bytes_received", "bytes_sent"], ["process_name", "hour_utc"]),
        ("collection_state", ["id", "tracking_started_utc", "last_success_utc", "raw_history_from_utc"], ["id"]),
        ("collection_sample", ["id", "captured_utc", "measured_intervals", "zero_intervals", "no_active_interfaces"], ["id"]),
        ("collection_gap", ["id", "start_utc", "end_utc", "reason", "interface_id", "interface_name"], ["id"]),
        ("collection_archive_day", ["day_utc", "observations", "measured_intervals", "zero_intervals", "no_active_observations"], ["day_utc"])
    ];

    private static readonly string[] MinuteStatisticsColumns =
        ["interval_seconds", "peak_bytes_per_second", "longest_interval_seconds"];

    private const string V7SchemaDdl = """
        CREATE TABLE IF NOT EXISTS adapter_state (
            interface_id TEXT PRIMARY KEY,
            adapter_key INTEGER NOT NULL UNIQUE,
            name TEXT NOT NULL,
            description TEXT NOT NULL,
            type TEXT NOT NULL,
            last_received INTEGER NOT NULL,
            last_sent INTEGER NOT NULL,
            last_seen_utc TEXT NOT NULL,
            last_observed_active INTEGER NOT NULL DEFAULT 0
        );

        CREATE TABLE IF NOT EXISTS traffic_minute (
            adapter_key INTEGER NOT NULL,
            minute_epoch INTEGER NOT NULL,
            bytes_received INTEGER NOT NULL,
            bytes_sent INTEGER NOT NULL,
            interval_seconds REAL NOT NULL,
            peak_bytes_per_second REAL NOT NULL,
            longest_interval_seconds REAL NOT NULL,
            PRIMARY KEY (adapter_key, minute_epoch),
            FOREIGN KEY (adapter_key) REFERENCES adapter_state(adapter_key)
        ) WITHOUT ROWID;

        CREATE INDEX IF NOT EXISTS ix_traffic_minute_time
            ON traffic_minute(minute_epoch);

        CREATE TABLE IF NOT EXISTS traffic_zero_span (
            adapter_key INTEGER NOT NULL,
            start_minute_epoch INTEGER NOT NULL,
            end_minute_epoch INTEGER NOT NULL,
            interval_count INTEGER NOT NULL,
            total_interval_seconds REAL NOT NULL,
            longest_interval_seconds REAL NOT NULL,
            PRIMARY KEY (adapter_key, start_minute_epoch),
            FOREIGN KEY (adapter_key) REFERENCES adapter_state(adapter_key)
        ) WITHOUT ROWID;

        CREATE INDEX IF NOT EXISTS ix_traffic_zero_span_end
            ON traffic_zero_span(end_minute_epoch);

        CREATE TABLE IF NOT EXISTS traffic_archive_day (
            adapter_key INTEGER NOT NULL,
            day_epoch INTEGER NOT NULL,
            bytes_received INTEGER NOT NULL,
            bytes_sent INTEGER NOT NULL,
            interval_seconds REAL NOT NULL,
            peak_bytes_per_second REAL NOT NULL,
            longest_interval_seconds REAL NOT NULL,
            PRIMARY KEY (adapter_key, day_epoch),
            FOREIGN KEY (adapter_key) REFERENCES adapter_state(adapter_key)
        ) WITHOUT ROWID;

        CREATE INDEX IF NOT EXISTS ix_traffic_archive_day_time
            ON traffic_archive_day(day_epoch);

        CREATE TABLE IF NOT EXISTS application_traffic_hour (
            process_name TEXT NOT NULL,
            hour_utc TEXT NOT NULL,
            bytes_received INTEGER NOT NULL,
            bytes_sent INTEGER NOT NULL,
            PRIMARY KEY(process_name, hour_utc)
        );

        CREATE INDEX IF NOT EXISTS ix_application_traffic_hour_time
            ON application_traffic_hour(hour_utc);

        CREATE TABLE IF NOT EXISTS collection_state (
            id INTEGER PRIMARY KEY CHECK (id = 1),
            tracking_started_utc TEXT NOT NULL,
            last_success_utc TEXT NOT NULL,
            raw_history_from_utc TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS collection_sample (
            id INTEGER PRIMARY KEY,
            captured_epoch_ms INTEGER NOT NULL,
            measured_intervals INTEGER NOT NULL,
            zero_intervals INTEGER NOT NULL,
            no_active_interfaces INTEGER NOT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_collection_sample_time
            ON collection_sample(captured_epoch_ms);

        CREATE TABLE IF NOT EXISTS collection_gap (
            id INTEGER PRIMARY KEY,
            start_utc TEXT NOT NULL,
            end_utc TEXT,
            reason TEXT NOT NULL,
            interface_id TEXT,
            interface_name TEXT
        );

        CREATE INDEX IF NOT EXISTS ix_collection_gap_time
            ON collection_gap(start_utc, end_utc);

        CREATE TABLE IF NOT EXISTS collection_archive_day (
            day_utc TEXT PRIMARY KEY,
            observations INTEGER NOT NULL,
            measured_intervals INTEGER NOT NULL,
            zero_intervals INTEGER NOT NULL,
            no_active_observations INTEGER NOT NULL
        );
        """;

    internal static bool IsMergeableZeroInterval(double intervalSeconds, double longestIntervalSeconds) =>
        intervalSeconds >= 55.0 && intervalSeconds <= 90.0 && longestIntervalSeconds <= 90.0;

    internal static bool CanExtendZeroSpan(
        long spanStartEpoch,
        long spanEndEpoch,
        long spanIntervalCount,
        double spanTotalSeconds,
        double spanLongestSeconds,
        long newMinuteEpoch,
        double newIntervalSeconds,
        double newLongestSeconds)
    {
        if (!IsMergeableZeroInterval(newIntervalSeconds, newLongestSeconds)) return false;
        if (!IsMergeableZeroInterval(spanTotalSeconds / Math.Max(1, spanIntervalCount), spanLongestSeconds)) return false;
        if (spanStartEpoch / 3600 != newMinuteEpoch / 3600) return false;
        return spanEndEpoch + 60 == newMinuteEpoch;
    }

    internal static void Initialize(SqliteConnection connection)
    {
        using (var pragmas = connection.CreateCommand())
        {
            pragmas.CommandText = """
                PRAGMA synchronous = FULL;
                PRAGMA busy_timeout = 5000;
                PRAGMA foreign_keys = ON;
                """;
            pragmas.ExecuteNonQuery();
        }

        int version;
        int applicationId;
        HashSet<string> tables;

        using (var probeTx = connection.BeginTransaction())
        {
            version = ReadPragma(connection, probeTx, "user_version");
            applicationId = ReadPragma(connection, probeTx, "application_id");
            if (version > CurrentVersion)
                throw new InvalidDataException($"Database schema version {version} is newer than this OctetLedger version supports ({CurrentVersion}).");
            if (applicationId != 0 && applicationId != ApplicationId)
                throw new InvalidDataException("The database belongs to another application.");

            tables = ReadUserTables(connection, probeTx);
            if (tables.Any(table => !KnownTables.Contains(table, StringComparer.OrdinalIgnoreCase)))
                throw new InvalidDataException("The database contains tables that do not belong to OctetLedger.");

            if (version == CurrentVersion)
            {
                var problem = FindV7SchemaProblem(connection, probeTx, tables);
                if (problem is not null) throw new InvalidDataException(problem);
                Execute(connection, probeTx, $"PRAGMA application_id = {ApplicationId};");
                probeTx.Commit();
                EnsureDeleteJournalMode(connection);
                return;
            }

            if (tables.Count == 0 && version == 0)
            {
                Execute(connection, probeTx, V7SchemaDdl);
                Execute(connection, probeTx, $"PRAGMA application_id = {ApplicationId}; PRAGMA user_version = {CurrentVersion};");
                probeTx.Commit();
                EnsureDeleteJournalMode(connection);
                return;
            }

            // Validate legacy schema (v1..v6) and referential integrity before creating a backup or migrating.
            var legacyProblem = FindLegacySchemaProblem(connection, probeTx, tables, version);
            if (legacyProblem is not null) throw new InvalidDataException(legacyProblem);
            var orphan = FindLegacyOrphanReference(connection, probeTx, tables);
            if (orphan is not null) throw new InvalidDataException(orphan);
            probeTx.Commit();
        }

        MigrateLegacyToV7(connection, version, tables);
        EnsureDeleteJournalMode(connection);
    }

    internal static int ReadVersion(SqliteConnection connection) => ReadPragma(connection, null, "user_version");

    internal static void InitializeEmptyAnalyticsDatabase(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, V7SchemaDdl);
        Execute(connection, transaction, $"PRAGMA application_id = {ApplicationId}; PRAGMA user_version = {CurrentVersion};");
        transaction.Commit();
    }

    internal static void ValidateAnalyticsDatabase(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction(deferred: true);
        if (ReadPragma(connection, transaction, "user_version") != CurrentVersion ||
            ReadPragma(connection, transaction, "application_id") != ApplicationId)
            throw new InvalidDataException($"Analytics requires an OctetLedger OLDG v{CurrentVersion} history.");
        if (FindV7SchemaProblem(connection, transaction, ReadUserTables(connection, transaction)) is { } problem)
            throw new InvalidDataException(problem);
        transaction.Commit();
    }

    internal static IReadOnlyList<string> Validate(SqliteConnection connection)
    {
        var messages = new List<string>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA integrity_check;";
            using var reader = command.ExecuteReader();
            while (reader.Read()) messages.Add(reader.GetString(0));
        }
        if (messages.Count != 1 || !string.Equals(messages[0], "ok", StringComparison.OrdinalIgnoreCase))
            return messages;

        var version = ReadPragma(connection, null, "user_version");
        var applicationId = ReadPragma(connection, null, "application_id");
        var tables = ReadUserTables(connection, null);
        if (version > CurrentVersion)
            return [$"Schema version {version} is newer than supported version {CurrentVersion}."];
        if (applicationId != 0 && applicationId != ApplicationId)
            return ["The database belongs to another application."];
        if (tables.Any(table => !KnownTables.Contains(table, StringComparer.OrdinalIgnoreCase)))
            return ["The database contains tables that do not belong to OctetLedger."];

        if (version >= CurrentVersion)
        {
            var problem = FindV7SchemaProblem(connection, null, tables);
            if (problem is not null) return [problem];

            using var fk = connection.CreateCommand();
            fk.CommandText = """
                SELECT adapter_key FROM traffic_minute
                WHERE adapter_key NOT IN (SELECT adapter_key FROM adapter_state)
                UNION ALL
                SELECT adapter_key FROM traffic_zero_span
                WHERE adapter_key NOT IN (SELECT adapter_key FROM adapter_state)
                UNION ALL
                SELECT adapter_key FROM traffic_archive_day
                WHERE adapter_key NOT IN (SELECT adapter_key FROM adapter_state)
                LIMIT 1;
                """;
            if (fk.ExecuteScalar() is not null)
                return ["Traffic references an adapter that is missing from adapter_state."];
            return ["ok"];
        }

        // Validating a legacy v1..v6 database (e.g. backup/restore source verification).
        var legacyProblem = FindLegacySchemaProblem(connection, null, tables, version);
        if (legacyProblem is not null) return [legacyProblem];

        using (var command = connection.CreateCommand())
        {
            command.CommandText = tables.Contains("traffic_archive_day")
                ? """
                    SELECT interface_id FROM traffic_minute
                    WHERE interface_id NOT IN (SELECT interface_id FROM adapter_state)
                    UNION ALL
                    SELECT interface_id FROM traffic_archive_day
                    WHERE interface_id NOT IN (SELECT interface_id FROM adapter_state)
                    LIMIT 1;
                    """
                : """
                    SELECT interface_id FROM traffic_minute
                    WHERE interface_id NOT IN (SELECT interface_id FROM adapter_state)
                    LIMIT 1;
                    """;
            if (command.ExecuteScalar() is not null)
                return ["Traffic references an adapter that is missing from adapter_state."];
        }
        return ["ok"];
    }

    private static void MigrateLegacyToV7(SqliteConnection connection, int fromVersion, HashSet<string> legacyTables)
    {
        if (ReadPragma(connection, null, "user_version") == CurrentVersion)
            return;

        var dbPath = connection.DataSource;
        var isFileBacked = !string.IsNullOrWhiteSpace(dbPath) && !string.Equals(dbPath, ":memory:", StringComparison.OrdinalIgnoreCase);

        if (isFileBacked)
        {
            var fullPath = Path.GetFullPath(dbPath);
            EnsureFreeDiskSpaceForMigration(fullPath);
            CreatePreMigrationBackup(connection, fullPath, fromVersion);
        }

        // SQLite requires foreign_keys=OFF outside the transaction when rebuilding parent tables.
        ExecuteNonTx(connection, "PRAGMA foreign_keys = OFF;");
        try
        {
            using var tx = connection.BeginTransaction(deferred: false);

            // Re-check version inside IMMEDIATE write lock in case another process migrated concurrently.
            var lockedVersion = ReadPragma(connection, tx, "user_version");
            if (lockedVersion == CurrentVersion)
            {
                tx.Commit();
                return;
            }
            if (lockedVersion > CurrentVersion)
                throw new InvalidDataException($"Database schema version {lockedVersion} is newer than this OctetLedger version supports ({CurrentVersion}).");

            var tables = ReadUserTables(connection, tx);
            var orphan = FindLegacyOrphanReference(connection, tx, tables);
            if (orphan is not null) throw new InvalidDataException(orphan);

            // Capture BEFORE aggregates for exact post-migration verification.
            var hasIntervalCol = ColumnExists(connection, tx, "traffic_minute", "interval_seconds");
            var hasPeakCol = ColumnExists(connection, tx, "traffic_minute", "peak_bytes_per_second");
            var hasLongestCol = ColumnExists(connection, tx, "traffic_minute", "longest_interval_seconds");
            var hasArchive = tables.Contains("traffic_archive_day");
            var hasSamples = tables.Contains("collection_sample");
            var hasLastObserved = ColumnExists(connection, tx, "adapter_state", "last_observed_active");

            var beforeStats = ReadLegacyTotals(connection, tx, hasIntervalCol, hasLongestCol, hasArchive);

            // Build adapter_state_v7 with deterministic integer adapter_key.
            Execute(connection, tx, """
                CREATE TABLE adapter_state_v7 (
                    interface_id TEXT PRIMARY KEY,
                    adapter_key INTEGER NOT NULL UNIQUE,
                    name TEXT NOT NULL,
                    description TEXT NOT NULL,
                    type TEXT NOT NULL,
                    last_received INTEGER NOT NULL,
                    last_sent INTEGER NOT NULL,
                    last_seen_utc TEXT NOT NULL,
                    last_observed_active INTEGER NOT NULL DEFAULT 0
                );
                """);

            var adapterKeyMap = new Dictionary<string, long>(StringComparer.Ordinal);
            using (var readAdapters = connection.CreateCommand())
            {
                readAdapters.Transaction = tx;
                readAdapters.CommandText = hasLastObserved
                    ? "SELECT interface_id, name, description, type, last_received, last_sent, last_seen_utc, last_observed_active FROM adapter_state ORDER BY interface_id;"
                    : "SELECT interface_id, name, description, type, last_received, last_sent, last_seen_utc, 0 FROM adapter_state ORDER BY interface_id;";
                using var insAdapter = connection.CreateCommand();
                insAdapter.Transaction = tx;
                insAdapter.CommandText = """
                    INSERT INTO adapter_state_v7 (interface_id, adapter_key, name, description, type, last_received, last_sent, last_seen_utc, last_observed_active)
                    VALUES ($id, $key, $name, $desc, $type, $rx, $tx, $seen, $active);
                    """;
                var pId = insAdapter.Parameters.Add("$id", SqliteType.Text);
                var pKey = insAdapter.Parameters.Add("$key", SqliteType.Integer);
                var pName = insAdapter.Parameters.Add("$name", SqliteType.Text);
                var pDesc = insAdapter.Parameters.Add("$desc", SqliteType.Text);
                var pType = insAdapter.Parameters.Add("$type", SqliteType.Text);
                var pRx = insAdapter.Parameters.Add("$rx", SqliteType.Integer);
                var pTx = insAdapter.Parameters.Add("$tx", SqliteType.Integer);
                var pSeen = insAdapter.Parameters.Add("$seen", SqliteType.Text);
                var pActive = insAdapter.Parameters.Add("$active", SqliteType.Integer);

                using var reader = readAdapters.ExecuteReader();
                long nextKey = 1;
                while (reader.Read())
                {
                    var id = reader.GetString(0);
                    var key = nextKey++;
                    adapterKeyMap[id] = key;
                    pId.Value = id;
                    pKey.Value = key;
                    pName.Value = reader.GetString(1);
                    pDesc.Value = reader.GetString(2);
                    pType.Value = reader.GetString(3);
                    pRx.Value = reader.GetInt64(4);
                    pTx.Value = reader.GetInt64(5);
                    pSeen.Value = reader.GetString(6);
                    pActive.Value = reader.GetInt32(7);
                    insAdapter.ExecuteNonQuery();
                }
            }

            // Create new compact traffic tables.
            Execute(connection, tx, """
                CREATE TABLE traffic_minute_v7 (
                    adapter_key INTEGER NOT NULL,
                    minute_epoch INTEGER NOT NULL,
                    bytes_received INTEGER NOT NULL,
                    bytes_sent INTEGER NOT NULL,
                    interval_seconds REAL NOT NULL,
                    peak_bytes_per_second REAL NOT NULL,
                    longest_interval_seconds REAL NOT NULL,
                    PRIMARY KEY (adapter_key, minute_epoch),
                    FOREIGN KEY (adapter_key) REFERENCES adapter_state(adapter_key)
                ) WITHOUT ROWID;

                CREATE TABLE traffic_zero_span_v7 (
                    adapter_key INTEGER NOT NULL,
                    start_minute_epoch INTEGER NOT NULL,
                    end_minute_epoch INTEGER NOT NULL,
                    interval_count INTEGER NOT NULL,
                    total_interval_seconds REAL NOT NULL,
                    longest_interval_seconds REAL NOT NULL,
                    PRIMARY KEY (adapter_key, start_minute_epoch),
                    FOREIGN KEY (adapter_key) REFERENCES adapter_state(adapter_key)
                ) WITHOUT ROWID;

                CREATE TABLE traffic_archive_day_v7 (
                    adapter_key INTEGER NOT NULL,
                    day_epoch INTEGER NOT NULL,
                    bytes_received INTEGER NOT NULL,
                    bytes_sent INTEGER NOT NULL,
                    interval_seconds REAL NOT NULL,
                    peak_bytes_per_second REAL NOT NULL,
                    longest_interval_seconds REAL NOT NULL,
                    PRIMARY KEY (adapter_key, day_epoch),
                    FOREIGN KEY (adapter_key) REFERENCES adapter_state(adapter_key)
                ) WITHOUT ROWID;

                CREATE TABLE collection_sample_v7 (
                    id INTEGER PRIMARY KEY,
                    captured_epoch_ms INTEGER NOT NULL,
                    measured_intervals INTEGER NOT NULL,
                    zero_intervals INTEGER NOT NULL,
                    no_active_interfaces INTEGER NOT NULL
                );
                """);

            // Migrate traffic_minute -> traffic_minute_v7 (positive) + traffic_zero_span_v7 (zero RLE).
            MigrateTrafficMinutes(connection, tx, adapterKeyMap, hasIntervalCol, hasPeakCol, hasLongestCol);

            // Optional fault injection point for transactional rollback tests.
            MigrationFaultHook?.Invoke();

            // Migrate traffic_archive_day if present.
            if (hasArchive)
                MigrateTrafficArchives(connection, tx, adapterKeyMap);

            // Migrate collection_sample if present.
            if (hasSamples)
                MigrateCollectionSamples(connection, tx);

            // Ensure auxiliary tables exist without fabricating historical coverage data.
            Execute(connection, tx, """
                CREATE TABLE IF NOT EXISTS application_traffic_hour (
                    process_name TEXT NOT NULL,
                    hour_utc TEXT NOT NULL,
                    bytes_received INTEGER NOT NULL,
                    bytes_sent INTEGER NOT NULL,
                    PRIMARY KEY(process_name, hour_utc)
                );
                CREATE INDEX IF NOT EXISTS ix_application_traffic_hour_time
                    ON application_traffic_hour(hour_utc);
                CREATE TABLE IF NOT EXISTS collection_state (
                    id INTEGER PRIMARY KEY CHECK (id = 1),
                    tracking_started_utc TEXT NOT NULL,
                    last_success_utc TEXT NOT NULL,
                    raw_history_from_utc TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS collection_gap (
                    id INTEGER PRIMARY KEY,
                    start_utc TEXT NOT NULL,
                    end_utc TEXT,
                    reason TEXT NOT NULL,
                    interface_id TEXT,
                    interface_name TEXT
                );
                CREATE INDEX IF NOT EXISTS ix_collection_gap_time
                    ON collection_gap(start_utc, end_utc);
                CREATE TABLE IF NOT EXISTS collection_archive_day (
                    day_utc TEXT PRIMARY KEY,
                    observations INTEGER NOT NULL,
                    measured_intervals INTEGER NOT NULL,
                    zero_intervals INTEGER NOT NULL,
                    no_active_observations INTEGER NOT NULL
                );
                """);

            // Verify AFTER aggregates match BEFORE aggregates exactly.
            var afterStats = ReadV7StagingTotals(connection, tx);
            if (beforeStats.RawRx != afterStats.RawRx ||
                beforeStats.RawTx != afterStats.RawTx ||
                beforeStats.RawCount != afterStats.RawCount ||
                Math.Abs(beforeStats.RawIntervalSeconds - afterStats.RawIntervalSeconds) > 0.01 ||
                Math.Abs(beforeStats.RawMaxLongest - afterStats.RawMaxLongest) > 0.01 ||
                beforeStats.ArchiveRx != afterStats.ArchiveRx ||
                beforeStats.ArchiveTx != afterStats.ArchiveTx ||
                beforeStats.ArchiveCount != afterStats.ArchiveCount)
            {
                throw new InvalidDataException(
                    $"Migration verification failed: totals mismatch (before rx={beforeStats.RawRx}+{beforeStats.ArchiveRx}, tx={beforeStats.RawTx}+{beforeStats.ArchiveTx}, n={beforeStats.RawCount}; " +
                    $"after rx={afterStats.RawRx}+{afterStats.ArchiveRx}, tx={afterStats.RawTx}+{afterStats.ArchiveTx}, n={afterStats.RawCount}). Transaction rolled back.");
            }

            // Atomically swap tables inside the transaction.
            Execute(connection, tx, "DROP TABLE traffic_minute;");
            if (hasArchive) Execute(connection, tx, "DROP TABLE traffic_archive_day;");
            if (hasSamples) Execute(connection, tx, "DROP TABLE collection_sample;");
            Execute(connection, tx, "DROP TABLE adapter_state;");

            Execute(connection, tx, """
                ALTER TABLE adapter_state_v7 RENAME TO adapter_state;
                ALTER TABLE traffic_minute_v7 RENAME TO traffic_minute;
                ALTER TABLE traffic_zero_span_v7 RENAME TO traffic_zero_span;
                ALTER TABLE traffic_archive_day_v7 RENAME TO traffic_archive_day;
                ALTER TABLE collection_sample_v7 RENAME TO collection_sample;

                CREATE INDEX ix_traffic_minute_time ON traffic_minute(minute_epoch);
                CREATE INDEX ix_traffic_zero_span_end ON traffic_zero_span(end_minute_epoch);
                CREATE INDEX ix_traffic_archive_day_time ON traffic_archive_day(day_epoch);
                CREATE INDEX ix_collection_sample_time ON collection_sample(captured_epoch_ms);
                """);

            Execute(connection, tx, $"PRAGMA application_id = {ApplicationId}; PRAGMA user_version = {CurrentVersion};");
            tx.Commit();
        }
        finally
        {
            ExecuteNonTx(connection, "PRAGMA foreign_keys = ON;");
        }

        // Verify foreign key integrity after re-enabling checks.
        using (var fkCheck = connection.CreateCommand())
        {
            fkCheck.CommandText = "PRAGMA foreign_key_check;";
            if (fkCheck.ExecuteScalar() is not null)
                throw new InvalidDataException("Foreign key verification failed after schema v7 migration.");
        }
    }

    private static void MigrateTrafficMinutes(
        SqliteConnection connection,
        SqliteTransaction tx,
        Dictionary<string, long> adapterKeyMap,
        bool hasIntervalCol,
        bool hasPeakCol,
        bool hasLongestCol)
    {
        var intervalExpr = hasIntervalCol ? "interval_seconds" : "60.0";
        var peakExpr = hasPeakCol
            ? "peak_bytes_per_second"
            : $"CAST(bytes_received + bytes_sent AS REAL) / CASE WHEN {intervalExpr} < 1 THEN 1 ELSE {intervalExpr} END";
        var longestExpr = hasLongestCol ? "longest_interval_seconds" : intervalExpr;

        using var read = connection.CreateCommand();
        read.Transaction = tx;
        read.CommandText = $"""
            SELECT interface_id, minute_utc, bytes_received, bytes_sent, {intervalExpr}, {peakExpr}, {longestExpr}
            FROM traffic_minute
            ORDER BY interface_id, minute_utc;
            """;

        using var insPos = connection.CreateCommand();
        insPos.Transaction = tx;
        insPos.CommandText = """
            INSERT INTO traffic_minute_v7 (adapter_key, minute_epoch, bytes_received, bytes_sent, interval_seconds, peak_bytes_per_second, longest_interval_seconds)
            VALUES ($k, $m, $rx, $tx, $sec, $peak, $long)
            ON CONFLICT(adapter_key, minute_epoch) DO UPDATE SET
                bytes_received = bytes_received + excluded.bytes_received,
                bytes_sent = bytes_sent + excluded.bytes_sent,
                interval_seconds = interval_seconds + excluded.interval_seconds,
                peak_bytes_per_second = MAX(peak_bytes_per_second, excluded.peak_bytes_per_second),
                longest_interval_seconds = MAX(longest_interval_seconds, excluded.longest_interval_seconds);
            """;
        var pPosK = insPos.Parameters.Add("$k", SqliteType.Integer);
        var pPosM = insPos.Parameters.Add("$m", SqliteType.Integer);
        var pPosRx = insPos.Parameters.Add("$rx", SqliteType.Integer);
        var pPosTx = insPos.Parameters.Add("$tx", SqliteType.Integer);
        var pPosSec = insPos.Parameters.Add("$sec", SqliteType.Real);
        var pPosPeak = insPos.Parameters.Add("$peak", SqliteType.Real);
        var pPosLong = insPos.Parameters.Add("$long", SqliteType.Real);

        using var insZero = connection.CreateCommand();
        insZero.Transaction = tx;
        insZero.CommandText = """
            INSERT INTO traffic_zero_span_v7 (adapter_key, start_minute_epoch, end_minute_epoch, interval_count, total_interval_seconds, longest_interval_seconds)
            VALUES ($k, $s, $e, $c, $t, $l)
            ON CONFLICT(adapter_key, start_minute_epoch) DO UPDATE SET
                end_minute_epoch = MAX(end_minute_epoch, excluded.end_minute_epoch),
                interval_count = interval_count + excluded.interval_count,
                total_interval_seconds = total_interval_seconds + excluded.total_interval_seconds,
                longest_interval_seconds = MAX(longest_interval_seconds, excluded.longest_interval_seconds);
            """;
        var pZK = insZero.Parameters.Add("$k", SqliteType.Integer);
        var pZS = insZero.Parameters.Add("$s", SqliteType.Integer);
        var pZE = insZero.Parameters.Add("$e", SqliteType.Integer);
        var pZC = insZero.Parameters.Add("$c", SqliteType.Integer);
        var pZT = insZero.Parameters.Add("$t", SqliteType.Real);
        var pZL = insZero.Parameters.Add("$l", SqliteType.Real);

        var hasOpen = false;
        long openKey = 0, openStart = 0, openEnd = 0, openCount = 0;
        double openTotalSec = 0, openLongest = 0;

        void FlushZero()
        {
            if (!hasOpen) return;
            pZK.Value = openKey;
            pZS.Value = openStart;
            pZE.Value = openEnd;
            pZC.Value = openCount;
            pZT.Value = openTotalSec;
            pZL.Value = openLongest;
            insZero.ExecuteNonQuery();
            hasOpen = false;
        }

        // Track positive rows in current adapter to guard rare duplicate ISO precision strings mapping to the same epoch minute.
        var lastPosKey = -1L;
        var lastPosMinute = -1L;

        using var reader = read.ExecuteReader();
        while (reader.Read())
        {
            var interfaceId = reader.GetString(0);
            var key = adapterKeyMap[interfaceId];
            var minuteEpoch = FloorToMinuteEpoch(ParseTimestamp(reader.GetString(1)));
            var rx = reader.GetInt64(2);
            var txBytes = reader.GetInt64(3);
            var sec = reader.GetDouble(4);
            var peak = reader.GetDouble(5);
            var longest = reader.GetDouble(6);

            if (rx == 0 && txBytes == 0)
            {
                if (lastPosKey == key && lastPosMinute == minuteEpoch)
                {
                    pPosK.Value = key;
                    pPosM.Value = minuteEpoch;
                    pPosRx.Value = 0L;
                    pPosTx.Value = 0L;
                    pPosSec.Value = sec;
                    pPosPeak.Value = 0.0;
                    pPosLong.Value = longest;
                    insPos.ExecuteNonQuery();
                    continue;
                }

                if (hasOpen && openKey == key &&
                    CanExtendZeroSpan(openStart, openEnd, openCount, openTotalSec, openLongest, minuteEpoch, sec, longest))
                {
                    openEnd = minuteEpoch;
                    openCount++;
                    openTotalSec += sec;
                    openLongest = Math.Max(openLongest, longest);
                }
                else
                {
                    FlushZero();
                    hasOpen = true;
                    openKey = key;
                    openStart = minuteEpoch;
                    openEnd = minuteEpoch;
                    openCount = 1;
                    openTotalSec = sec;
                    openLongest = longest;
                }
            }
            else
            {
                if (hasOpen && openKey == key && openEnd == minuteEpoch)
                    FlushZero();

                pPosK.Value = key;
                pPosM.Value = minuteEpoch;
                pPosRx.Value = rx;
                pPosTx.Value = txBytes;
                pPosSec.Value = sec;
                pPosPeak.Value = peak;
                pPosLong.Value = longest;
                insPos.ExecuteNonQuery();
                lastPosKey = key;
                lastPosMinute = minuteEpoch;
            }
        }
        FlushZero();
    }

    private static void MigrateTrafficArchives(SqliteConnection connection, SqliteTransaction tx, Dictionary<string, long> adapterKeyMap)
    {
        using var read = connection.CreateCommand();
        read.Transaction = tx;
        read.CommandText = """
            SELECT interface_id, day_utc, bytes_received, bytes_sent, interval_seconds, peak_bytes_per_second, longest_interval_seconds
            FROM traffic_archive_day;
            """;

        using var ins = connection.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = """
            INSERT INTO traffic_archive_day_v7 (adapter_key, day_epoch, bytes_received, bytes_sent, interval_seconds, peak_bytes_per_second, longest_interval_seconds)
            VALUES ($k, $d, $rx, $tx, $sec, $peak, $long)
            ON CONFLICT(adapter_key, day_epoch) DO UPDATE SET
                bytes_received = bytes_received + excluded.bytes_received,
                bytes_sent = bytes_sent + excluded.bytes_sent,
                interval_seconds = interval_seconds + excluded.interval_seconds,
                peak_bytes_per_second = MAX(peak_bytes_per_second, excluded.peak_bytes_per_second),
                longest_interval_seconds = MAX(longest_interval_seconds, excluded.longest_interval_seconds);
            """;
        var pK = ins.Parameters.Add("$k", SqliteType.Integer);
        var pD = ins.Parameters.Add("$d", SqliteType.Integer);
        var pRx = ins.Parameters.Add("$rx", SqliteType.Integer);
        var pTx = ins.Parameters.Add("$tx", SqliteType.Integer);
        var pSec = ins.Parameters.Add("$sec", SqliteType.Real);
        var pPeak = ins.Parameters.Add("$peak", SqliteType.Real);
        var pLong = ins.Parameters.Add("$long", SqliteType.Real);

        using var reader = read.ExecuteReader();
        while (reader.Read())
        {
            pK.Value = adapterKeyMap[reader.GetString(0)];
            pD.Value = ParseTimestamp(reader.GetString(1)).ToUnixTimeSeconds();
            pRx.Value = reader.GetInt64(2);
            pTx.Value = reader.GetInt64(3);
            pSec.Value = reader.GetDouble(4);
            pPeak.Value = reader.GetDouble(5);
            pLong.Value = reader.GetDouble(6);
            ins.ExecuteNonQuery();
        }
    }

    private static void MigrateCollectionSamples(SqliteConnection connection, SqliteTransaction tx)
    {
        using var read = connection.CreateCommand();
        read.Transaction = tx;
        read.CommandText = "SELECT id, captured_utc, measured_intervals, zero_intervals, no_active_interfaces FROM collection_sample;";

        using var ins = connection.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = """
            INSERT INTO collection_sample_v7 (id, captured_epoch_ms, measured_intervals, zero_intervals, no_active_interfaces)
            VALUES ($id, $ms, $m, $z, $na);
            """;
        var pId = ins.Parameters.Add("$id", SqliteType.Integer);
        var pMs = ins.Parameters.Add("$ms", SqliteType.Integer);
        var pM = ins.Parameters.Add("$m", SqliteType.Integer);
        var pZ = ins.Parameters.Add("$z", SqliteType.Integer);
        var pNa = ins.Parameters.Add("$na", SqliteType.Integer);

        using var reader = read.ExecuteReader();
        while (reader.Read())
        {
            pId.Value = reader.GetInt64(0);
            pMs.Value = ParseTimestamp(reader.GetString(1)).ToUnixTimeMilliseconds();
            pM.Value = reader.GetInt32(2);
            pZ.Value = reader.GetInt32(3);
            pNa.Value = reader.GetInt32(4);
            ins.ExecuteNonQuery();
        }
    }

    private static void EnsureFreeDiskSpaceForMigration(string fullPath)
    {
        var dbBytes = File.Exists(fullPath) ? new FileInfo(fullPath).Length : 0;
        var walBytes = File.Exists(fullPath + "-wal") ? new FileInfo(fullPath + "-wal").Length : 0;
        var requiredBytes = Math.Max((dbBytes + walBytes) * 2L, MinMigrationFreeBytes);

        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(directory)) return;
        var available = FreeDiskSpaceProvider?.Invoke(directory) ?? GetAvailableFreeSpace(directory);
        if (available >= 0 && available < requiredBytes)
        {
            throw new IOException(
                $"Insufficient disk space to safely migrate the database from legacy schema to v{CurrentVersion}. " +
                $"Required at least {requiredBytes:N0} bytes, available {available:N0} bytes. No changes were made.");
        }
    }

    private static long GetAvailableFreeSpace(string directory)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(directory));
            if (string.IsNullOrEmpty(root)) return -1;
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return -1;
        }
    }

    private static string CreatePreMigrationBackup(SqliteConnection connection, string fullPath, int fromVersion)
    {
        var directory = Path.GetDirectoryName(fullPath) ?? ".";
        var backupPath = Path.Combine(directory, $"{Path.GetFileName(fullPath)}.pre-v{fromVersion}-to-v{CurrentVersion}.bak");

        // Under concurrent openers, if another process already placed a valid backup for this exact version, reuse it.
        if (TryIsValidBackupForVersion(backupPath, fromVersion))
            return backupPath;

        if (File.Exists(backupPath))
        {
            backupPath = Path.Combine(directory,
                $"{Path.GetFileName(fullPath)}.pre-v{fromVersion}-to-v{CurrentVersion}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.bak");
        }

        var tempPath = backupPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var backupConn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = tempPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Private,
                Pooling = false
            }.ToString()))
            {
                backupConn.Open();
                connection.BackupDatabase(backupConn);
                var check = Validate(backupConn);
                if (check.Count != 1 || !string.Equals(check[0], "ok", StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"Pre-migration backup failed integrity check: {string.Join("; ", check)}");
            }
            try
            {
                File.Move(tempPath, backupPath, overwrite: false);
            }
            catch (IOException) when (File.Exists(backupPath))
            {
                // Another concurrent opener won the race; if its file is valid for the same version, reuse it.
                if (TryIsValidBackupForVersion(backupPath, fromVersion))
                    return backupPath;

                var uniquePath = Path.Combine(directory,
                    $"{Path.GetFileName(fullPath)}.pre-v{fromVersion}-to-v{CurrentVersion}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.bak");
                File.Move(tempPath, uniquePath, overwrite: false);
                return uniquePath;
            }
            return backupPath;
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static bool TryIsValidBackupForVersion(string backupPath, int expectedVersion)
    {
        if (!File.Exists(backupPath)) return false;
        try
        {
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = backupPath,
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private,
                Pooling = false
            }.ToString());
            conn.Open();
            var version = ReadPragma(conn, null, "user_version");
            if (version != expectedVersion) return false;
            var check = Validate(conn);
            return check.Count == 1 && string.Equals(check[0], "ok", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? FindLegacyOrphanReference(SqliteConnection connection, SqliteTransaction tx, HashSet<string> tables)
    {
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = tables.Contains("traffic_archive_day")
            ? """
                SELECT interface_id FROM traffic_minute
                WHERE interface_id NOT IN (SELECT interface_id FROM adapter_state)
                UNION ALL
                SELECT interface_id FROM traffic_archive_day
                WHERE interface_id NOT IN (SELECT interface_id FROM adapter_state)
                LIMIT 1;
                """
            : """
                SELECT interface_id FROM traffic_minute
                WHERE interface_id NOT IN (SELECT interface_id FROM adapter_state)
                LIMIT 1;
                """;
        return command.ExecuteScalar() is not null
            ? "Traffic references an adapter that is missing from adapter_state."
            : null;
    }

    private readonly record struct MigrationTotals(
        long RawRx,
        long RawTx,
        long RawCount,
        double RawIntervalSeconds,
        double RawMaxLongest,
        long ArchiveRx,
        long ArchiveTx,
        long ArchiveCount);

    private static MigrationTotals ReadLegacyTotals(
        SqliteConnection connection,
        SqliteTransaction tx,
        bool hasIntervalCol,
        bool hasLongestCol,
        bool hasArchive)
    {
        var secExpr = hasIntervalCol ? "interval_seconds" : "60.0";
        var longExpr = hasLongestCol ? "longest_interval_seconds" : secExpr;
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"""
            SELECT COALESCE(SUM(bytes_received), 0),
                   COALESCE(SUM(bytes_sent), 0),
                   COUNT(*),
                   COALESCE(SUM({secExpr}), 0.0),
                   COALESCE(MAX({longExpr}), 0.0)
            FROM traffic_minute;
            """;
        long rawRx, rawTx, rawCount;
        double rawSec, rawLong;
        using (var r = cmd.ExecuteReader())
        {
            r.Read();
            rawRx = r.GetInt64(0);
            rawTx = r.GetInt64(1);
            rawCount = r.GetInt64(2);
            rawSec = r.GetDouble(3);
            rawLong = r.GetDouble(4);
        }

        long archRx = 0, archTx = 0, archCount = 0;
        if (hasArchive)
        {
            cmd.CommandText = "SELECT COALESCE(SUM(bytes_received), 0), COALESCE(SUM(bytes_sent), 0), COUNT(*) FROM traffic_archive_day;";
            using var r = cmd.ExecuteReader();
            r.Read();
            archRx = r.GetInt64(0);
            archTx = r.GetInt64(1);
            archCount = r.GetInt64(2);
        }

        return new MigrationTotals(rawRx, rawTx, rawCount, rawSec, rawLong, archRx, archTx, archCount);
    }

    private static MigrationTotals ReadV7StagingTotals(SqliteConnection connection, SqliteTransaction tx)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT
                (SELECT COALESCE(SUM(bytes_received), 0) FROM traffic_minute_v7),
                (SELECT COALESCE(SUM(bytes_sent), 0) FROM traffic_minute_v7),
                (SELECT COUNT(*) FROM traffic_minute_v7) + (SELECT COALESCE(SUM(interval_count), 0) FROM traffic_zero_span_v7),
                (SELECT COALESCE(SUM(interval_seconds), 0.0) FROM traffic_minute_v7) + (SELECT COALESCE(SUM(total_interval_seconds), 0.0) FROM traffic_zero_span_v7),
                MAX(
                    (SELECT COALESCE(MAX(longest_interval_seconds), 0.0) FROM traffic_minute_v7),
                    (SELECT COALESCE(MAX(longest_interval_seconds), 0.0) FROM traffic_zero_span_v7)
                ),
                (SELECT COALESCE(SUM(bytes_received), 0) FROM traffic_archive_day_v7),
                (SELECT COALESCE(SUM(bytes_sent), 0) FROM traffic_archive_day_v7),
                (SELECT COUNT(*) FROM traffic_archive_day_v7);
            """;
        using var r = cmd.ExecuteReader();
        r.Read();
        return new MigrationTotals(
            r.GetInt64(0), r.GetInt64(1), r.GetInt64(2),
            r.GetDouble(3), r.GetDouble(4),
            r.GetInt64(5), r.GetInt64(6), r.GetInt64(7));
    }

    private static string? FindV7SchemaProblem(SqliteConnection connection, SqliteTransaction? transaction, HashSet<string> tables)
    {
        foreach (var table in RequiredV7Schema)
        {
            if (!tables.Contains(table.Name))
                return $"Required OctetLedger table '{table.Name}' is missing.";

            var problem = CheckTableColumnsAndPk(connection, transaction, table.Name, table.Columns, table.PrimaryKey);
            if (problem is not null) return problem;
        }
        return null;
    }

    private static string? FindLegacySchemaProblem(SqliteConnection connection, SqliteTransaction? transaction,
        HashSet<string> tables, int version)
    {
        foreach (var table in RequiredLegacySchema)
        {
            if (!tables.Contains(table.Name))
            {
                if (table.Name is "adapter_state" or "traffic_minute" || version == 6)
                    return $"Required OctetLedger table '{table.Name}' is missing.";
                continue;
            }

            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"PRAGMA table_info({table.Name});";
            using var reader = command.ExecuteReader();
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var primaryKey = new SortedDictionary<int, string>();
            while (reader.Read())
            {
                var name = reader.GetString(1);
                columns.Add(name);
                var position = reader.GetInt32(5);
                if (position > 0) primaryKey.Add(position, name);
            }
            if (table.Columns.Any(column => !columns.Contains(column)) ||
                table.Name == "adapter_state" && version == 6 && !columns.Contains("last_observed_active") ||
                table.Name == "traffic_minute" && version >= 5 &&
                MinuteStatisticsColumns.Any(column => !columns.Contains(column)))
                return $"The OctetLedger table '{table.Name}' is missing required columns.";
            if (!primaryKey.Values.SequenceEqual(table.PrimaryKey, StringComparer.OrdinalIgnoreCase))
                return $"The OctetLedger table '{table.Name}' has an invalid primary key.";
        }
        return null;
    }

    private static string? CheckTableColumnsAndPk(SqliteConnection connection, SqliteTransaction? transaction,
        string tableName, string[] requiredColumns, string[] expectedPk)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"PRAGMA table_info({tableName});";
        using var reader = command.ExecuteReader();
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var primaryKey = new SortedDictionary<int, string>();
        while (reader.Read())
        {
            var name = reader.GetString(1);
            columns.Add(name);
            var position = reader.GetInt32(5);
            if (position > 0) primaryKey.Add(position, name);
        }
        if (requiredColumns.Any(column => !columns.Contains(column)))
            return $"The OctetLedger table '{tableName}' is missing required columns.";
        if (!primaryKey.Values.SequenceEqual(expectedPk, StringComparer.OrdinalIgnoreCase))
            return $"The OctetLedger table '{tableName}' has an invalid primary key.";
        return null;
    }

    private static void EnsureDeleteJournalMode(SqliteConnection connection)
    {
        using var journal = connection.CreateCommand();
        journal.CommandText = "PRAGMA journal_mode = DELETE;";
        journal.ExecuteNonQuery();
    }

    private static bool ColumnExists(SqliteConnection connection, SqliteTransaction? transaction, string table, string column)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"PRAGMA table_info({table});";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static HashSet<string> ReadUserTables(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT name FROM sqlite_schema WHERE type = 'table' AND name NOT LIKE 'sqlite_%';";
        using var reader = command.ExecuteReader();
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read()) tables.Add(reader.GetString(0));
        return tables;
    }

    private static int ReadPragma(SqliteConnection connection, SqliteTransaction? transaction, string name)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"PRAGMA {name};";
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void ExecuteNonTx(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    internal static long FloorToMinuteEpoch(DateTimeOffset timestamp)
    {
        var utc = timestamp.UtcDateTime;
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, 0, TimeSpan.Zero).ToUnixTimeSeconds();
    }

    private static DateTimeOffset ParseTimestamp(string timestamp) =>
        DateTimeOffset.TryParseExact(timestamp, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : DateTimeOffset.Parse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
