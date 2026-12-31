using System.Globalization;
using Microsoft.Data.Sqlite;

namespace OctetLedger.Core;

public sealed partial class TrafficStore
{
    // Use integer SQL sub-totals so a signed 64-bit SUM does not wrap on a long history.
    private const long AnalyticsRadix = 1_000_000_000;
    private const string AnalyticsSums = """
        SUM(bytes_received / 1000000000), SUM(bytes_received % 1000000000),
        SUM(bytes_sent / 1000000000), SUM(bytes_sent % 1000000000)
        """;

    internal string[] ResolveAnalyticsInterfaces(AnalyticsScope scope, string? preferred)
    {
        var interfaces = ListInterfaces();
        if (scope.Kind == AnalyticsScopeKind.Interface)
            return interfaces.Where(item => string.Equals(item.InterfaceId, scope.Identity, StringComparison.OrdinalIgnoreCase))
                .Select(item => item.InterfaceId).ToArray();

        var saved = interfaces.FirstOrDefault(item => string.Equals(item.InterfaceId, preferred, StringComparison.OrdinalIgnoreCase));
        if (saved is not null) return [saved.InterfaceId];
        var physical = interfaces.Where(item => NetworkInterfaceSelector.IsLikelyPhysical(item.Name, item.Description, item.Type))
            .Select(item => item.InterfaceId).ToArray();
        if (physical.Length > 0) return physical;
        var fallback = interfaces.OrderByDescending(item => item.LastObservedActive).ThenByDescending(item => item.LastSeenUtc)
            .ThenBy(item => item.InterfaceId, StringComparer.Ordinal).FirstOrDefault();
        return fallback is null ? [] : [fallback.InterfaceId];
    }

    internal InterfaceAnalyticsData ReadAnalytics(AnalyticsPeriod period, IReadOnlyList<AnalyticsPeriod> bins,
        string[] interfaceIds, TimeZoneInfo archiveZone, CancellationToken token)
    {
        var result = new InterfaceAnalyticsData(bins.Count);
        using var transaction = connection.BeginTransaction(deferred: true);
        result.Gaps = ReadUnmeasuredPeriods(period.Start, period.End, null, transaction, token);
        if (interfaceIds.Length == 0) return result;
        var metadata = ResolveAdapters(interfaceIds, out var keys, transaction, idsOnly: true);
        if (keys.Count == 0) return result;

        var start = CeilingAnalyticsMinute(period.Start);
        var end = TrafficDatabaseSchema.FloorToMinuteEpoch(period.End);
        var keyFilter = BuildKeyFilter(keys, "adapter_key");
        var boundary = bins.Select(bin => CeilingAnalyticsMinute(bin.Start)).Append(end).ToArray();
        int BinAt(long epoch)
        {
            var index = Array.BinarySearch(boundary, epoch);
            var bin = index >= 0 ? index : ~index - 1;
            return Math.Clamp(bin, 0, bins.Count - 1);
        }

        var ranks = new Dictionary<long, InterfaceAnalyticsCell>();
        void Add(long key, int? bin, AnalyticsVolume volume, double seconds, bool archive)
        {
            if (!ranks.TryGetValue(key, out var rank)) ranks[key] = rank = new();
            rank.Add(volume, seconds, archive);
            result.Total.Add(volume, seconds, archive, key);
            if (bin is { } index) result.Bins[index].Add(volume, seconds, archive, key);
        }

        // Each SQL group must divide every internal boundary. This keeps half-hour and
        // quarter-hour zones exact without a managed callback for every SQLite row.
        var divisor = 86_400L;
        foreach (var epoch in boundary.Skip(1).SkipLast(1))
        {
            var left = divisor;
            var right = Math.Abs(epoch % divisor);
            while (right != 0) (left, right) = (right, left % right);
            divisor = left;
        }
        Read($"SELECT adapter_key, minute_epoch - ((minute_epoch % {divisor} + {divisor}) % {divisor}), " +
            $"{AnalyticsSums}, SUM(interval_seconds) " +
            $"FROM traffic_minute {BuildRangeWhere("minute_epoch", start, end, keyFilter)} GROUP BY 1, 2",
            start, end, reader => Add(reader.GetInt64(0), BinAt(reader.GetInt64(1)),
                ReadAnalyticsVolume(reader, 2), reader.GetDouble(6), false));

        if (start < end)
        {
            Read("SELECT adapter_key, start_minute_epoch, end_minute_epoch, interval_count, total_interval_seconds " +
                $"FROM traffic_zero_span {BuildZeroRangeWhere(start, end, keyFilter)}", start, end, reader =>
                {
                    var key = reader.GetInt64(0);
                    var originalStart = reader.GetInt64(1);
                    var originalEnd = reader.GetInt64(2);
                    var secondsPerMinute = reader.GetDouble(4) / reader.GetInt64(3);
                    var cursor = Math.Max(originalStart, start);
                    var limit = Math.Min(originalEnd + 60, end);
                    while (cursor < limit)
                    {
                        var bin = BinAt(cursor);
                        var next = Math.Min(limit, boundary[bin + 1]);
                        Add(key, bin, default, (next - cursor) / 60 * secondsPerMinute, false);
                        cursor = next;
                    }
                });
        }

        var archiveFrom = period.Start.AddDays(-2).ToUnixTimeSeconds();
        var archiveTo = period.End.ToUnixTimeSeconds() + 1;
        Read("SELECT adapter_key, day_epoch, bytes_received, bytes_sent " +
            $"FROM traffic_archive_day {BuildRangeWhere("day_epoch", archiveFrom, archiveTo, keyFilter)}",
            archiveFrom, archiveTo, reader =>
            {
                var stamp = DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(1));
                if (stamp >= period.End) return;
                var localDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(stamp, archiveZone).DateTime);
                var aligned = AnalyticsCalendar.Boundary(localDate, archiveZone) == stamp;
                var expiry = aligned ? AnalyticsCalendar.Boundary(localDate.AddDays(1), archiveZone) : stamp.AddDays(2);
                if (expiry <= period.Start) return;
                if (!aligned || stamp < period.Start || expiry > period.End)
                {
                    result.ImpreciseArchives = true;
                    return;
                }
                var bin = BinAt(stamp.ToUnixTimeSeconds());
                int? wholeBin = stamp >= bins[bin].Start && expiry <= bins[bin].End ? bin : null;
                if (wholeBin is null) result.ImpreciseSeries = true;
                Add(reader.GetInt64(0), wholeBin, new(reader.GetInt64(2), reader.GetInt64(3)), 0, true);
            });

        result.Ranking = ranks.Select(pair =>
        {
            var adapter = metadata[pair.Key];
            return new AnalyticsRanking(adapter.InterfaceId, adapter.Name, pair.Value.Volume, pair.Value.Precision);
        }).ToArray();
        transaction.Commit();
        return result;

        void Read(string sql, long from, long to, Action<SqliteDataReader> row)
        {
            token.ThrowIfCancellationRequested();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            BindRangeAndKeys(command, from, to, keys);
            using var registration = token.Register(static state => ((SqliteCommand)state!).Cancel(), command);
            try
            {
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    token.ThrowIfCancellationRequested();
                    row(reader);
                }
            }
            catch (SqliteException error) when (token.IsCancellationRequested && error.SqliteErrorCode == SqliteInterruptErrorCode)
            {
                throw new OperationCanceledException(token);
            }
        }
    }

    private static long CeilingAnalyticsMinute(DateTimeOffset instant)
    {
        var floor = TrafficDatabaseSchema.FloorToMinuteEpoch(instant);
        return instant == DateTimeOffset.FromUnixTimeSeconds(floor) ? floor : floor + 60;
    }

    internal static AnalyticsVolume ReadAnalyticsVolume(SqliteDataReader reader, int column) => new(
        reader.GetInt64(column) * (decimal)AnalyticsRadix + reader.GetInt64(column + 1),
        reader.GetInt64(column + 2) * (decimal)AnalyticsRadix + reader.GetInt64(column + 3));
}

internal sealed class InterfaceAnalyticsData(int count)
{
    internal InterfaceAnalyticsCell[] Bins { get; } = Enumerable.Range(0, count).Select(_ => new InterfaceAnalyticsCell()).ToArray();
    internal InterfaceAnalyticsCell Total { get; } = new();
    internal AnalyticsRanking[] Ranking { get; set; } = [];
    internal bool ImpreciseArchives { get; set; }
    internal bool ImpreciseSeries { get; set; }
    internal IReadOnlyList<CollectionGap> Gaps { get; set; } = [];
}

internal sealed class InterfaceAnalyticsCell
{
    internal AnalyticsVolume Volume { get; private set; }
    internal double AdapterSeconds { get; private set; }
    internal bool HasRaw { get; private set; }
    internal bool HasArchive { get; private set; }
    internal bool HasData => HasRaw || HasArchive;
    private Dictionary<long, double>? adapterDurations;
    internal string Precision => HasArchive ? HasRaw ? "mixed" : "daily_archives" : HasRaw ? "raw_intervals" : "none";

    internal double MinimumAdapterSeconds(int count) =>
        adapterDurations is not { Count: > 0 } values || values.Count < count ? 0 : values.Values.Min();

    internal void Add(AnalyticsVolume volume, double seconds, bool archive, long? adapter = null)
    {
        Volume += volume;
        AdapterSeconds += seconds;
        HasArchive |= archive;
        HasRaw |= !archive;
        if (adapter is { } key && !archive)
        {
            adapterDurations ??= [];
            adapterDurations[key] = adapterDurations.GetValueOrDefault(key) + seconds;
        }
    }
}
