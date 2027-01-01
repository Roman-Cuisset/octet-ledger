using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace OctetLedger.Core;

public enum AppTrafficSort { Total, Received, Sent, Name }

public sealed record AppTrafficQuery(
    DateTimeOffset FromUtc, DateTimeOffset ToUtc, int Count = 50, int Offset = 0,
    string? Search = null, string? ApplicationId = null, AppTrafficSort Sort = AppTrafficSort.Total);

public sealed record AppTrafficSummary(
    TrafficApplication Application, string Mechanism, AppTrafficScope Scope, long BytesReceived, long BytesSent,
    DateTimeOffset LastHourUtc);

public sealed record AppTrafficPeriod(
    DateTimeOffset HourUtc, string Mechanism, AppTrafficScope Scope, long BytesReceived, long BytesSent);

public sealed record AppTrafficCoverage(
    DateTimeOffset FromUtc, DateTimeOffset ToUtc, string Mechanism, AppTrafficScope Scope,
    AppTrafficPrecision Precision, long? EventsLost, long OverflowObservations, string? Interruption, bool IsFinal)
{
    public bool IsRecent => !IsFinal && DateTimeOffset.UtcNow - ToUtc < TimeSpan.FromSeconds(20);
}

public sealed record AppTrafficRate(
    TrafficApplication Application, double ObservedBytesReceivedPerSecond, double ObservedBytesSentPerSecond);

public sealed record AppTrafficCoverageSummary(
    long MeasuredIntervals, long UnavailableIntervals, long InterruptedIntervals,
    long? ReportedEventsLost, long OverflowObservations);

/// <summary>Optional application history. The interface history and its SQLite v7 schema are independent.</summary>
public sealed partial class ApplicationTrafficHistory
{
    private const int ApplicationId = 0x4F4C4150; // OLAP
    private const int SchemaVersion = 1;
    private readonly string path;
    private readonly string legacyPath;
    private readonly Lock publicationGate = new();

    public static int CurrentSchemaVersion => SchemaVersion;

    public ApplicationTrafficHistory(string? databasePath = null, string? legacyDatabasePath = null)
    {
        path = Path.GetFullPath(databasePath ?? AppDataPaths.ApplicationTrafficDatabasePath);
        legacyPath = Path.GetFullPath(legacyDatabasePath ?? AppDataPaths.DatabasePath);
        if (string.Equals(path, legacyPath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new ArgumentException("Application and interface histories must use different databases.", nameof(databasePath));
    }

    /// <summary>Records an atomic, idempotent publication. Reuse its capture ID and sequence when retrying.</summary>
    public void Append(AppTrafficBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.CaptureId == Guid.Empty || batch.Sequence < 0 || batch.ToUtc < batch.FromUtc ||
            batch.EventsLost < 0 || batch.OverflowObservations < 0 ||
            batch.Buckets.Any(row => row.BytesReceived < 0 || row.BytesSent < 0 ||
                row.HourUtc != ApplicationTrafficAggregation.Hour(row.HourUtc)))
            throw new ArgumentException("Invalid application traffic publication.", nameof(batch));

        // Serialize callers sharing this history instance before SQLite arbitrates
        // with readers and other processes. Parallel retries retain their batch ID.
        lock (publicationGate)
        {
            AppendPublication(batch);
        }
    }

    private void AppendPublication(AppTrafficBatch batch)
    {
        using var connection = OpenWrite();
        using var transaction = connection.BeginTransaction();
        using var publication = Command(connection, """
            INSERT INTO capture_batch(capture, sequence, start_ms, end_ms, mechanism, scope, precision, lost, overflow, interruption, final)
            VALUES ($capture, $sequence, $start, $end, $mechanism, $scope, $precision, $lost, $overflow, $interruption, $final)
            ON CONFLICT(capture, sequence) DO NOTHING RETURNING id;
            """, transaction);
        Add(publication, ("$capture", batch.CaptureId.ToString("N")), ("$sequence", batch.Sequence),
            ("$start", batch.FromUtc.ToUnixTimeMilliseconds()), ("$end", batch.ToUtc.ToUnixTimeMilliseconds()),
            ("$mechanism", batch.Capability.PlatformMechanism), ("$scope", (int)batch.Capability.Scope),
            ("$precision", (int)batch.Capability.Precision), ("$lost", batch.EventsLost),
            ("$overflow", batch.OverflowObservations), ("$interruption", batch.Interruption), ("$final", batch.IsFinal));
        if (publication.ExecuteScalar() is not long batchId) return;

        using var identify = Command(connection, """
            INSERT INTO application(identity, name, kind, path) VALUES ($id, $name, $kind, $path)
            ON CONFLICT(identity) DO UPDATE SET name = excluded.name RETURNING id;
            """, transaction);
        Add(identify, ("$id", null), ("$name", null), ("$kind", null), ("$path", null));
        using var upsert = Command(connection, """
            INSERT INTO application_hour(application, mechanism, scope, hour_s, rx, tx, last_batch, last_rx, last_tx)
            VALUES ($app, $mechanism, $scope, $hour, $rx, $tx, $batch, $rx, $tx)
            ON CONFLICT(application, mechanism, scope, hour_s) DO UPDATE SET
                rx = rx + excluded.rx, tx = tx + excluded.tx,
                last_rx = CASE WHEN last_batch = excluded.last_batch THEN last_rx + excluded.last_rx ELSE excluded.last_rx END,
                last_tx = CASE WHEN last_batch = excluded.last_batch THEN last_tx + excluded.last_tx ELSE excluded.last_tx END,
                last_batch = excluded.last_batch;
            """, transaction);
        Add(upsert, ("$app", null), ("$mechanism", batch.Capability.PlatformMechanism), ("$scope", (int)batch.Capability.Scope),
            ("$hour", null), ("$rx", null), ("$tx", null), ("$batch", batchId));
        foreach (var row in batch.Buckets)
        {
            if (row.BytesReceived == 0 && row.BytesSent == 0) continue;
            identify.Parameters["$id"].Value = row.Application.Id;
            identify.Parameters["$name"].Value = row.Application.Name;
            identify.Parameters["$kind"].Value = (int)row.Application.Kind;
            identify.Parameters["$path"].Value = (object?)row.Application.ExecutablePath ?? DBNull.Value;
            upsert.Parameters["$app"].Value = identify.ExecuteScalar()!;
            upsert.Parameters["$hour"].Value = row.HourUtc.ToUnixTimeSeconds();
            upsert.Parameters["$rx"].Value = row.BytesReceived;
            upsert.Parameters["$tx"].Value = row.BytesSent;
            upsert.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>Ranks applications by stored traffic. Period boundaries expand to whole UTC hours.</summary>
    public Task<IReadOnlyList<AppTrafficSummary>> ReadTopAsync(AppTrafficQuery query, CancellationToken cancellationToken = default) =>
        QueryAsync(query, false, reader => new AppTrafficSummary(
            ReadApplication(reader), reader.GetString(4), (AppTrafficScope)reader.GetInt32(5),
            reader.GetInt64(6), reader.GetInt64(7), DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(8))), cancellationToken);

    /// <summary>Reads recorded hours for an application. Missing hours are absent from the result.</summary>
    public Task<IReadOnlyList<AppTrafficPeriod>> ReadPeriodsAsync(AppTrafficQuery query, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query.ApplicationId)) throw new ArgumentException("An application ID is required.", nameof(query));
        return QueryAsync(query, true, reader => new AppTrafficPeriod(DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(8)),
            reader.GetString(4), (AppTrafficScope)reader.GetInt32(5), reader.GetInt64(6), reader.GetInt64(7)), cancellationToken);
    }

    public Task<IReadOnlyList<AppTrafficCoverage>> ReadCoverageAsync(
        DateTimeOffset from, DateTimeOffset to, int count = 100, int offset = 0, CancellationToken cancellationToken = default)
    {
        ValidatePage(from, to, count, offset);
        return Task.Run<IReadOnlyList<AppTrafficCoverage>>(() =>
        {
            using var connection = OpenRead();
            using var command = Command(connection, """
                SELECT start_ms, end_ms, mechanism, scope, precision, lost, overflow, interruption, final
                FROM capture_batch WHERE end_ms > $start AND start_ms < $end
                ORDER BY end_ms DESC, id DESC LIMIT $count OFFSET $offset;
                """);
            Add(command, ("$start", from.ToUnixTimeMilliseconds()), ("$end", to.ToUnixTimeMilliseconds()),
                ("$count", count), ("$offset", offset));
            return Read(command, reader => new AppTrafficCoverage(
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)),
                reader.GetString(2), (AppTrafficScope)reader.GetInt32(3), (AppTrafficPrecision)reader.GetInt32(4),
                reader.IsDBNull(5) ? null : reader.GetInt64(5), reader.GetInt64(6), reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.GetBoolean(8)), cancellationToken);
        }, cancellationToken);
    }

    public Task<IReadOnlyList<AppTrafficRate>> ReadRecentRatesAsync(int count = 50, CancellationToken cancellationToken = default)
    {
        if (count is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(count));
        return Task.Run<IReadOnlyList<AppTrafficRate>>(() =>
        {
            using var connection = OpenRead();
            using var command = Command(connection, """
                WITH latest AS (SELECT id, start_ms, end_ms, precision, final, interruption FROM capture_batch ORDER BY id DESC LIMIT 1)
                SELECT a.identity, a.name, a.kind, a.path,
                    SUM(h.last_rx) * 1000.0 / (b.end_ms - b.start_ms),
                    SUM(h.last_tx) * 1000.0 / (b.end_ms - b.start_ms)
                FROM latest b JOIN application_hour h ON h.last_batch = b.id JOIN application a ON a.id = h.application
                WHERE b.end_ms >= $recent AND b.end_ms > b.start_ms AND b.final = 0 AND b.precision <> 0 AND b.interruption IS NULL
                GROUP BY a.id ORDER BY SUM(h.last_rx + h.last_tx) DESC, a.identity LIMIT $count;
                """);
            Add(command, ("$recent", DateTimeOffset.UtcNow.AddSeconds(-20).ToUnixTimeMilliseconds()), ("$count", count));
            return Read(command, r => new AppTrafficRate(ReadApplication(r), r.GetDouble(4), r.GetDouble(5)), cancellationToken);
        }, cancellationToken);
    }

    public Task<AppTrafficCoverageSummary> ReadCoverageSummaryAsync(
        DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        ValidatePage(from, to, 1, 0);
        return Task.Run(() =>
        {
            using var connection = OpenRead();
            using var command = Command(connection, """
                SELECT COUNT(*) FILTER (WHERE precision <> 0),
                    COUNT(*) FILTER (WHERE precision = 0),
                    COUNT(*) FILTER (WHERE interruption IS NOT NULL),
                    SUM(lost), COALESCE(SUM(overflow), 0)
                FROM capture_batch WHERE end_ms > $start AND start_ms < $end;
                """);
            Add(command, ("$start", from.ToUnixTimeMilliseconds()), ("$end", to.ToUnixTimeMilliseconds()));
            return Read(command, reader => new AppTrafficCoverageSummary(reader.GetInt64(0), reader.GetInt64(1),
                reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetInt64(3), reader.GetInt64(4)), cancellationToken)[0];
        }, cancellationToken);
    }

    /// <summary>Creates an SQLite snapshot at a new path for archival. Existing destinations are rejected.</summary>
    public void Backup(string destination)
    {
        var fullPath = Path.GetFullPath(destination);
        CreatePrivateFile(fullPath, FileMode.CreateNew);
        try
        {
            lock (publicationGate)
            {
                CopySnapshot(fullPath);
            }
            using var target = Connect(fullPath, SqliteOpenMode.ReadOnly);
            var check = CheckIntegrity(target);
            if (!check.IsHealthy)
                throw new InvalidDataException($"Application traffic archive failed its integrity check: {string.Join(", ", check.Messages)}");
        }
        catch
        {
            File.Delete(fullPath);
            throw;
        }
    }

    private void CopySnapshot(string destination)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                using var source = OpenRead();
                using var target = Connect(destination, SqliteOpenMode.ReadWrite);
                source.BackupDatabase(target);
                return;
            }
            catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6 && elapsed.Elapsed < TimeSpan.FromSeconds(5))
            {
                // BackupDatabase can return BUSY immediately when another process is publishing.
                // Discard both connections before retrying the snapshot.
                Thread.Sleep(50);
            }
        }
    }

    /// <summary>Verifies an existing OLAP database without initializing it or opening it for writing.</summary>
    public static DatabaseCheckResult CheckIntegrity(string databasePath)
    {
        try
        {
            using var connection = Connect(Path.GetFullPath(databasePath), SqliteOpenMode.ReadOnly);
            return CheckIntegrity(connection);
        }
        catch (Exception exception) when (exception is SqliteException or InvalidDataException or
                                          IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new DatabaseCheckResult(false, [exception.Message]);
        }
    }

    /// <summary>Restores an OLAP snapshot while keeping the previous file and excluding active captures in this profile.</summary>
    public DatabaseRestoreResult Restore(string source)
    {
        using var lease = new ApplicationTrafficControl(Path.GetDirectoryName(path)).AcquireCaptureLease();
        return TrafficStore.RestoreCheckedDatabase(source, path, CheckIntegrity, "octetledger-apps", privateFile: true);
    }

    internal static void CreatePrivateFile(string path, FileMode mode)
    {
        var options = new FileStreamOptions { Mode = mode, Access = FileAccess.Write, Share = FileShare.ReadWrite };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var file = File.Open(path, options);
    }

    private static DatabaseCheckResult CheckIntegrity(SqliteConnection connection)
    {
        Validate(connection, null);
        // Resolve the expected tables and columns even if the database contains no rows.
        using var schema = Command(connection, """
            SELECT a.identity, a.name, a.kind, a.path, h.mechanism, h.scope, h.hour_s, h.rx, h.tx,
                   h.last_rx, h.last_tx, b.capture, b.sequence, b.start_ms, b.end_ms,
                   b.precision, b.lost, b.overflow, b.interruption, b.final
            FROM application a JOIN application_hour h ON h.application = a.id
            JOIN capture_batch b ON b.id = h.last_batch LIMIT 0;
            """);
        schema.ExecuteScalar();
        using var check = Command(connection, "PRAGMA integrity_check;");
        var messages = Read(check, reader => reader.GetString(0), CancellationToken.None);
        using var references = Command(connection, "PRAGMA foreign_key_check;");
        if (references.ExecuteScalar() is not null)
            messages.Add("Application traffic history contains invalid references.");
        return new DatabaseCheckResult(messages.Count == 1 && messages[0] == "ok", messages);
    }

    /// <summary>Explicitly retains only hours on or after the given UTC hour. Archive first to preserve older data.</summary>
    public void PruneBefore(DateTimeOffset keepFromUtc)
    {
        if (!File.Exists(path)) return;
        var hour = ApplicationTrafficAggregation.Hour(keepFromUtc);
        using var connection = OpenWrite();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, """
            DELETE FROM application_hour WHERE hour_s < $hour;
            DELETE FROM capture_batch WHERE end_ms < $ms;
            DELETE FROM application WHERE NOT EXISTS(SELECT 1 FROM application_hour WHERE application = application.id);
            """, transaction);
        Add(command, ("$hour", hour.ToUnixTimeSeconds()), ("$ms", hour.ToUnixTimeMilliseconds()));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private Task<IReadOnlyList<T>> QueryAsync<T>(AppTrafficQuery query, bool periods,
        Func<SqliteDataReader, T> project, CancellationToken cancellationToken)
    {
        ValidatePage(query.FromUtc, query.ToUtc, query.Count, query.Offset);
        if (query.Search?.Length > 256 || query.ApplicationId?.Length > 512 || !Enum.IsDefined(query.Sort))
            throw new ArgumentException("Invalid application search, identity, or sort.", nameof(query));
        return Task.Run<IReadOnlyList<T>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var connection = OpenRead();
            var legacy = "";
            if (AttachLegacy(connection))
            {
                legacy = """
                        UNION ALL
                        SELECT 'legacy:' || process_name, process_name, 4, NULL, 'windows-etw-legacy', 1,
                               bytes_received, bytes_sent, unixepoch(substr(hour_utc, 1, 19))
                        FROM legacy.application_traffic_hour
                        WHERE hour_utc >= $legacyStart AND hour_utc < $legacyEnd
                        """;
            }
            var order = periods ? "last_hour DESC, mechanism, scope" : query.Sort switch
            {
                AppTrafficSort.Received => "received DESC, identity, mechanism, scope",
                AppTrafficSort.Sent => "sent DESC, identity, mechanism, scope",
                AppTrafficSort.Name => "name COLLATE NOCASE, identity, mechanism, scope",
                _ => "received + sent DESC, identity, mechanism, scope"
            };
            var group = periods ? ", hour_s" : "";
            using var command = Command(connection, $"""
                WITH source(identity, name, kind, path, mechanism, scope, rx, tx, hour_s) AS (
                    SELECT a.identity, a.name, a.kind, a.path, h.mechanism, h.scope, h.rx, h.tx, h.hour_s
                    FROM application_hour h JOIN application a ON a.id = h.application
                    WHERE h.hour_s >= $start AND h.hour_s < $end
                    {legacy}
                )
                SELECT identity, name, kind, path, mechanism, scope, SUM(rx) AS received, SUM(tx) AS sent, MAX(hour_s) AS last_hour
                FROM source WHERE ($id IS NULL OR identity = $id) AND ($search IS NULL OR instr(lower(name), lower($search)) > 0)
                GROUP BY identity, mechanism, scope{group}
                ORDER BY {order} LIMIT $count OFFSET $offset;
                """);
            var start = ApplicationTrafficAggregation.Hour(query.FromUtc);
            var end = ApplicationTrafficAggregation.Hour(query.ToUtc);
            if (end != query.ToUtc) end = end.AddHours(1);
            Add(command, ("$start", start.ToUnixTimeSeconds()), ("$end", end.ToUnixTimeSeconds()),
                ("$id", query.ApplicationId), ("$search", query.Search), ("$count", query.Count), ("$offset", query.Offset));
            if (legacy.Length != 0)
                Add(command, ("$legacyStart", start.ToString("O", CultureInfo.InvariantCulture)), ("$legacyEnd", end.ToString("O", CultureInfo.InvariantCulture)));
            return Read(command, project, cancellationToken);
        }, cancellationToken);
    }

    private static void ValidatePage(DateTimeOffset from, DateTimeOffset to, int count, int offset)
    {
        if (to <= from || count is < 1 or > 500 || offset < 0 || to.Year == 9999)
            throw new ArgumentOutOfRangeException(nameof(from), "Expected an increasing UTC period, a page size from 1 to 500, and a non-negative offset.");
    }

    private SqliteConnection OpenRead()
    {
        var exists = File.Exists(path);
        var connection = Connect(exists ? path : ":memory:", exists ? SqliteOpenMode.ReadOnly : SqliteOpenMode.Memory);
        try
        {
            if (exists) Validate(connection, null);
            else Initialize(connection);
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private SqliteConnection OpenWrite()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path)) CreatePrivateFile(path, FileMode.OpenOrCreate);
        var connection = Connect(path, SqliteOpenMode.ReadWrite);
        try
        {
            using var version = Command(connection, "PRAGMA user_version;");
            if ((long)version.ExecuteScalar()! != 0)
            {
                Validate(connection, null);
                return connection;
            }

            // Only initialization needs its own write transaction. Recheck after taking
            // the lock because another process could have initialized the empty file.
            using var transaction = connection.BeginTransaction();
            using var lockedVersion = Command(connection, "PRAGMA user_version;", transaction);
            if ((long)lockedVersion.ExecuteScalar()! != 0) Validate(connection, transaction);
            else
            {
                using var probe = Command(connection, "SELECT (SELECT COUNT(*) FROM sqlite_schema) + (SELECT application_id FROM pragma_application_id);", transaction);
                if ((long)probe.ExecuteScalar()! != 0) throw new InvalidDataException("Unrecognized application traffic database.");
                Initialize(connection, transaction);
            }
            transaction.Commit();
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private static SqliteConnection Connect(string file, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = mode == SqliteOpenMode.Memory ? "file::memory:" : new Uri(file).AbsoluteUri,
            Mode = mode,
            Pooling = false,
            ForeignKeys = true,
            DefaultTimeout = 5
        }.ToString());
        try { connection.Open(); return connection; }
        catch { connection.Dispose(); throw; }
    }

    private static void Validate(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = Command(connection, """
            SELECT user_version, application_id FROM pragma_user_version, pragma_application_id;
            """, transaction);
        using var reader = command.ExecuteReader();
        if (!reader.Read() || reader.GetInt32(0) != SchemaVersion || reader.GetInt32(1) != ApplicationId)
            throw new InvalidDataException("Unsupported application traffic database format.");
    }

    private static void Initialize(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var command = Command(connection, $"""
            CREATE TABLE application (
                id INTEGER PRIMARY KEY, identity TEXT NOT NULL UNIQUE, name TEXT NOT NULL, kind INTEGER NOT NULL, path TEXT
            ) STRICT;
            CREATE TABLE capture_batch (
                id INTEGER PRIMARY KEY AUTOINCREMENT, capture TEXT NOT NULL, sequence INTEGER NOT NULL, start_ms INTEGER NOT NULL,
                end_ms INTEGER NOT NULL, mechanism TEXT NOT NULL, scope INTEGER NOT NULL, precision INTEGER NOT NULL,
                lost INTEGER, overflow INTEGER NOT NULL, interruption TEXT, final INTEGER NOT NULL, UNIQUE(capture, sequence)
            ) STRICT;
            CREATE INDEX capture_batch_end ON capture_batch(end_ms);
            CREATE TABLE application_hour (
                application INTEGER NOT NULL REFERENCES application(id), mechanism TEXT NOT NULL, scope INTEGER NOT NULL,
                hour_s INTEGER NOT NULL, rx INTEGER NOT NULL, tx INTEGER NOT NULL,
                last_batch INTEGER NOT NULL, last_rx INTEGER NOT NULL, last_tx INTEGER NOT NULL,
                PRIMARY KEY (application, mechanism, scope, hour_s)
            ) STRICT, WITHOUT ROWID;
            CREATE INDEX application_hour_time ON application_hour(hour_s);
            CREATE INDEX application_hour_batch ON application_hour(last_batch);
            PRAGMA application_id = {ApplicationId};
            PRAGMA user_version = {SchemaVersion};
            """, transaction);
        command.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        return command;
    }

    private static void Add(SqliteCommand command, params (string Name, object? Value)[] values)
    {
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    private static List<T> Read<T>(SqliteCommand command, Func<SqliteDataReader, T> project, CancellationToken token)
    {
        using var progress = SqliteReadCancellation.Observe(command, token);
        try
        {
            using var reader = command.ExecuteReader();
            var rows = new List<T>();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                rows.Add(project(reader));
            }
            return rows;
        }
        catch (SqliteException error) when (token.IsCancellationRequested && error.SqliteErrorCode == SqliteReadCancellation.Interrupted)
        {
            throw new OperationCanceledException(token);
        }
    }

    private static TrafficApplication ReadApplication(SqliteDataReader reader) =>
        new(reader.GetString(0), reader.GetString(1), (TrafficApplicationKind)reader.GetInt32(2),
            reader.IsDBNull(3) ? null : reader.GetString(3));
}
