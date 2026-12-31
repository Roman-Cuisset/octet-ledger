using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;

namespace OctetLedger.Core;

public enum TrafficAggregationGranularity
{
    Hour,
    Day,
    Week,
    Month,
    Total
}

public sealed record TrafficQueryFilter(
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null,
    IReadOnlyList<string>? InterfaceIds = null,
    bool IncludeDailyArchives = true,
    bool IncludeZeroTraffic = true);

public sealed record TrafficPage<T>(
    IReadOnlyList<T> Items,
    string? NextCursor,
    bool HasMore);

public sealed record TrafficHistoryBounds(
    DateTimeOffset? FirstTrafficUtc,
    DateTimeOffset? LastTrafficUtc,
    DateTimeOffset? FirstRawMinuteUtc,
    DateTimeOffset? LastRawMinuteUtc,
    DateTimeOffset? FirstArchiveDayUtc,
    DateTimeOffset? LastArchiveDayUtc,
    DateTimeOffset? TrackingStartedUtc,
    DateTimeOffset? RawHistoryFromUtc,
    DateTimeOffset? LastCollectionUtc);

public sealed record TrafficInterfaceSummary(
    string InterfaceId,
    string Name,
    string Description,
    string Type,
    DateTimeOffset LastSeenUtc,
    bool LastObservedActive);

public sealed record CollectionStatusSnapshot(
    DateTimeOffset? LastSuccessUtc,
    DateTimeOffset? TrackingStartedUtc,
    DateTimeOffset? RawHistoryFromUtc,
    int TrackedInterfaces,
    int ActiveInterfaces,
    bool HasOngoingGap,
    IReadOnlyList<CollectionGap> OngoingGaps);

public sealed record TrafficStorageStatistics(
    string DatabasePath,
    long DatabaseBytes,
    long WalBytes,
    long ShmBytes,
    long PageSize,
    long PageCount,
    long FreePageCount,
    long ActiveMinuteRows,
    long ZeroSpanRows,
    long ZeroIntervalsCovered,
    long ArchiveDayRows,
    long CollectionSampleRows,
    long CollectionGapRows,
    long CollectionArchiveDayRows,
    int TrackedInterfaces,
    int SchemaVersion);

public sealed record MaintenanceResult(
    bool CheckpointPerformed,
    int WalPagesTotal,
    int WalPagesCheckpointed,
    bool OptimizePerformed);

public sealed partial class TrafficStore
{
    private const int SqliteInterruptErrorCode = 9;

    /// <summary>Returns the earliest timestamp with recorded traffic or measured zero coverage using indexed MIN probes.</summary>
    public DateTimeOffset? GetFirstAvailableDateUtc(bool includeDailyArchives = true)
    {
        var bounds = GetHistoryBounds();
        return includeDailyArchives ? bounds.FirstTrafficUtc : bounds.FirstRawMinuteUtc;
    }

    /// <summary>Returns the latest timestamp with recorded traffic or measured zero coverage using indexed MAX probes.</summary>
    public DateTimeOffset? GetLastAvailableDateUtc(bool includeDailyArchives = true)
    {
        var bounds = GetHistoryBounds();
        return includeDailyArchives ? bounds.LastTrafficUtc : bounds.LastRawMinuteUtc;
    }

    /// <summary>Returns raw, archived, combined, and collection-coverage date bounds in a single indexed round-trip.</summary>
    public TrafficHistoryBounds GetHistoryBounds()
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                (SELECT MIN(minute_epoch) FROM traffic_minute),
                (SELECT MAX(minute_epoch) FROM traffic_minute),
                (SELECT MIN(start_minute_epoch) FROM traffic_zero_span),
                (SELECT MAX(end_minute_epoch) FROM traffic_zero_span),
                (SELECT MIN(day_epoch) FROM traffic_archive_day),
                (SELECT MAX(day_epoch) FROM traffic_archive_day),
                (SELECT tracking_started_utc FROM collection_state WHERE id = 1),
                (SELECT raw_history_from_utc FROM collection_state WHERE id = 1),
                (SELECT last_success_utc FROM collection_state WHERE id = 1);
            """;

        using var reader = command.ExecuteReader();
        reader.Read();

        var minPos = reader.IsDBNull(0) ? (long?)null : reader.GetInt64(0);
        var maxPos = reader.IsDBNull(1) ? (long?)null : reader.GetInt64(1);
        var minZero = reader.IsDBNull(2) ? (long?)null : reader.GetInt64(2);
        var maxZero = reader.IsDBNull(3) ? (long?)null : reader.GetInt64(3);
        var minArch = reader.IsDBNull(4) ? (long?)null : reader.GetInt64(4);
        var maxArch = reader.IsDBNull(5) ? (long?)null : reader.GetInt64(5);

        var firstRaw = MinNullable(minPos, minZero);
        var lastRaw = MaxNullable(maxPos, maxZero);
        var firstAll = MinNullable(firstRaw, minArch);
        var lastAll = MaxNullable(lastRaw, maxArch);

        return new TrafficHistoryBounds(
            firstAll is null ? null : DateTimeOffset.FromUnixTimeSeconds(firstAll.Value),
            lastAll is null ? null : DateTimeOffset.FromUnixTimeSeconds(lastAll.Value),
            firstRaw is null ? null : DateTimeOffset.FromUnixTimeSeconds(firstRaw.Value),
            lastRaw is null ? null : DateTimeOffset.FromUnixTimeSeconds(lastRaw.Value),
            minArch is null ? null : DateTimeOffset.FromUnixTimeSeconds(minArch.Value),
            maxArch is null ? null : DateTimeOffset.FromUnixTimeSeconds(maxArch.Value),
            reader.IsDBNull(6) ? null : ParseTimestamp(reader.GetString(6)),
            reader.IsDBNull(7) ? null : ParseTimestamp(reader.GetString(7)),
            reader.IsDBNull(8) ? null : ParseTimestamp(reader.GetString(8)));
    }

    /// <summary>Lists all registered network interfaces known to this database without scanning traffic rows.</summary>
    public IReadOnlyList<TrafficInterfaceSummary> ListInterfaces()
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT interface_id, name, description, type, last_seen_utc, last_observed_active
            FROM adapter_state
            ORDER BY name, interface_id;
            """;

        using var reader = command.ExecuteReader();
        var results = new List<TrafficInterfaceSummary>();
        while (reader.Read())
        {
            results.Add(new TrafficInterfaceSummary(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                ParseTimestamp(reader.GetString(4)),
                reader.GetInt32(5) != 0));
        }
        return results;
    }

    /// <summary>Returns a fast snapshot of collection state and any ongoing open gaps without scanning sample history.</summary>
    public CollectionStatusSnapshot GetCollectionStatus()
    {
        DateTimeOffset? started = null;
        DateTimeOffset? last = null;
        DateTimeOffset? rawFrom = null;
        int tracked = 0;
        int active = 0;

        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                SELECT
                    (SELECT tracking_started_utc FROM collection_state WHERE id = 1),
                    (SELECT last_success_utc FROM collection_state WHERE id = 1),
                    (SELECT raw_history_from_utc FROM collection_state WHERE id = 1),
                    (SELECT COUNT(*) FROM adapter_state),
                    (SELECT COUNT(*) FROM adapter_state WHERE last_observed_active = 1);
                """;
            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                started = reader.IsDBNull(0) ? null : ParseTimestamp(reader.GetString(0));
                last = reader.IsDBNull(1) ? null : ParseTimestamp(reader.GetString(1));
                rawFrom = reader.IsDBNull(2) ? null : ParseTimestamp(reader.GetString(2));
                tracked = reader.GetInt32(3);
                active = reader.GetInt32(4);
            }
        }

        var ongoing = new List<CollectionGap>();
        using (var gapsCmd = connection.CreateCommand())
        {
            gapsCmd.CommandText = """
                SELECT start_utc, end_utc, reason, interface_id, interface_name
                FROM collection_gap
                WHERE end_utc IS NULL
                ORDER BY start_utc;
                """;
            using var reader = gapsCmd.ExecuteReader();
            while (reader.Read())
            {
                ongoing.Add(new CollectionGap(
                    ParseTimestamp(reader.GetString(0)),
                    null,
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4)));
            }
        }

        return new CollectionStatusSnapshot(last, started, rawFrom, tracked, active, ongoing.Count > 0, ongoing);
    }

    /// <summary>Returns explicit unmeasured periods, interruptions, resets, and unknown coverage ranges within [fromUtc, toUtc).</summary>
    public IReadOnlyList<CollectionGap> ReadUnmeasuredPeriods(
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        string? interfaceId = null,
        CancellationToken cancellationToken = default) =>
        ReadUnmeasuredPeriods(fromUtc, toUtc, interfaceId, null, cancellationToken);

    private CollectionGap[] ReadUnmeasuredPeriods(DateTimeOffset fromUtc, DateTimeOffset toUtc,
        string? interfaceId, SqliteTransaction? transaction, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(toUtc, fromUtc);
        cancellationToken.ThrowIfCancellationRequested();

        DateTimeOffset? started = null;
        DateTimeOffset? last = null;
        DateTimeOffset? rawFrom = null;
        using (var state = HistoryCommand(transaction, "SELECT tracking_started_utc, last_success_utc, raw_history_from_utc FROM collection_state WHERE id = 1;"))
        using (var reader = state.ExecuteReader())
        {
            if (reader.Read())
            {
                started = ParseTimestamp(reader.GetString(0));
                last = ParseTimestamp(reader.GetString(1));
                rawFrom = ParseTimestamp(reader.GetString(2));
            }
        }

        return ReadStoredGaps(fromUtc, toUtc, interfaceId, started, rawFrom, last, cancellationToken, transaction);
    }

    /// <summary>Reads traffic buckets matching the bounded filter, with explicit cancellation support.</summary>
    public IReadOnlyList<TrafficBucket> ReadBucketsRange(
        TrafficQueryFilter filter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        cancellationToken.ThrowIfCancellationRequested();

        var adapters = ResolveAdapters(filter.InterfaceIds, out var matchedKeys);
        if (filter.InterfaceIds is { Count: > 0 } && matchedKeys.Count == 0)
            return [];

        var (fromEpoch, toEpoch) = ExtractEpochBounds(filter);
        using var command = BuildBucketCommand(fromEpoch, toEpoch, matchedKeys, filter.IncludeDailyArchives, filter.IncludeZeroTraffic, cursor: null, limit: null);
        using var registration = cancellationToken.Register(static state => ((SqliteCommand)state!).Cancel(), command);

        var buckets = new List<TrafficBucket>();
        try
        {
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                buckets.Add(ReadBucketRow(reader, adapters, fromEpoch, toEpoch));
            }
        }
        catch (SqliteException ex) when (cancellationToken.IsCancellationRequested && ex.SqliteErrorCode == SqliteInterruptErrorCode)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        return buckets;
    }

    /// <summary>Reads a deterministic keyset-paginated slice of buckets ordered by (minute_epoch DESC, adapter_key ASC).</summary>
    public TrafficPage<TrafficBucket> ReadBucketsPage(
        TrafficQueryFilter filter,
        int pageSize,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, 100_000);
        cancellationToken.ThrowIfCancellationRequested();

        var parsedCursor = cursor is null ? ((long Epoch, long AdapterKey)?)null : ParseCursor(cursor);
        var adapters = ResolveAdapters(filter.InterfaceIds, out var matchedKeys);
        if (filter.InterfaceIds is { Count: > 0 } && matchedKeys.Count == 0)
            return new TrafficPage<TrafficBucket>([], null, false);

        var (fromEpoch, toEpoch) = ExtractEpochBounds(filter);
        using var command = BuildBucketCommand(fromEpoch, toEpoch, matchedKeys, filter.IncludeDailyArchives, filter.IncludeZeroTraffic, parsedCursor, pageSize + 1);
        using var registration = cancellationToken.Register(static state => ((SqliteCommand)state!).Cancel(), command);

        var items = new List<TrafficBucket>(Math.Min(pageSize, 1024));
        long lastEpoch = 0;
        long lastKey = 0;
        var hasMore = false;

        try
        {
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (items.Count == pageSize)
                {
                    hasMore = true;
                    break;
                }
                lastKey = reader.GetInt64(0);
                lastEpoch = reader.GetInt64(1);
                items.Add(ReadBucketRow(reader, adapters, fromEpoch, toEpoch));
            }
        }
        catch (SqliteException ex) when (cancellationToken.IsCancellationRequested && ex.SqliteErrorCode == SqliteInterruptErrorCode)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        var nextCursor = hasMore ? FormatCursor(lastEpoch, lastKey) : null;
        return new TrafficPage<TrafficBucket>(items, nextCursor, hasMore);
    }

    /// <summary>Streams buckets progressively without loading the entire result set into memory. Always disposes SQLite resources on cancel or early break.</summary>
    public async IAsyncEnumerable<TrafficBucket> StreamBucketsAsync(
        TrafficQueryFilter filter,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        cancellationToken.ThrowIfCancellationRequested();

        var adapters = ResolveAdapters(filter.InterfaceIds, out var matchedKeys);
        if (filter.InterfaceIds is { Count: > 0 } && matchedKeys.Count == 0)
            yield break;

        var (fromEpoch, toEpoch) = ExtractEpochBounds(filter);
        using var command = BuildBucketCommand(fromEpoch, toEpoch, matchedKeys, filter.IncludeDailyArchives, filter.IncludeZeroTraffic, cursor: null, limit: null);
        using var registration = cancellationToken.Register(static state => ((SqliteCommand)state!).Cancel(), command);

        SqliteDataReader? reader = null;
        try
        {
            reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (true)
            {
                bool hasRow;
                try
                {
                    hasRow = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (SqliteException ex) when (cancellationToken.IsCancellationRequested && ex.SqliteErrorCode == SqliteInterruptErrorCode)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
                if (!hasRow) break;
                yield return ReadBucketRow(reader, adapters, fromEpoch, toEpoch);
            }
        }
        finally
        {
            if (reader is not null)
                await reader.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Executes SQL-backed period aggregations directly against SQLite indexes without materializing raw buckets in memory.</summary>
    public IReadOnlyList<TrafficReportRow> QueryAggregated(
        TrafficAggregationGranularity granularity,
        TrafficQueryFilter filter,
        TimeZoneInfo? timeZone = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return QueryAggregatedInternal(granularity, filter, timeZone ?? TimeZoneInfo.Local, DateTimeOffset.UtcNow, cancellationToken);
    }

    /// <summary>Returns detailed physical file sizes, page utilization, and logical row counts for diagnostics and benchmarks.</summary>
    public TrafficStorageStatistics GetStorageStatistics()
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT
                (SELECT page_size FROM pragma_page_size),
                (SELECT page_count FROM pragma_page_count),
                (SELECT freelist_count FROM pragma_freelist_count),
                (SELECT COUNT(*) FROM traffic_minute),
                (SELECT COUNT(*) FROM traffic_zero_span),
                (SELECT COALESCE(SUM(interval_count), 0) FROM traffic_zero_span),
                (SELECT COUNT(*) FROM traffic_archive_day),
                (SELECT COUNT(*) FROM collection_sample),
                (SELECT COUNT(*) FROM collection_gap),
                (SELECT COUNT(*) FROM collection_archive_day),
                (SELECT COUNT(*) FROM adapter_state),
                (SELECT user_version FROM pragma_user_version);
            """;
        using var reader = cmd.ExecuteReader();
        reader.Read();

        var dbBytes = File.Exists(DatabasePath) ? new FileInfo(DatabasePath).Length : 0;
        var walBytes = File.Exists(DatabasePath + "-wal") ? new FileInfo(DatabasePath + "-wal").Length : 0;
        var shmBytes = File.Exists(DatabasePath + "-shm") ? new FileInfo(DatabasePath + "-shm").Length : 0;

        return new TrafficStorageStatistics(
            DatabasePath,
            dbBytes,
            walBytes,
            shmBytes,
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            reader.GetInt64(5),
            reader.GetInt64(6),
            reader.GetInt64(7),
            reader.GetInt64(8),
            reader.GetInt64(9),
            reader.GetInt32(10),
            reader.GetInt32(11));
    }

    /// <summary>Performs lightweight, non-blocking SQLite maintenance (passive WAL checkpoint if WAL mode is active, and PRAGMA optimize). Does not run VACUUM.</summary>
    public MaintenanceResult RunMaintenance(bool checkpointWal = true, bool optimize = true)
    {
        var checkpointPerformed = false;
        var walTotal = 0;
        var walCheckpointed = 0;

        if (checkpointWal)
        {
            string? mode;
            using (var modeCmd = connection.CreateCommand())
            {
                modeCmd.CommandText = "PRAGMA journal_mode;";
                mode = modeCmd.ExecuteScalar() as string;
            }
            if (string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
            {
                using var cpCmd = connection.CreateCommand();
                cpCmd.CommandText = "PRAGMA wal_checkpoint(PASSIVE);";
                using var reader = cpCmd.ExecuteReader();
                if (reader.Read())
                {
                    checkpointPerformed = true;
                    walTotal = reader.GetInt32(1);
                    walCheckpointed = reader.GetInt32(2);
                }
            }
        }

        if (optimize)
        {
            using var optCmd = connection.CreateCommand();
            optCmd.CommandText = "PRAGMA optimize;";
            optCmd.ExecuteNonQuery();
        }

        return new MaintenanceResult(checkpointPerformed, walTotal, walCheckpointed, optimize);
    }

    internal IReadOnlyList<string> ExplainQueryPlan(string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"EXPLAIN QUERY PLAN {sql}";
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        using var reader = cmd.ExecuteReader();
        var lines = new List<string>();
        while (reader.Read())
            lines.Add(reader.GetString(3));
        return lines;
    }

    private TrafficReportRow[] QueryAggregatedInternal(
        TrafficAggregationGranularity granularity,
        TrafficQueryFilter filter,
        TimeZoneInfo timeZone,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var adapters = ResolveAdapters(filter.InterfaceIds, out var matchedKeys);
        if (filter.InterfaceIds is { Count: > 0 } && matchedKeys.Count == 0)
            return [];

        if (granularity == TrafficAggregationGranularity.Total)
            return QueryTotalAggregated(adapters, matchedKeys, filter, nowUtc, cancellationToken);

        var (fromEpoch, toEpoch) = ExtractEpochBounds(filter);
        var includeArchives = filter.IncludeDailyArchives && granularity != TrafficAggregationGranularity.Hour;
        var periodCache = new Dictionary<long, string>();

        string PeriodKey(long epochSeconds)
        {
            if (periodCache.TryGetValue(epochSeconds, out var cached)) return cached;
            var local = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(epochSeconds), timeZone);
            var key = granularity switch
            {
                TrafficAggregationGranularity.Hour => local.ToString("yyyy-MM-dd HH:00 zzz", CultureInfo.InvariantCulture),
                TrafficAggregationGranularity.Day => local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                TrafficAggregationGranularity.Week => StartOfWeek(local.Date).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                TrafficAggregationGranularity.Month => local.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                _ => "all-time"
            };
            periodCache[epochSeconds] = key;
            return key;
        }

        // Accumulate directly from a forward-only SQLite reader into compact per-(period, adapter) totals.
        var groups = new Dictionary<(string Period, long Key), AggregateAccumulator>();
        void Accumulate(long adapterKey, string period, long rx, long tx, double peak, double longest, bool isArchive)
        {
            var gKey = (period, adapterKey);
            groups.TryGetValue(gKey, out var acc);
            acc.BytesReceived += rx;
            acc.BytesSent += tx;
            if (peak > acc.PeakBytesPerSecond) acc.PeakBytesPerSecond = peak;
            if (longest > acc.LongestIntervalSeconds) acc.LongestIntervalSeconds = longest;
            if (isArchive) acc.HasArchive = true;
            else acc.HasRaw = true;
            groups[gKey] = acc;
        }

        // Pre-aggregate positive rows in SQL using hourly buckets when timezone can cross UTC day boundaries,
        // or daily buckets when strictly UTC.
        var minSql = BuildKeyFilter(matchedKeys, "adapter_key");
        var wherePos = BuildRangeWhere("minute_epoch", fromEpoch, toEpoch, minSql);
        var isPureUtc = timeZone.BaseUtcOffset == TimeSpan.Zero && !timeZone.SupportsDaylightSavingTime;
        var bucketDiv = granularity == TrafficAggregationGranularity.Hour || !isPureUtc ? 3600 : 86400;

        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT adapter_key, (minute_epoch / {bucketDiv}) * {bucketDiv} AS bucket_epoch,
                       SUM(bytes_received), SUM(bytes_sent),
                       MAX(peak_bytes_per_second), MAX(longest_interval_seconds)
                FROM traffic_minute
                {wherePos}
                GROUP BY adapter_key, bucket_epoch;
                """;
            BindRangeAndKeys(cmd, fromEpoch, toEpoch, matchedKeys);
            using var reg = cancellationToken.Register(static state => ((SqliteCommand)state!).Cancel(), cmd);
            try
            {
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var key = reader.GetInt64(0);
                    var bucketEpoch = reader.GetInt64(1);
                    Accumulate(key, PeriodKey(bucketEpoch), reader.GetInt64(2), reader.GetInt64(3), reader.GetDouble(4), reader.GetDouble(5), isArchive: false);
                }
            }
            catch (SqliteException ex) when (cancellationToken.IsCancellationRequested && ex.SqliteErrorCode == SqliteInterruptErrorCode)
            {
                throw new OperationCanceledException(cancellationToken);
            }
        }

        if (filter.IncludeZeroTraffic)
        {
            var whereZero = BuildZeroRangeWhere(fromEpoch, toEpoch, minSql);
            using var zCmd = connection.CreateCommand();
            zCmd.CommandText = $"""
                SELECT adapter_key, start_minute_epoch, end_minute_epoch, longest_interval_seconds
                FROM traffic_zero_span
                {whereZero};
                """;
            BindRangeAndKeys(zCmd, fromEpoch, toEpoch, matchedKeys);
            using var reg = cancellationToken.Register(static state => ((SqliteCommand)state!).Cancel(), zCmd);
            try
            {
                using var reader = zCmd.ExecuteReader();
                while (reader.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var key = reader.GetInt64(0);
                    var start = reader.GetInt64(1);
                    var effStart = fromEpoch.HasValue && start < fromEpoch.Value ? fromEpoch.Value : start;
                    Accumulate(key, PeriodKey(effStart), 0, 0, 0, reader.GetDouble(3), isArchive: false);
                }
            }
            catch (SqliteException ex) when (cancellationToken.IsCancellationRequested && ex.SqliteErrorCode == SqliteInterruptErrorCode)
            {
                throw new OperationCanceledException(cancellationToken);
            }
        }

        if (includeArchives)
        {
            var whereArch = BuildRangeWhere("day_epoch", fromEpoch, toEpoch, minSql);
            using var aCmd = connection.CreateCommand();
            aCmd.CommandText = $"""
                SELECT adapter_key, day_epoch, bytes_received, bytes_sent, peak_bytes_per_second, longest_interval_seconds
                FROM traffic_archive_day
                {whereArch};
                """;
            BindRangeAndKeys(aCmd, fromEpoch, toEpoch, matchedKeys);
            using var reg = cancellationToken.Register(static state => ((SqliteCommand)state!).Cancel(), aCmd);
            try
            {
                using var reader = aCmd.ExecuteReader();
                while (reader.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Accumulate(reader.GetInt64(0), PeriodKey(reader.GetInt64(1)),
                        reader.GetInt64(2), reader.GetInt64(3), reader.GetDouble(4), reader.GetDouble(5), isArchive: true);
                }
            }
            catch (SqliteException ex) when (cancellationToken.IsCancellationRequested && ex.SqliteErrorCode == SqliteInterruptErrorCode)
            {
                throw new OperationCanceledException(cancellationToken);
            }
        }

        var rows = new List<TrafficReportRow>(groups.Count);
        foreach (var (groupKey, acc) in groups)
        {
            var adapter = adapters[groupKey.Key];
            var seconds = ComputePeriodSeconds(granularity, groupKey.Period, timeZone, nowUtc);
            var precision = acc.HasRaw && acc.HasArchive ? "mixed" : acc.HasArchive ? "daily_archives" : "raw_intervals";
            rows.Add(new TrafficReportRow(
                groupKey.Period,
                adapter.InterfaceId,
                adapter.Name,
                acc.BytesReceived,
                acc.BytesSent,
                (acc.BytesReceived + acc.BytesSent) / seconds,
                acc.PeakBytesPerSecond,
                acc.LongestIntervalSeconds,
                adapter.Description,
                adapter.Type,
                precision));
        }

        return rows
            .OrderByDescending(r => r.Period, StringComparer.Ordinal)
            .ThenBy(r => r.InterfaceName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private TrafficReportRow[] QueryTotalAggregated(
        Dictionary<long, AdapterMetadata> adapters,
        List<long> matchedKeys,
        TrafficQueryFilter filter,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var (fromEpoch, toEpoch) = ExtractEpochBounds(filter);
        var keyFilter = BuildKeyFilter(matchedKeys, "adapter_key");
        var posWhere = BuildRangeWhere("minute_epoch", fromEpoch, toEpoch, keyFilter);
        var zeroWhere = BuildZeroRangeWhere(fromEpoch, toEpoch, keyFilter);
        var archWhere = BuildRangeWhere("day_epoch", fromEpoch, toEpoch, keyFilter);

        var parts = new List<string>(3)
        {
            $"""
            SELECT adapter_key, MIN(minute_epoch) AS first_epoch, SUM(bytes_received) AS received,
                   SUM(bytes_sent) AS sent, MAX(peak_bytes_per_second) AS peak,
                   MAX(longest_interval_seconds) AS longest, 0 AS archived
            FROM traffic_minute {posWhere} GROUP BY adapter_key
            """
        };
        if (filter.IncludeZeroTraffic)
        {
            parts.Add($"""
                SELECT adapter_key, MIN(CASE WHEN $fromEpoch IS NOT NULL AND start_minute_epoch < $fromEpoch THEN $fromEpoch ELSE start_minute_epoch END),
                       0, 0, 0.0, MAX(longest_interval_seconds), 0
                FROM traffic_zero_span {zeroWhere} GROUP BY adapter_key
                """);
        }
        if (filter.IncludeDailyArchives)
        {
            parts.Add($"""
                SELECT adapter_key, MIN(day_epoch), SUM(bytes_received), SUM(bytes_sent),
                       MAX(peak_bytes_per_second), MAX(longest_interval_seconds), 1
                FROM traffic_archive_day {archWhere} GROUP BY adapter_key
                """);
        }

        using var command = connection.CreateCommand();
        command.CommandText = $"""
            WITH traffic_totals AS (
                {string.Join("\nUNION ALL\n", parts)}
            )
            SELECT adapter_key, SUM(received), SUM(sent), MIN(first_epoch), MAX(peak), MAX(longest),
                   CASE WHEN MIN(archived) <> MAX(archived) THEN 'mixed'
                        WHEN MAX(archived) = 1 THEN 'daily_archives' ELSE 'raw_intervals' END
            FROM traffic_totals
            GROUP BY adapter_key;
            """;
        command.Parameters.AddWithValue("$fromEpoch", fromEpoch.HasValue ? fromEpoch.Value : DBNull.Value);
        if (toEpoch.HasValue) command.Parameters.AddWithValue("$toEpoch", toEpoch.Value);
        for (var i = 0; i < matchedKeys.Count; i++) command.Parameters.AddWithValue($"$k{i}", matchedKeys[i]);

        using var registration = cancellationToken.Register(static state => ((SqliteCommand)state!).Cancel(), command);
        var rows = new List<TrafficReportRow>();
        try
        {
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var key = reader.GetInt64(0);
                if (!adapters.TryGetValue(key, out var adapter)) continue;
                var received = reader.GetInt64(1);
                var sent = reader.GetInt64(2);
                var firstUtc = DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(3));
                var elapsedSeconds = Math.Max(1, (nowUtc - firstUtc).TotalSeconds);
                rows.Add(new TrafficReportRow(
                    "all-time",
                    adapter.InterfaceId,
                    adapter.Name,
                    received,
                    sent,
                    (received + sent) / elapsedSeconds,
                    reader.GetDouble(4),
                    reader.GetDouble(5),
                    adapter.Description,
                    adapter.Type,
                    reader.GetString(6)));
            }
        }
        catch (SqliteException ex) when (cancellationToken.IsCancellationRequested && ex.SqliteErrorCode == SqliteInterruptErrorCode)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        return rows.OrderBy(r => r.InterfaceName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private SqliteCommand BuildBucketCommand(
        long? fromEpoch,
        long? toEpoch,
        List<long> matchedKeys,
        bool includeDailyArchives,
        bool includeZeroTraffic,
        (long Epoch, long AdapterKey)? cursor,
        int? limit)
    {
        var keyFilter = BuildKeyFilter(matchedKeys, "adapter_key");
        var posWhere = BuildRangeWhere("minute_epoch", fromEpoch, toEpoch, keyFilter);
        var zeroWhere = BuildZeroRangeWhere(fromEpoch, toEpoch, keyFilter);
        var archWhere = BuildRangeWhere("day_epoch", fromEpoch, toEpoch, keyFilter);

        var parts = new List<string>(3)
        {
            $"""
            SELECT adapter_key, minute_epoch AS bucket_epoch, bytes_received, bytes_sent,
                   interval_seconds, peak_bytes_per_second, longest_interval_seconds,
                   0 AS is_daily_archive, 0 AS is_zero_span, minute_epoch AS span_end_epoch, 1 AS span_count
            FROM traffic_minute {posWhere}
            """
        };

        if (includeZeroTraffic)
        {
            parts.Add($"""
                SELECT adapter_key, start_minute_epoch AS bucket_epoch, 0 AS bytes_received, 0 AS bytes_sent,
                       total_interval_seconds AS interval_seconds, 0.0 AS peak_bytes_per_second,
                       longest_interval_seconds, 0 AS is_daily_archive, 1 AS is_zero_span,
                       end_minute_epoch AS span_end_epoch, interval_count AS span_count
                FROM traffic_zero_span {zeroWhere}
                """);
        }

        if (includeDailyArchives)
        {
            parts.Add($"""
                SELECT adapter_key, day_epoch AS bucket_epoch, bytes_received, bytes_sent,
                       interval_seconds, peak_bytes_per_second, longest_interval_seconds,
                       1 AS is_daily_archive, 0 AS is_zero_span, day_epoch AS span_end_epoch, 1 AS span_count
                FROM traffic_archive_day {archWhere}
                """);
        }

        var cursorClause = cursor.HasValue
            ? "WHERE (bucket_epoch < $cursorEpoch OR (bucket_epoch = $cursorEpoch AND adapter_key > $cursorKey))"
            : "";
        var limitClause = limit.HasValue ? "LIMIT $limit" : "";

        var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT adapter_key, bucket_epoch, bytes_received, bytes_sent,
                   interval_seconds, peak_bytes_per_second, longest_interval_seconds,
                   is_daily_archive, is_zero_span, span_end_epoch, span_count
            FROM (
                {string.Join("\nUNION ALL\n", parts)}
            )
            {cursorClause}
            ORDER BY bucket_epoch DESC, adapter_key ASC
            {limitClause};
            """;

        BindRangeAndKeys(command, fromEpoch, toEpoch, matchedKeys);
        if (cursor.HasValue)
        {
            command.Parameters.AddWithValue("$cursorEpoch", cursor.Value.Epoch);
            command.Parameters.AddWithValue("$cursorKey", cursor.Value.AdapterKey);
        }
        if (limit.HasValue)
            command.Parameters.AddWithValue("$limit", limit.Value);
        return command;
    }

    private static TrafficBucket ReadBucketRow(
        SqliteDataReader reader,
        Dictionary<long, AdapterMetadata> adapters,
        long? fromEpoch,
        long? toEpoch)
    {
        var adapterKey = reader.GetInt64(0);
        var startEpoch = reader.GetInt64(1);
        var rx = reader.GetInt64(2);
        var tx = reader.GetInt64(3);
        var intervalSec = reader.GetDouble(4);
        var peak = reader.GetDouble(5);
        var longest = reader.GetDouble(6);
        var isArchive = reader.GetBoolean(7);
        var isZeroSpan = reader.GetBoolean(8);

        if (isZeroSpan)
        {
            var endEpoch = reader.GetInt64(9);
            var count = reader.GetInt64(10);
            var effStart = fromEpoch.HasValue && startEpoch < fromEpoch.Value ? fromEpoch.Value : startEpoch;
            var maxInclusiveEnd = toEpoch.HasValue ? toEpoch.Value - 60 : endEpoch;
            var effEnd = endEpoch > maxInclusiveEnd ? maxInclusiveEnd : endEpoch;
            if (count > 1 && (effStart != startEpoch || effEnd != endEpoch))
            {
                var origMinutes = (endEpoch - startEpoch) / 60 + 1;
                var effMinutes = Math.Max(1, (effEnd - effStart) / 60 + 1);
                if (origMinutes > 0)
                    intervalSec = intervalSec * Math.Min(effMinutes, origMinutes) / origMinutes;
                startEpoch = effStart;
            }
        }

        var adapter = adapters[adapterKey];
        return new TrafficBucket(
            adapter.InterfaceId,
            adapter.Name,
            DateTimeOffset.FromUnixTimeSeconds(startEpoch),
            rx,
            tx,
            intervalSec,
            peak,
            longest,
            adapter.Description,
            adapter.Type,
            isArchive);
    }

    private Dictionary<long, AdapterMetadata> ResolveAdapters(IReadOnlyList<string>? interfaceIds, out List<long> matchedKeys,
        SqliteTransaction? transaction = null, bool idsOnly = false)
    {
        var map = new Dictionary<long, AdapterMetadata>();
        matchedKeys = [];
        var filterSet = interfaceIds is { Count: > 0 }
            ? new HashSet<string>(interfaceIds, StringComparer.OrdinalIgnoreCase)
            : null;

        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT adapter_key, interface_id, name, description, type FROM adapter_state;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var key = reader.GetInt64(0);
            var id = reader.GetString(1);
            var name = reader.GetString(2);
            map[key] = new AdapterMetadata(id, name, reader.GetString(3), reader.GetString(4));
            if (filterSet is not null && (filterSet.Contains(id) || (!idsOnly && filterSet.Contains(name))))
                matchedKeys.Add(key);
        }
        return map;
    }

    private static (long? FromEpoch, long? ToEpoch) ExtractEpochBounds(TrafficQueryFilter filter)
    {
        if (filter.FromUtc.HasValue && filter.ToUtc.HasValue && filter.ToUtc.Value < filter.FromUtc.Value)
            throw new ArgumentOutOfRangeException(nameof(filter), "ToUtc must be greater than or equal to FromUtc.");
        return (
            filter.FromUtc?.ToUnixTimeSeconds(),
            filter.ToUtc?.ToUnixTimeSeconds());
    }

    private static string? BuildKeyFilter(List<long> matchedKeys, string column)
    {
        if (matchedKeys.Count == 0) return null;
        return $"{column} IN ({string.Join(',', matchedKeys.Select((_, i) => $"$k{i}"))})";
    }

    private static string BuildRangeWhere(string timeColumn, long? fromEpoch, long? toEpoch, string? keyFilter)
    {
        var clauses = new List<string>(3);
        if (fromEpoch.HasValue) clauses.Add($"{timeColumn} >= $fromEpoch");
        if (toEpoch.HasValue) clauses.Add($"{timeColumn} < $toEpoch");
        if (keyFilter is not null) clauses.Add(keyFilter);
        return clauses.Count == 0 ? "" : "WHERE " + string.Join(" AND ", clauses);
    }

    private static string BuildZeroRangeWhere(long? fromEpoch, long? toEpoch, string? keyFilter)
    {
        var clauses = new List<string>(3);
        if (fromEpoch.HasValue) clauses.Add("end_minute_epoch >= $fromEpoch");
        if (toEpoch.HasValue) clauses.Add("start_minute_epoch < $toEpoch");
        if (keyFilter is not null) clauses.Add(keyFilter);
        return clauses.Count == 0 ? "" : "WHERE " + string.Join(" AND ", clauses);
    }

    private static void BindRangeAndKeys(SqliteCommand command, long? fromEpoch, long? toEpoch, List<long> matchedKeys)
    {
        if (fromEpoch.HasValue) command.Parameters.AddWithValue("$fromEpoch", fromEpoch.Value);
        if (toEpoch.HasValue) command.Parameters.AddWithValue("$toEpoch", toEpoch.Value);
        for (var i = 0; i < matchedKeys.Count; i++)
            command.Parameters.AddWithValue($"$k{i}", matchedKeys[i]);
    }

    private static double ComputePeriodSeconds(TrafficAggregationGranularity granularity, string period, TimeZoneInfo timeZone, DateTimeOffset nowUtc)
    {
        switch (granularity)
        {
            case TrafficAggregationGranularity.Hour:
                var hourStart = DateTimeOffset.ParseExact(period, "yyyy-MM-dd HH:00 zzz", CultureInfo.InvariantCulture);
                return TrafficReport.SecondsForHour(hourStart, nowUtc);
            case TrafficAggregationGranularity.Day:
                var day = DateTime.ParseExact(period, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                return TrafficReport.SecondsForRange(day, 1, timeZone, nowUtc);
            case TrafficAggregationGranularity.Week:
                var week = DateTime.ParseExact(period, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                return TrafficReport.SecondsForRange(week, 7, timeZone, nowUtc);
            case TrafficAggregationGranularity.Month:
                var month = DateTime.ParseExact(period, "yyyy-MM", CultureInfo.InvariantCulture);
                return TrafficReport.SecondsForRange(month, DateTime.DaysInMonth(month.Year, month.Month), timeZone, nowUtc);
            default:
                return 1;
        }
    }

    private static DateTime StartOfWeek(DateTime date)
    {
        var daysSinceMonday = ((int)date.DayOfWeek + 6) % 7;
        return date.AddDays(-daysSinceMonday);
    }

    private static string FormatCursor(long epoch, long adapterKey) =>
        $"{epoch.ToString(CultureInfo.InvariantCulture)}:{adapterKey.ToString(CultureInfo.InvariantCulture)}";

    private static (long Epoch, long AdapterKey) ParseCursor(string cursor)
    {
        var parts = cursor.Split(':');
        if (parts.Length != 2 ||
            !long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var epoch) ||
            !long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var key))
        {
            throw new ArgumentException("Invalid pagination cursor.", nameof(cursor));
        }
        return (epoch, key);
    }

    private static long? MinNullable(long? a, long? b) =>
        a is null ? b : b is null ? a : Math.Min(a.Value, b.Value);

    private static long? MaxNullable(long? a, long? b) =>
        a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);

    private readonly record struct AdapterMetadata(string InterfaceId, string Name, string Description, string Type);

    private struct AggregateAccumulator
    {
        public long BytesReceived;
        public long BytesSent;
        public double PeakBytesPerSecond;
        public double LongestIntervalSeconds;
        public bool HasRaw;
        public bool HasArchive;
    }
}
