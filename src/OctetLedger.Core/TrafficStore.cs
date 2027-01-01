using System.Globalization;
using Microsoft.Data.Sqlite;

namespace OctetLedger.Core;

public sealed partial class TrafficStore : IDisposable
{
    public const int CurrentSchemaVersion = TrafficDatabaseSchema.CurrentVersion;
    private static ReadOnlySpan<byte> SqliteHeaderMagic => "SQLite format 3\0"u8;
    private readonly SqliteConnection connection;

    public TrafficStore(string? databasePath = null) : this(databasePath, false) { }

    /// <summary>Opens an existing OLDG v7 history for analysis without migrating or creating files.</summary>
    public static TrafficStore OpenAnalytics(string? databasePath = null) => new(databasePath, true);

    private TrafficStore(string? databasePath, bool readOnly)
    {
        DatabasePath = databasePath ?? AppDataPaths.DatabasePath;
        var directory = Path.GetDirectoryName(DatabasePath);
        if (!readOnly && !string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var empty = readOnly && !File.Exists(DatabasePath);
        connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = empty ? ":memory:" : DatabasePath,
            Mode = empty ? SqliteOpenMode.Memory : readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString());
        try
        {
            connection.Open();
            if (empty) TrafficDatabaseSchema.InitializeEmptyAnalyticsDatabase(connection);
            else if (readOnly) TrafficDatabaseSchema.ValidateAnalyticsDatabase(connection);
            else TrafficDatabaseSchema.Initialize(connection);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public string DatabasePath { get; }

    /// <summary>Stores a captured frame. Frames at or before the last committed collection are ignored.</summary>
    public CollectionResult Collect(IEnumerable<NetworkInterfaceSnapshot> snapshots, DateTimeOffset? capturedAtUtc = null)
    {
        var frame = snapshots.ToArray();
        using var transaction = connection.BeginTransaction(deferred: false);
        var result = CollectFrame(frame, capturedAtUtc, transaction, currentCapture: false);
        transaction.Commit();
        return result;
    }

    /// <summary>Serializes current counter acquisition and storage with other SQLite writers.</summary>
    /// <remarks>The callback must read current counters, not return a previously captured frame.</remarks>
    public CollectionResult CollectCurrent(Func<IReadOnlyList<NetworkInterfaceSnapshot>> captureSnapshots)
    {
        ArgumentNullException.ThrowIfNull(captureSnapshots);
        // Acquire the write lock before reading OS counters, including across collector processes.
        using var transaction = connection.BeginTransaction(deferred: false);
        var result = CollectFrame(captureSnapshots(), null, transaction, currentCapture: true);
        transaction.Commit();
        return result;
    }

    private CollectionResult CollectFrame(IReadOnlyList<NetworkInterfaceSnapshot> frame, DateTimeOffset? capturedAtUtc,
        SqliteTransaction transaction, bool currentCapture)
    {
        var capturedAt = capturedAtUtc ?? (frame.Count == 0 ? DateTimeOffset.UtcNow : frame.Max(snapshot => snapshot.CapturedAt));
        if (!currentCapture)
        {
            using var latest = HistoryCommand(transaction, """
                SELECT COALESCE((SELECT last_success_utc FROM collection_state WHERE id = 1),
                                (SELECT MAX(last_seen_utc) FROM adapter_state));
                """);
            if (latest.ExecuteScalar() is string timestamp && capturedAt <= ParseTimestamp(timestamp))
                return new CollectionResult(0, 0, 0, 0);
        }

        var observed = frame.Where(snapshot => snapshot.Status == "Up" && snapshot.Type != "Loopback").ToArray();
        var receivedTotal = 0L;
        var sentTotal = 0L;
        var baselines = 0;
        var measured = 0;
        var zero = 0;

        RecordMissingInterfaces(frame, observed, capturedAt, transaction);
        foreach (var snapshot in observed)
        {
            var previous = ReadState(snapshot.Id, transaction);
            if (!currentCapture && previous is not null && snapshot.CapturedAt <= previous.Value.LastSeen)
                continue;
            CloseInterfaceGaps(snapshot.Id, snapshot.CapturedAt, transaction);

            var adapterKey = previous?.AdapterKey ?? EnsureAdapterKey(snapshot, transaction);
            if (previous is null)
            {
                baselines++;
            }
            else if (HasIdentityTypeChanged(previous.Value.Type, snapshot.Type))
            {
                // OS reused an interface identifier across fundamentally different types (e.g. Ethernet -> Tunnel).
                RecordGap(previous.Value.LastSeen, snapshot.CapturedAt, "interface_identity_changed", snapshot.Id, snapshot.Name, transaction);
                baselines++;
            }
            else if (snapshot.CapturedAt <= previous.Value.LastSeen)
            {
                RecordGap(snapshot.CapturedAt, previous.Value.LastSeen, "clock_not_advanced", snapshot.Id, snapshot.Name, transaction);
            }
            else if (snapshot.BytesReceived < 0 || snapshot.BytesSent < 0)
            {
                RecordGap(previous.Value.LastSeen, snapshot.CapturedAt, "counter_unavailable", snapshot.Id, snapshot.Name, transaction);
            }
            else
            {
                var duration = snapshot.CapturedAt - previous.Value.LastSeen;
                if (snapshot.BytesReceived < previous.Value.Received || snapshot.BytesSent < previous.Value.Sent)
                {
                    RecordGap(previous.Value.LastSeen, snapshot.CapturedAt, "counter_reset", snapshot.Id, snapshot.Name, transaction);
                }
                else
                {
                    var receivedDelta = snapshot.BytesReceived - previous.Value.Received;
                    var sentDelta = snapshot.BytesSent - previous.Value.Sent;
                    receivedTotal += receivedDelta;
                    sentTotal += sentDelta;
                    measured++;
                    if (receivedDelta == 0 && sentDelta == 0)
                    {
                        zero++;
                        AddZeroMeasurement(adapterKey, snapshot.CapturedAt, duration.TotalSeconds, transaction);
                    }
                    else
                    {
                        AddPositiveMeasurement(adapterKey, snapshot.CapturedAt, receivedDelta, sentDelta, duration.TotalSeconds, transaction);
                    }
                }
            }
            WriteState(snapshot, adapterKey, transaction);
        }

        RecordCollection(capturedAt, observed.Length, measured, zero, transaction);
        return new CollectionResult(observed.Length, baselines, receivedTotal, sentTotal);
    }

    public IReadOnlyList<TrafficBucket> ReadBuckets(DateTimeOffset fromUtc) =>
        ReadBucketsRange(new TrafficQueryFilter(FromUtc: fromUtc));

    public IReadOnlyList<TrafficReportRow> ReadTotalReportRows(DateTimeOffset nowUtc) =>
        QueryAggregatedInternal(TrafficAggregationGranularity.Total, new TrafficQueryFilter(), TimeZoneInfo.Local, nowUtc, CancellationToken.None);

    public TrafficStoreStatus GetStatus()
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                (SELECT COUNT(*) FROM adapter_state),
                (SELECT COUNT(*) FROM traffic_minute) + COALESCE((SELECT SUM(interval_count) FROM traffic_zero_span), 0),
                COALESCE((SELECT last_success_utc FROM collection_state WHERE id = 1),
                         (SELECT MAX(last_seen_utc) FROM adapter_state));
            """;

        using var reader = command.ExecuteReader();
        reader.Read();
        DateTimeOffset? lastCollection = reader.IsDBNull(2)
            ? null
            : ParseTimestamp(reader.GetString(2));
        var databaseBytes = File.Exists(DatabasePath) ? new FileInfo(DatabasePath).Length : 0;

        return new TrafficStoreStatus(
            DatabasePath,
            databaseBytes,
            reader.GetInt32(0),
            reader.GetInt64(1),
            lastCollection);
    }

    public DatabaseCheckResult CheckIntegrity()
    {
        var messages = TrafficDatabaseSchema.Validate(connection);
        return new DatabaseCheckResult(
            messages.Count == 1 && string.Equals(messages[0], "ok", StringComparison.OrdinalIgnoreCase),
            messages);
    }

    public static DatabaseCheckResult CheckIntegrity(string databasePath)
    {
        try
        {
            using var readOnlyConnection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.GetFullPath(databasePath),
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private,
                Pooling = false
            }.ToString());
            readOnlyConnection.Open();
            var messages = TrafficDatabaseSchema.Validate(readOnlyConnection);
            return new DatabaseCheckResult(
                messages.Count == 1 && string.Equals(messages[0], "ok", StringComparison.OrdinalIgnoreCase),
                messages);
        }
        catch (SqliteException exception)
        {
            return new DatabaseCheckResult(false, [$"SQLite error {exception.SqliteErrorCode}: {exception.Message}"]);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new DatabaseCheckResult(false, [exception.Message]);
        }
    }

    public string Backup(string destinationPath)
    {
        var fullPath = Path.GetFullPath(destinationPath);
        if (string.Equals(fullPath, Path.GetFullPath(DatabasePath), StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Backup destination must differ from the active database.", nameof(destinationPath));
        }

        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var destination = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString());
        destination.Open();
        connection.BackupDatabase(destination);
        return fullPath;
    }

    public static DatabaseRestoreResult Restore(string sourcePath, string? destinationPath = null) =>
        RestoreCheckedDatabase(sourcePath, destinationPath ?? AppDataPaths.DatabasePath, CheckIntegrity, "octetledger");

    internal static DatabaseRestoreResult RestoreCheckedDatabase(
        string sourcePath, string destinationPath, Func<string, DatabaseCheckResult> checkIntegrity, string filePrefix,
        bool privateFile = false)
    {
        var source = Path.GetFullPath(sourcePath);
        var destination = Path.GetFullPath(destinationPath);
        if (!File.Exists(source)) throw new FileNotFoundException("Restore source database was not found.", source);
        if (string.Equals(source, destination, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Restore source must differ from the active database.", nameof(sourcePath));

        var sourceCheck = checkIntegrity(source);
        if (!sourceCheck.IsHealthy)
            throw new InvalidDataException($"Restore source failed SQLite integrity check: {string.Join("; ", sourceCheck.Messages)}");

        var directory = Path.GetDirectoryName(destination) ?? throw new InvalidOperationException("Restore destination directory is unavailable.");
        Directory.CreateDirectory(directory);
        var operationId = Guid.NewGuid().ToString("N");
        var temporary = Path.Combine(directory, $"{filePrefix}.restore.{operationId}.tmp");
        var previous = File.Exists(destination)
            ? Path.Combine(directory, $"{filePrefix}.before-restore-{DateTime.Now:yyyyMMdd-HHmmss}-{operationId[..8]}.db")
            : null;
        try
        {
            if (privateFile) ApplicationTrafficHistory.CreatePrivateFile(temporary, FileMode.CreateNew);
            using (var sourceConnection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = source,
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private,
                Pooling = false
            }.ToString()))
            using (var stagedConnection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = temporary,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Private,
                Pooling = false
            }.ToString()))
            {
                sourceConnection.Open();
                stagedConnection.Open();
                sourceConnection.BackupDatabase(stagedConnection);
            }
            var copiedCheck = checkIntegrity(temporary);
            if (!copiedCheck.IsHealthy)
                throw new InvalidDataException($"Copied restore database failed SQLite integrity check: {string.Join("; ", copiedCheck.Messages)}");

            if (previous is null)
            {
                // Without the original main file, its sidecars cannot be safely recovered.
                if (File.Exists(destination + "-wal") || File.Exists(destination + "-shm") || File.Exists(destination + "-journal"))
                    throw new IOException("The destination database is missing but its SQLite journal files are still present. No files were replaced.");
                File.Move(temporary, destination);
            }
            else
            {
                // On Windows, deny data handles while allowing the atomic rename.
                // On POSIX, acquire flock(LOCK_EX) and probe active SQLite advisory locks.
                using var destinationGuard = LockRestoreDestination(destination);
                File.Replace(temporary, destination, previous, ignoreMetadataErrors: true);
            }
            return new DatabaseRestoreResult(destination, previous);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static FileStream LockRestoreDestination(string path)
    {
        static FileStream OpenGuard(string databasePath)
        {
            var share = OperatingSystem.IsWindows() ? FileShare.Delete : FileShare.None;
            try { return File.Open(databasePath, FileMode.Open, FileAccess.ReadWrite, share); }
            catch (IOException exception)
            {
                throw new IOException("The destination database is in use. Close database clients or stop portable monitors and retry restoration; the database was not replaced.", exception);
            }
        }

        static bool HasData(string file) => File.Exists(file) && new FileInfo(file).Length > 0;

        static bool HasSqliteHeader(FileStream stream)
        {
            var originalPosition = stream.Position;
            try
            {
                if (stream.Length < 16) return false;
                stream.Position = 0;
                Span<byte> header = stackalloc byte[16];
                stream.ReadExactly(header);
                return header.SequenceEqual(SqliteHeaderMagic);
            }
            catch (IOException)
            {
                return false;
            }
            finally
            {
                stream.Position = originalPosition;
            }
        }

        static void ProbePosixSqliteLock(string databasePath)
        {
            // POSIX flock (FileShare.None) and SQLite fcntl byte-range locks are independent on Linux,
            // while Darwin/macOS SQLite can conflict with a caller-held flock(LOCK_EX) on the same file.
            // Call this with the guard stream temporarily closed so macOS never self-conflicts.
            try
            {
                using var probe = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = databasePath,
                    Mode = SqliteOpenMode.ReadWrite,
                    Cache = SqliteCacheMode.Private,
                    Pooling = false,
                    DefaultTimeout = 1
                }.ToString());
                probe.Open();
                // Execute each statement separately: Microsoft.Data.Sqlite ExecuteNonQuery() can exit early
                // after a PRAGMA statement returns a row.
                using (var pragma = probe.CreateCommand())
                {
                    pragma.CommandText = "PRAGMA busy_timeout = 0;";
                    pragma.ExecuteNonQuery();
                }
                using (var begin = probe.CreateCommand())
                {
                    begin.CommandText = "BEGIN EXCLUSIVE;";
                    begin.ExecuteNonQuery();
                }
                using (var rollback = probe.CreateCommand())
                {
                    rollback.CommandText = "ROLLBACK;";
                    rollback.ExecuteNonQuery();
                }
            }
            catch (SqliteException exception) when (exception.SqliteErrorCode is 5 or 6) // SQLITE_BUSY / SQLITE_LOCKED
            {
                throw new IOException("The destination database has an active SQLite transaction. Close database clients or stop portable monitors and retry restoration; the database was not replaced.", exception);
            }
            catch (SqliteException)
            {
                // Non-locking errors (e.g., damaged schema/file) must still allow replacing with a valid backup.
            }
        }

        var guard = OpenGuard(path);
        try
        {
            if (HasData(path + "-wal") || HasData(path + "-journal"))
            {
                guard.Dispose();
                // Recover committed WAL pages / hot rollback journals with SQLite itself, never by
                // moving only the main file. No schema initialization or migration is performed here.
                try
                {
                    using var recovery = new SqliteConnection(new SqliteConnectionStringBuilder
                    {
                        DataSource = path,
                        Mode = SqliteOpenMode.ReadWrite,
                        Cache = SqliteCacheMode.Private,
                        Pooling = false,
                        DefaultTimeout = 5
                    }.ToString());
                    recovery.Open();
                    using var command = recovery.CreateCommand();
                    command.CommandText = "PRAGMA schema_version;";
                    command.ExecuteScalar();
                    command.CommandText = "PRAGMA journal_mode=DELETE;";
                    if (!string.Equals(command.ExecuteScalar() as string, "delete", StringComparison.OrdinalIgnoreCase))
                        throw new IOException("The destination database journals could not be checkpointed. The database was not replaced.");
                }
                catch (SqliteException exception)
                {
                    throw new IOException("The destination database is in use. Close database clients or stop portable monitors and retry restoration; the database was not replaced.", exception);
                }
                guard = OpenGuard(path);
            }
            else if (!OperatingSystem.IsWindows() && HasSqliteHeader(guard))
            {
                guard.Dispose();
                ProbePosixSqliteLock(path);
                guard = OpenGuard(path);
            }

            if (HasData(path + "-wal") || HasData(path + "-journal"))
                throw new IOException("The destination database has pending journal data. The database was not replaced.");
            File.Delete(path + "-wal");
            File.Delete(path + "-shm");
            File.Delete(path + "-journal");
            return guard;
        }
        catch
        {
            guard.Dispose();
            throw;
        }
    }

    public RetentionResult ApplyRetention(int rawDays, DateTimeOffset nowUtc) =>
        ApplyRetention(rawDays, nowUtc, TimeZoneInfo.Local);

    internal RetentionResult ApplyRetention(int rawDays, DateTimeOffset nowUtc, TimeZoneInfo timeZone, bool onlyIfDue = false)
    {
        if (rawDays is < 1 or > 3660) throw new ArgumentOutOfRangeException(nameof(rawDays));
        var cutoffLocal = TimeZoneInfo.ConvertTime(nowUtc, timeZone).Date.AddDays(-rawDays);
        var cutoff = CalendarPeriods.StartOfDayUtc(cutoffLocal, timeZone);
        var cutoffEpoch = cutoff.ToUnixTimeSeconds();
        var cutoffMs = cutoff.ToUnixTimeMilliseconds();

        using var transaction = connection.BeginTransaction(deferred: false);
        if (onlyIfDue)
        {
            using var due = HistoryCommand(transaction, """
                SELECT EXISTS(SELECT 1 FROM collection_state WHERE id = 1 AND raw_history_from_utc < $cutoff)
                    OR EXISTS(SELECT 1 FROM traffic_minute WHERE minute_epoch < $cutoffEpoch)
                    OR EXISTS(SELECT 1 FROM traffic_zero_span WHERE start_minute_epoch < $cutoffEpoch)
                    OR EXISTS(SELECT 1 FROM collection_sample WHERE captured_epoch_ms < $cutoffMs)
                    OR EXISTS(SELECT 1 FROM collection_gap WHERE start_utc < $cutoff);
                """, ("$cutoff", FormatTimestamp(cutoff)), ("$cutoffEpoch", cutoffEpoch), ("$cutoffMs", cutoffMs));
            if ((long)due.ExecuteScalar()! == 0) return new RetentionResult(0, 0);
        }

        long LocalDayEpoch(long epochSeconds)
        {
            var utc = DateTimeOffset.FromUnixTimeSeconds(epochSeconds);
            var localDay = TimeZoneInfo.ConvertTime(utc, timeZone).Date;
            return CalendarPeriods.StartOfDayUtc(localDay, timeZone).ToUnixTimeSeconds();
        }

        connection.CreateFunction("retention_day_epoch", (long epochSeconds) => LocalDayEpoch(epochSeconds), isDeterministic: true);
        connection.CreateFunction("retention_day_ms", (long epochMs) =>
        {
            var utc = DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
            var localDay = TimeZoneInfo.ConvertTime(utc, timeZone).Date;
            return FormatTimestamp(CalendarPeriods.StartOfDayUtc(localDay, timeZone));
        }, isDeterministic: true);

        // 1. Archive positive traffic minutes.
        int daysWritten;
        using (var archive = connection.CreateCommand())
        {
            archive.Transaction = transaction;
            archive.CommandText = """
                INSERT INTO traffic_archive_day (
                    adapter_key, day_epoch, bytes_received, bytes_sent, interval_seconds,
                    peak_bytes_per_second, longest_interval_seconds)
                SELECT adapter_key, retention_day_epoch(minute_epoch),
                       SUM(bytes_received), SUM(bytes_sent), SUM(interval_seconds),
                       MAX(peak_bytes_per_second), MAX(longest_interval_seconds)
                FROM traffic_minute
                WHERE minute_epoch < $cutoffEpoch
                GROUP BY adapter_key, retention_day_epoch(minute_epoch)
                ON CONFLICT(adapter_key, day_epoch) DO UPDATE SET
                    bytes_received = bytes_received + excluded.bytes_received,
                    bytes_sent = bytes_sent + excluded.bytes_sent,
                    interval_seconds = interval_seconds + excluded.interval_seconds,
                    peak_bytes_per_second = MAX(peak_bytes_per_second, excluded.peak_bytes_per_second),
                    longest_interval_seconds = MAX(longest_interval_seconds, excluded.longest_interval_seconds);
                """;
            archive.Parameters.AddWithValue("$cutoffEpoch", cutoffEpoch);
            daysWritten = archive.ExecuteNonQuery();
        }

        int minutesArchived;
        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM traffic_minute WHERE minute_epoch < $cutoffEpoch;";
            delete.Parameters.AddWithValue("$cutoffEpoch", cutoffEpoch);
            minutesArchived = delete.ExecuteNonQuery();
        }

        // 2. Archive zero-traffic spans (split any span straddling cutoff or sub-hour local midnight).
        var (zeroIntervalsArchived, zeroDaysWritten) = RetainZeroSpans(cutoffEpoch, timeZone, LocalDayEpoch, transaction);
        minutesArchived += zeroIntervalsArchived;
        daysWritten += zeroDaysWritten;

        RetainCollectionHistory(cutoff, transaction);
        transaction.Commit();
        return new RetentionResult(minutesArchived, daysWritten);
    }

    private (int IntervalsArchived, int DaysWritten) RetainZeroSpans(
        long cutoffEpoch,
        TimeZoneInfo timeZone,
        Func<long, long> localDayEpoch,
        SqliteTransaction transaction)
    {
        var intervalsArchived = 0;
        var daysWritten = 0;

        // First split any spans straddling cutoffEpoch (at most 1 per interface).
        var straddling = new List<(long Key, long Start, long End, long Count, double TotalSec, double Longest)>();
        using (var findStraddle = connection.CreateCommand())
        {
            findStraddle.Transaction = transaction;
            findStraddle.CommandText = """
                SELECT adapter_key, start_minute_epoch, end_minute_epoch, interval_count, total_interval_seconds, longest_interval_seconds
                FROM traffic_zero_span
                WHERE start_minute_epoch < $cutoff AND end_minute_epoch >= $cutoff;
                """;
            findStraddle.Parameters.AddWithValue("$cutoff", cutoffEpoch);
            using var reader = findStraddle.ExecuteReader();
            while (reader.Read())
                straddling.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2),
                    reader.GetInt64(3), reader.GetDouble(4), reader.GetDouble(5)));
        }

        foreach (var span in straddling)
        {
            var spanMinutes = (span.End - span.Start) / 60 + 1;
            var beforeCount = spanMinutes == span.Count
                ? (cutoffEpoch - span.Start) / 60
                : Math.Clamp((long)Math.Round(span.Count * ((double)(cutoffEpoch - span.Start) / Math.Max(60, span.End - span.Start + 60))), 1, span.Count - 1);
            var afterCount = span.Count - beforeCount;
            var beforeSec = span.TotalSec * beforeCount / span.Count;
            var afterSec = Math.Max(0, span.TotalSec - beforeSec);

            daysWritten += ArchiveZeroSegment(span.Key, localDayEpoch(span.Start), beforeSec, span.Longest, transaction);
            intervalsArchived += (int)beforeCount;

            using var replace = connection.CreateCommand();
            replace.Transaction = transaction;
            replace.CommandText = """
                DELETE FROM traffic_zero_span WHERE adapter_key = $k AND start_minute_epoch = $oldStart;
                INSERT INTO traffic_zero_span (adapter_key, start_minute_epoch, end_minute_epoch, interval_count, total_interval_seconds, longest_interval_seconds)
                VALUES ($k, $newStart, $end, $count, $sec, $long);
                """;
            replace.Parameters.AddWithValue("$k", span.Key);
            replace.Parameters.AddWithValue("$oldStart", span.Start);
            replace.Parameters.AddWithValue("$newStart", cutoffEpoch);
            replace.Parameters.AddWithValue("$end", span.End);
            replace.Parameters.AddWithValue("$count", afterCount);
            replace.Parameters.AddWithValue("$sec", afterSec);
            replace.Parameters.AddWithValue("$long", span.Longest);
            replace.ExecuteNonQuery();
        }

        // Now archive all spans strictly before cutoffEpoch.
        var hasWholeHourOffset = timeZone.BaseUtcOffset.Minutes == 0 &&
            (!timeZone.SupportsDaylightSavingTime || timeZone.GetAdjustmentRules().All(r => r.DaylightDelta.Minutes == 0));

        if (hasWholeHourOffset)
        {
            // Every UTC-hour-bounded span falls completely within one local calendar day.
            using var countCmd = connection.CreateCommand();
            countCmd.Transaction = transaction;
            countCmd.CommandText = "SELECT COALESCE(SUM(interval_count), 0) FROM traffic_zero_span WHERE end_minute_epoch < $cutoff;";
            countCmd.Parameters.AddWithValue("$cutoff", cutoffEpoch);
            intervalsArchived += Convert.ToInt32(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);

            using var archiveZero = connection.CreateCommand();
            archiveZero.Transaction = transaction;
            archiveZero.CommandText = """
                INSERT INTO traffic_archive_day (
                    adapter_key, day_epoch, bytes_received, bytes_sent, interval_seconds,
                    peak_bytes_per_second, longest_interval_seconds)
                SELECT adapter_key, retention_day_epoch(start_minute_epoch),
                       0, 0, SUM(total_interval_seconds),
                       0.0, MAX(longest_interval_seconds)
                FROM traffic_zero_span
                WHERE end_minute_epoch < $cutoff
                GROUP BY adapter_key, retention_day_epoch(start_minute_epoch)
                ON CONFLICT(adapter_key, day_epoch) DO UPDATE SET
                    interval_seconds = interval_seconds + excluded.interval_seconds,
                    longest_interval_seconds = MAX(longest_interval_seconds, excluded.longest_interval_seconds);
                DELETE FROM traffic_zero_span WHERE end_minute_epoch < $cutoff;
                """;
            archiveZero.Parameters.AddWithValue("$cutoff", cutoffEpoch);
            daysWritten += archiveZero.ExecuteNonQuery();
        }
        else
        {
            // Sub-hour offset timezones (e.g., UTC+05:30): split any span straddling local midnight.
            var rows = new List<(long Key, long Start, long End, long Count, double TotalSec, double Longest)>();
            using (var readCmd = connection.CreateCommand())
            {
                readCmd.Transaction = transaction;
                readCmd.CommandText = """
                    SELECT adapter_key, start_minute_epoch, end_minute_epoch, interval_count, total_interval_seconds, longest_interval_seconds
                    FROM traffic_zero_span WHERE end_minute_epoch < $cutoff;
                    """;
                readCmd.Parameters.AddWithValue("$cutoff", cutoffEpoch);
                using var reader = readCmd.ExecuteReader();
                while (reader.Read())
                    rows.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2),
                        reader.GetInt64(3), reader.GetDouble(4), reader.GetDouble(5)));
            }

            foreach (var span in rows)
            {
                var startDay = localDayEpoch(span.Start);
                var endDay = localDayEpoch(span.End);
                if (startDay == endDay)
                {
                    daysWritten += ArchiveZeroSegment(span.Key, startDay, span.TotalSec, span.Longest, transaction);
                }
                else
                {
                    var nextDayStart = CalendarPeriods.StartOfDayUtc(
                        TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(span.Start), timeZone).Date.AddDays(1),
                        timeZone).ToUnixTimeSeconds();
                    var beforeCount = Math.Clamp((nextDayStart - span.Start) / 60, 1, span.Count - 1);
                    var beforeSec = span.TotalSec * beforeCount / span.Count;
                    var afterSec = Math.Max(0, span.TotalSec - beforeSec);
                    daysWritten += ArchiveZeroSegment(span.Key, startDay, beforeSec, span.Longest, transaction);
                    daysWritten += ArchiveZeroSegment(span.Key, endDay, afterSec, span.Longest, transaction);
                }
                intervalsArchived += (int)span.Count;
            }

            using var delCmd = connection.CreateCommand();
            delCmd.Transaction = transaction;
            delCmd.CommandText = "DELETE FROM traffic_zero_span WHERE end_minute_epoch < $cutoff;";
            delCmd.Parameters.AddWithValue("$cutoff", cutoffEpoch);
            delCmd.ExecuteNonQuery();
        }

        return (intervalsArchived, daysWritten);
    }

    private int ArchiveZeroSegment(long adapterKey, long dayEpoch, double seconds, double longest, SqliteTransaction transaction)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO traffic_archive_day (
                adapter_key, day_epoch, bytes_received, bytes_sent, interval_seconds,
                peak_bytes_per_second, longest_interval_seconds)
            VALUES ($k, $d, 0, 0, $sec, 0.0, $long)
            ON CONFLICT(adapter_key, day_epoch) DO UPDATE SET
                interval_seconds = interval_seconds + excluded.interval_seconds,
                longest_interval_seconds = MAX(longest_interval_seconds, excluded.longest_interval_seconds);
            """;
        cmd.Parameters.AddWithValue("$k", adapterKey);
        cmd.Parameters.AddWithValue("$d", dayEpoch);
        cmd.Parameters.AddWithValue("$sec", seconds);
        cmd.Parameters.AddWithValue("$long", longest);
        return cmd.ExecuteNonQuery();
    }

    public void Vacuum()
    {
        using var command = connection.CreateCommand();
        command.CommandText = "VACUUM;";
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        connection.Dispose();
    }

    internal int ReadSchemaVersion() => TrafficDatabaseSchema.ReadVersion(connection);

    private (long AdapterKey, long Received, long Sent, DateTimeOffset LastSeen, string Type)? ReadState(string interfaceId, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT adapter_key, last_received, last_sent, last_seen_utc, type
            FROM adapter_state
            WHERE interface_id = $interfaceId;
            """;
        command.Parameters.AddWithValue("$interfaceId", interfaceId);

        using var reader = command.ExecuteReader();
        return reader.Read()
            ? (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2),
                ParseTimestamp(reader.GetString(3)), reader.GetString(4))
            : null;
    }

    private long EnsureAdapterKey(NetworkInterfaceSnapshot snapshot, SqliteTransaction transaction)
    {
        using var nextCmd = connection.CreateCommand();
        nextCmd.Transaction = transaction;
        nextCmd.CommandText = "SELECT COALESCE(MAX(adapter_key), 0) + 1 FROM adapter_state;";
        var nextKey = Convert.ToInt64(nextCmd.ExecuteScalar(), CultureInfo.InvariantCulture);

        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO adapter_state (
                interface_id, adapter_key, name, description, type, last_received, last_sent, last_seen_utc, last_observed_active)
            VALUES ($id, $key, $name, $description, $type, $received, $sent, $seen, 1);
            """;
        insert.Parameters.AddWithValue("$id", snapshot.Id);
        insert.Parameters.AddWithValue("$key", nextKey);
        insert.Parameters.AddWithValue("$name", snapshot.Name);
        insert.Parameters.AddWithValue("$description", snapshot.Description);
        insert.Parameters.AddWithValue("$type", snapshot.Type);
        insert.Parameters.AddWithValue("$received", snapshot.BytesReceived);
        insert.Parameters.AddWithValue("$sent", snapshot.BytesSent);
        insert.Parameters.AddWithValue("$seen", FormatTimestamp(snapshot.CapturedAt));
        insert.ExecuteNonQuery();
        return nextKey;
    }

    private void WriteState(NetworkInterfaceSnapshot snapshot, long adapterKey, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE adapter_state SET
                name = $name,
                description = $description,
                type = $type,
                last_received = $received,
                last_sent = $sent,
                last_seen_utc = $seen,
                last_observed_active = 1
            WHERE interface_id = $id AND adapter_key = $key;
            """;
        command.Parameters.AddWithValue("$id", snapshot.Id);
        command.Parameters.AddWithValue("$key", adapterKey);
        command.Parameters.AddWithValue("$name", snapshot.Name);
        command.Parameters.AddWithValue("$description", snapshot.Description);
        command.Parameters.AddWithValue("$type", snapshot.Type);
        command.Parameters.AddWithValue("$received", snapshot.BytesReceived);
        command.Parameters.AddWithValue("$sent", snapshot.BytesSent);
        command.Parameters.AddWithValue("$seen", FormatTimestamp(snapshot.CapturedAt));
        command.ExecuteNonQuery();
    }

    private void AddPositiveMeasurement(
        long adapterKey,
        DateTimeOffset capturedAt,
        long received,
        long sent,
        double intervalSeconds,
        SqliteTransaction transaction)
    {
        var minuteEpoch = TrafficDatabaseSchema.FloorToMinuteEpoch(capturedAt);
        var carriedSeconds = ConsumeTrailingZeroMinute(adapterKey, minuteEpoch, out var carriedLongest, transaction);
        var totalSeconds = intervalSeconds + carriedSeconds;
        var longest = Math.Max(intervalSeconds, carriedLongest);
        var peakBytesPerSecond = (received + sent) / Math.Max(1, intervalSeconds);

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO traffic_minute (
                adapter_key, minute_epoch, bytes_received, bytes_sent, interval_seconds,
                peak_bytes_per_second, longest_interval_seconds)
            VALUES ($key, $minute, $received, $sent, $intervalSeconds, $peak, $longest)
            ON CONFLICT(adapter_key, minute_epoch) DO UPDATE SET
                bytes_received = bytes_received + excluded.bytes_received,
                bytes_sent = bytes_sent + excluded.bytes_sent,
                interval_seconds = interval_seconds + excluded.interval_seconds,
                peak_bytes_per_second = MAX(peak_bytes_per_second, excluded.peak_bytes_per_second),
                longest_interval_seconds = MAX(longest_interval_seconds, excluded.longest_interval_seconds);
            """;
        command.Parameters.AddWithValue("$key", adapterKey);
        command.Parameters.AddWithValue("$minute", minuteEpoch);
        command.Parameters.AddWithValue("$received", received);
        command.Parameters.AddWithValue("$sent", sent);
        command.Parameters.AddWithValue("$intervalSeconds", totalSeconds);
        command.Parameters.AddWithValue("$peak", peakBytesPerSecond);
        command.Parameters.AddWithValue("$longest", longest);
        command.ExecuteNonQuery();
    }

    private double ConsumeTrailingZeroMinute(
        long adapterKey,
        long minuteEpoch,
        out double carriedLongest,
        SqliteTransaction transaction)
    {
        carriedLongest = 0;
        using var find = connection.CreateCommand();
        find.Transaction = transaction;
        find.CommandText = """
            SELECT start_minute_epoch, end_minute_epoch, interval_count, total_interval_seconds, longest_interval_seconds
            FROM traffic_zero_span
            WHERE adapter_key = $key AND end_minute_epoch = $minute
            ORDER BY start_minute_epoch DESC LIMIT 1;
            """;
        find.Parameters.AddWithValue("$key", adapterKey);
        find.Parameters.AddWithValue("$minute", minuteEpoch);

        long start, end, count;
        double totalSec, longest;
        using (var reader = find.ExecuteReader())
        {
            if (!reader.Read()) return 0;
            start = reader.GetInt64(0);
            end = reader.GetInt64(1);
            count = reader.GetInt64(2);
            totalSec = reader.GetDouble(3);
            longest = reader.GetDouble(4);
        }

        if (start == end)
        {
            using var del = connection.CreateCommand();
            del.Transaction = transaction;
            del.CommandText = "DELETE FROM traffic_zero_span WHERE adapter_key = $key AND start_minute_epoch = $start;";
            del.Parameters.AddWithValue("$key", adapterKey);
            del.Parameters.AddWithValue("$start", start);
            del.ExecuteNonQuery();
            carriedLongest = longest;
            return totalSec;
        }

        // Remove the single trailing minute from the contiguous span.
        var removedSec = totalSec / count;
        using var upd = connection.CreateCommand();
        upd.Transaction = transaction;
        upd.CommandText = """
            UPDATE traffic_zero_span SET
                end_minute_epoch = $newEnd,
                interval_count = $newCount,
                total_interval_seconds = $newTotal
            WHERE adapter_key = $key AND start_minute_epoch = $start;
            """;
        upd.Parameters.AddWithValue("$newEnd", end - 60);
        upd.Parameters.AddWithValue("$newCount", count - 1);
        upd.Parameters.AddWithValue("$newTotal", Math.Max(0, totalSec - removedSec));
        upd.Parameters.AddWithValue("$key", adapterKey);
        upd.Parameters.AddWithValue("$start", start);
        upd.ExecuteNonQuery();
        carriedLongest = removedSec;
        return removedSec;
    }

    private void AddZeroMeasurement(
        long adapterKey,
        DateTimeOffset capturedAt,
        double intervalSeconds,
        SqliteTransaction transaction)
    {
        var minuteEpoch = TrafficDatabaseSchema.FloorToMinuteEpoch(capturedAt);

        // If a positive row already exists for this minute, keep it positive and fold in the duration.
        using (var updatePos = connection.CreateCommand())
        {
            updatePos.Transaction = transaction;
            updatePos.CommandText = """
                UPDATE traffic_minute SET
                    interval_seconds = interval_seconds + $sec,
                    longest_interval_seconds = MAX(longest_interval_seconds, $sec)
                WHERE adapter_key = $key AND minute_epoch = $minute;
                """;
            updatePos.Parameters.AddWithValue("$sec", intervalSeconds);
            updatePos.Parameters.AddWithValue("$key", adapterKey);
            updatePos.Parameters.AddWithValue("$minute", minuteEpoch);
            if (updatePos.ExecuteNonQuery() > 0) return;
        }

        // Check the latest zero span for this adapter to see if we can extend it in-place.
        using (var find = connection.CreateCommand())
        {
            find.Transaction = transaction;
            find.CommandText = """
                SELECT start_minute_epoch, end_minute_epoch, interval_count, total_interval_seconds, longest_interval_seconds
                FROM traffic_zero_span
                WHERE adapter_key = $key
                ORDER BY start_minute_epoch DESC LIMIT 1;
                """;
            find.Parameters.AddWithValue("$key", adapterKey);
            using var reader = find.ExecuteReader();
            if (reader.Read())
            {
                var start = reader.GetInt64(0);
                var end = reader.GetInt64(1);
                var count = reader.GetInt64(2);
                var totalSec = reader.GetDouble(3);
                var longest = reader.GetDouble(4);
                reader.Close();

                if (start == minuteEpoch && end == minuteEpoch)
                {
                    using var updSame = connection.CreateCommand();
                    updSame.Transaction = transaction;
                    updSame.CommandText = """
                        UPDATE traffic_zero_span SET
                            total_interval_seconds = total_interval_seconds + $sec,
                            longest_interval_seconds = MAX(longest_interval_seconds, $sec)
                        WHERE adapter_key = $key AND start_minute_epoch = $start;
                        """;
                    updSame.Parameters.AddWithValue("$sec", intervalSeconds);
                    updSame.Parameters.AddWithValue("$key", adapterKey);
                    updSame.Parameters.AddWithValue("$start", start);
                    updSame.ExecuteNonQuery();
                    return;
                }

                if (TrafficDatabaseSchema.CanExtendZeroSpan(start, end, count, totalSec, longest, minuteEpoch, intervalSeconds, intervalSeconds))
                {
                    using var extend = connection.CreateCommand();
                    extend.Transaction = transaction;
                    extend.CommandText = """
                        UPDATE traffic_zero_span SET
                            end_minute_epoch = $newEnd,
                            interval_count = interval_count + 1,
                            total_interval_seconds = total_interval_seconds + $sec,
                            longest_interval_seconds = MAX(longest_interval_seconds, $sec)
                        WHERE adapter_key = $key AND start_minute_epoch = $start;
                        """;
                    extend.Parameters.AddWithValue("$newEnd", minuteEpoch);
                    extend.Parameters.AddWithValue("$sec", intervalSeconds);
                    extend.Parameters.AddWithValue("$key", adapterKey);
                    extend.Parameters.AddWithValue("$start", start);
                    extend.ExecuteNonQuery();
                    return;
                }
            }
        }

        // Start a new zero span (isolated gap, new UTC hour, or first zero interval).
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO traffic_zero_span (
                adapter_key, start_minute_epoch, end_minute_epoch, interval_count,
                total_interval_seconds, longest_interval_seconds)
            VALUES ($key, $minute, $minute, 1, $sec, $sec)
            ON CONFLICT(adapter_key, start_minute_epoch) DO UPDATE SET
                total_interval_seconds = total_interval_seconds + excluded.total_interval_seconds,
                longest_interval_seconds = MAX(longest_interval_seconds, excluded.longest_interval_seconds);
            """;
        insert.Parameters.AddWithValue("$key", adapterKey);
        insert.Parameters.AddWithValue("$minute", minuteEpoch);
        insert.Parameters.AddWithValue("$sec", intervalSeconds);
        insert.ExecuteNonQuery();
    }

    private static bool HasIdentityTypeChanged(string previousType, string currentType)
    {
        if (string.IsNullOrWhiteSpace(previousType) || string.IsNullOrWhiteSpace(currentType)) return false;
        if (string.Equals(previousType, currentType, StringComparison.OrdinalIgnoreCase)) return false;
        return previousType is "Loopback" or "Tunnel" || currentType is "Loopback" or "Tunnel";
    }

    private static string FormatTimestamp(DateTimeOffset value)
    {
        return value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    }
}

public sealed record DatabaseCheckResult(bool IsHealthy, IReadOnlyList<string> Messages);
public sealed record DatabaseRestoreResult(string DatabasePath, string? PreviousDatabaseBackupPath);
public sealed record RetentionResult(int RawMinutesArchived, int DailyRowsWritten);
