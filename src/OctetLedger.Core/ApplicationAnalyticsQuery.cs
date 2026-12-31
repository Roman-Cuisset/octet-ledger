using System.Globalization;
using Microsoft.Data.Sqlite;

namespace OctetLedger.Core;

public sealed partial class ApplicationTrafficHistory
{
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
            using var registration = token.Register(static state => ((SqliteCommand)state!).Cancel(), command);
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
            catch (SqliteException error) when (token.IsCancellationRequested && error.SqliteErrorCode == 9)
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
