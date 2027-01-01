using System.Globalization;
using Microsoft.Data.Sqlite;

namespace OctetLedger.Core;

public sealed partial class ApplicationTrafficHistory
{
    /// <summary>Ranks whole UTC hours. Shares use all observed applications in each mechanism and scope before search.</summary>
    public async Task<ApplicationAnalyticsRankingPage> RankApplicationsAsync(AppTrafficQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ValidatePage(query.FromUtc, query.ToUtc, query.Count, query.Offset);
        if (query.Search?.Length > 256 || query.ApplicationId?.Length > 512 || !Enum.IsDefined(query.Sort))
            throw new ArgumentException("Invalid application search, identity or sort.", nameof(query));
        var firstHour = ApplicationTrafficAggregation.Hour(query.FromUtc);
        if (firstHour < query.FromUtc) firstHour = firstHour.AddHours(1);
        var lastHour = ApplicationTrafficAggregation.Hour(query.ToUtc);
        var rows = firstHour >= lastHour ? [] : await Task.Run(() => RankApplications(
            query with { FromUtc = firstHour, ToUtc = lastHour }, cancellationToken), cancellationToken).ConfigureAwait(false);
        var coverage = await ReadCoverageSummaryAsync(query.FromUtc, query.ToUtc, cancellationToken).ConfigureAwait(false);
        return new(rows.Take(query.Count).ToArray(), rows.Count > query.Count, coverage);
    }

    private List<AnalyticsRanking> RankApplications(AppTrafficQuery query, CancellationToken token)
    {
        using var database = OpenRead();
        var from = query.FromUtc.ToUnixTimeSeconds();
        var to = query.ToUtc.ToUnixTimeSeconds();
        var scan = RankingIndex(database, from, to, token);
        var legacy = AttachLegacy(database) ? """
            UNION ALL
            SELECT 'legacy:' || process_name, process_name, 4, 'windows-etw-legacy', 1,
                   SUM(bytes_received / 1000000000), SUM(bytes_received % 1000000000),
                   SUM(bytes_sent / 1000000000), SUM(bytes_sent % 1000000000)
            FROM legacy.application_traffic_hour WHERE hour_utc >= $legacyFrom AND hour_utc < $legacyTo
            GROUP BY process_name
            """ : "";
        var order = query.Sort switch
        {
            AppTrafficSort.Received => "rq + rr / 1000000000 DESC, rr % 1000000000 DESC",
            AppTrafficSort.Sent => "tq + tr / 1000000000 DESC, tr % 1000000000 DESC",
            AppTrafficSort.Name => "name COLLATE NOCASE",
            _ => "rq + tq + (rr + tr) / 1000000000 DESC, (rr + tr) % 1000000000 DESC"
        };
        using var ranking = Command(database, $"""
            WITH hourly_totals AS (
                SELECT application, mechanism, scope,
                       SUM(rx / 1000000000) AS rq, SUM(rx % 1000000000) AS rr,
                       SUM(tx / 1000000000) AS tq, SUM(tx % 1000000000) AS tr
                FROM application_hour {scan}
                WHERE hour_s >= $from AND hour_s < $to
                GROUP BY application, mechanism, scope
            ), source(identity, name, kind, mechanism, scope, rq, rr, tq, tr) AS (
                SELECT a.identity, a.name, a.kind, h.mechanism, h.scope, h.rq, h.rr, h.tq, h.tr
                FROM hourly_totals h JOIN application a ON a.id = h.application
                {legacy}
            ), totals AS (
                SELECT identity, name, kind, mechanism, scope,
                       SUM(rq) AS rq, SUM(rr) AS rr, SUM(tq) AS tq, SUM(tr) AS tr
                FROM source GROUP BY identity, mechanism, scope
            ), shares AS (
                SELECT *, SUM(rq + tq) OVER scope_window AS sq, SUM(rr + tr) OVER scope_window AS sr
                FROM totals WINDOW scope_window AS (PARTITION BY mechanism, scope)
            )
            SELECT identity, name, kind, mechanism, scope, rq, rr, tq, tr, sq, sr FROM shares
            WHERE ($id IS NULL OR identity = $id) AND ($search IS NULL OR instr(lower(name), lower($search)) > 0)
            ORDER BY {order}, identity, mechanism, scope LIMIT $limit OFFSET $offset;
            """);
        Add(ranking, ("$from", from), ("$to", to),
            ("$id", query.ApplicationId), ("$search", query.Search), ("$limit", query.Count + 1), ("$offset", query.Offset));
        if (legacy.Length > 0)
            Add(ranking, ("$legacyFrom", query.FromUtc.ToString("O", CultureInfo.InvariantCulture)),
                ("$legacyTo", query.ToUtc.ToString("O", CultureInfo.InvariantCulture)));
        return Read(ranking, row =>
        {
            var volume = TrafficStore.ReadAnalyticsVolume(row, 5);
            var total = row.GetInt64(9) * 1_000_000_000m + row.GetInt64(10);
            var mechanism = row.GetString(3);
            return new AnalyticsRanking(row.GetString(0), row.GetString(1), volume,
                mechanism == "windows-etw-legacy" ? "legacy_hourly" : "application_hourly",
                mechanism, (AppTrafficScope)row.GetInt32(4), (TrafficApplicationKind)row.GetInt32(2),
                total > 0 ? volume.Total / total : null);
        }, token);
    }

    private static string RankingIndex(SqliteConnection database, long from, long to, CancellationToken token)
    {
        using var bounds = Command(database, """
            SELECT (SELECT MIN(hour_s) FROM application_hour), (SELECT MAX(hour_s) FROM application_hour);
            """);
        var (first, last) = Read(bounds, row => row.IsDBNull(0) ? (0L, 0L) : (row.GetInt64(0), row.GetInt64(1) + 3600), token)[0];
        var overlap = Math.Min(to, last) - Math.Max(from, first);
        // A broad range can group by scanning the existing primary-key order once.
        // Short windows still seek through the time index.
        return overlap > 0 && overlap >= (last - first + 1) / 2
            ? "INDEXED BY sqlite_autoindex_application_hour_1" : "";
    }

    internal Task<ApplicationAnalyticsData> ReadAnalyticsAsync(AnalyticsPeriod period, IReadOnlyList<AnalyticsPeriod> bins,
        AnalyticsScope scope, CancellationToken token) => Task.Run(() => ReadAnalytics(period, bins, scope, token), token);

    private ApplicationAnalyticsData ReadAnalytics(AnalyticsPeriod period, IReadOnlyList<AnalyticsPeriod> bins,
        AnalyticsScope scope, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var database = OpenRead();
        var result = new ApplicationAnalyticsData(new AnalyticsVolume?[bins.Count]);
        var from = ApplicationTrafficAggregation.Hour(period.Start);
        var to = ApplicationTrafficAggregation.Hour(period.End);
        if (from < period.Start) from = from.AddHours(1);
        var legacy = scope.Mechanism == "windows-etw-legacy" && scope.ApplicationScope == AppTrafficScope.ProcessTcpUdpPayload;
        if (legacy && scope.Identity!.StartsWith("legacy:", StringComparison.Ordinal) && AttachLegacy(database))
        {
            using var old = Command(database, """
                SELECT unixepoch(substr(hour_utc, 1, 19)), bytes_received, bytes_sent
                FROM legacy.application_traffic_hour
                WHERE hour_utc >= $from AND hour_utc < $to AND process_name = $id
                ORDER BY hour_utc;
                """);
            Add(old, ("$from", from.ToString("O", CultureInfo.InvariantCulture)),
                ("$to", to.ToString("O", CultureInfo.InvariantCulture)), ("$id", scope.Identity![7..]));
            ReadHours(old);
            return result with { Precision = "legacy_hourly" };
        }

        using var snapshot = database.BeginTransaction(deferred: true);
        using var volumes = Command(database, """
            SELECT h.hour_s, h.rx, h.tx FROM application_hour h
            JOIN application a ON a.id = h.application
            WHERE a.identity = $id AND h.mechanism = $mechanism AND h.scope = $scope
            AND h.hour_s >= $from AND h.hour_s < $to ORDER BY h.hour_s;
            """, snapshot);
        Add(volumes, ("$from", from.ToUnixTimeSeconds()), ("$to", to.ToUnixTimeSeconds()), ("$id", scope.Identity),
            ("$mechanism", scope.Mechanism), ("$scope", (int)scope.ApplicationScope!.Value));
        using var coverage = Command(database, """
            SELECT COUNT(*) FILTER (WHERE precision <> 0),
                   COUNT(*) FILTER (WHERE precision = 0),
                   COUNT(*) FILTER (WHERE interruption IS NOT NULL),
                   SUM(lost), COALESCE(SUM(overflow), 0)
            FROM capture_batch WHERE end_ms > $from AND start_ms < $to AND mechanism = $mechanism AND scope = $scope;
            """, snapshot);
        Add(coverage, ("$from", period.Start.ToUnixTimeMilliseconds()), ("$to", period.End.ToUnixTimeMilliseconds()),
            ("$mechanism", scope.Mechanism), ("$scope", (int)scope.ApplicationScope.Value));
        var quality = Read(coverage, row => new AppTrafficCoverageSummary(row.GetInt64(0), row.GetInt64(1), row.GetInt64(2),
            row.IsDBNull(3) ? null : row.GetInt64(3), row.GetInt64(4)), token)[0];
        ReadHours(volumes);
        snapshot.Commit();
        return result with { Coverage = quality };

        void ReadHours(SqliteCommand command)
        {
            using var progress = SqliteReadCancellation.Observe(command, token);
            try
            {
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    token.ThrowIfCancellationRequested();
                    var hour = DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(0));
                    var volume = new AnalyticsVolume(reader.GetInt64(1), reader.GetInt64(2));
                    result.Total = (result.Total ?? default) + volume;
                    var index = TrafficAnalytics.Locate(bins, hour);
                    if (hour < bins[index].Start || hour.AddHours(1) > bins[index].End)
                        result.ImpreciseSeries = true;
                    else result.Intervals[index] = (result.Intervals[index] ?? default) + volume;
                }
            }
            catch (SqliteException error) when (token.IsCancellationRequested && error.SqliteErrorCode == SqliteReadCancellation.Interrupted)
            { throw new OperationCanceledException(token); }
        }
    }

    private bool AttachLegacy(SqliteConnection database)
    {
        if (!File.Exists(legacyPath)) return false;
        using var attach = Command(database, "ATTACH DATABASE $file AS legacy;");
        Add(attach, ("$file", new Uri(legacyPath).AbsoluteUri + "?mode=ro"));
        attach.ExecuteNonQuery();
        using var check = Command(database, "SELECT 1 FROM legacy.sqlite_schema WHERE name = 'application_traffic_hour' AND type = 'table';");
        return check.ExecuteScalar() is not null;
    }
}

internal sealed record ApplicationAnalyticsData(AnalyticsVolume?[] Intervals,
    AppTrafficCoverageSummary? Coverage = null, string Precision = "application_hourly")
{
    internal AnalyticsVolume? Total { get; set; }
    internal bool ImpreciseSeries { get; set; }
}
