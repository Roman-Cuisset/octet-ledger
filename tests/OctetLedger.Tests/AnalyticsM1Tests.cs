using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OctetLedger.Core;

namespace OctetLedger.Tests;

public sealed class AnalyticsM1Tests : IDisposable
{
    private static readonly DateTimeOffset Origin = new(2024, 2, 19, 0, 0, 0, TimeSpan.Zero);
    private readonly string directory = Directory.CreateTempSubdirectory("octet-analytics-test-").FullName;
    private string Database => Path.Combine(directory, "interface.db");
    private string Apps => Path.Combine(directory, "apps.db");
    private string BudgetFile => Path.Combine(directory, "budgets.json");

    [Fact]
    public async Task MissingAndRecordedZeroRemainDistinctAcrossCompressedHours()
    {
        Seed(2 * 60, 0);
        using (var db = Open())
        using (var command = db.CreateCommand())
        {
            command.CommandText = """
                DELETE FROM traffic_minute;
                INSERT INTO traffic_zero_span VALUES (1, $start, $last, 120, 7200, 60);
                """;
            command.Parameters.AddWithValue("$start", Origin.ToUnixTimeSeconds());
            command.Parameters.AddWithValue("$last", Origin.AddMinutes(119).ToUnixTimeSeconds());
            command.ExecuteNonQuery();
        }
        using var history = TrafficStore.OpenAnalytics(Database);
        var stats = await new TrafficAnalytics(history).ReadAsync(new(Period(0, 3), AnalyticsGranularity.Hour, new()));
        Assert.Equal(0m, stats.Observed!.Value.Total);
        Assert.Equal(2, stats.Distribution.ValidIntervals);
        Assert.Equal(0m, stats.Distribution.Percentile95);
        Assert.Equal(0m, stats.Intervals[0].Observed!.Value.Total);
        Assert.Equal(0m, stats.Intervals[1].Observed!.Value.Total);
        Assert.Null(stats.Intervals[2].Observed);
        Assert.Equal(AnalyticsQuality.Partial, stats.Coverage.Quality);
        Assert.Null(stats.MeanBytesPerCalendarDay);
        Assert.True(TrafficStore.CheckIntegrity(Database).IsHealthy);
        Assert.Equal(7, history.GetStorageStatistics().SchemaVersion);
    }

    [Fact]
    public async Task LargeIntegerSumsAndQuantilesAreExact()
    {
        Seed(120, long.MaxValue);
        using var history = TrafficStore.OpenAnalytics(Database);
        var stats = await new TrafficAnalytics(history).ReadAsync(new(Period(0, 2), AnalyticsGranularity.Hour, new()));
        Assert.Equal((decimal)long.MaxValue * 120, stats.Observed!.Value.Received);
        Assert.Equal((decimal)long.MaxValue * 60, stats.Distribution.Median);
        Assert.Equal((decimal)long.MaxValue * 60, stats.MeanBytesPerCalendarHour);
        Assert.Equal(AnalyticsQuality.Complete, stats.Coverage.Quality);
    }

    [Fact]
    public async Task ExactLocalMidnightGroupingWorksInQuarterHourZones()
    {
        Seed(48 * 60, 2);
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kathmandu");
        using var history = TrafficStore.OpenAnalytics(Database);
        var period = Period(0, 48) with { TimeZone = zone };
        var stats = await new TrafficAnalytics(history).ReadAsync(new(period, AnalyticsGranularity.Day, new()));
        Assert.Equal(3, stats.Intervals.Count);
        Assert.Equal(2m * 18 * 60 + 30m, stats.Intervals[0].Observed!.Value.Total);
        Assert.Equal(2m * 1440, stats.Intervals[1].Observed!.Value.Total);
        Assert.Equal(2m * 5 * 60 + 90m, stats.Intervals[2].Observed!.Value.Total);
        Assert.Equal(5760m, stats.Observed!.Value.Total);
    }

    [Fact]
    public async Task ArchiveDayContributesOnceAndCannotBeReconstructedIntoHours()
    {
        Seed(48 * 60, 10);
        using (var store = new TrafficStore(Database))
            store.ApplyRetention(1, Origin.AddDays(2), TimeZoneInfo.Utc);
        using var history = TrafficStore.OpenAnalytics(Database);
        var core = new TrafficAnalytics(history, archiveTimeZone: TimeZoneInfo.Utc);
        var whole = await core.ReadAsync(new(Period(0, 48), AnalyticsGranularity.Hour, new()));
        Assert.Equal(28_800m, whole.Observed!.Value.Total);
        Assert.Null(whole.Intervals[0].Observed);
        Assert.Contains("archive_series_resolution_unavailable", whole.Coverage.Limitations);
        var clipped = await core.ReadAsync(new(Period(1, 24), AnalyticsGranularity.Day, new()));
        Assert.Null(clipped.Observed);
        Assert.Contains("archive_boundary_unresolved", clipped.Coverage.Limitations);
    }

    [Fact]
    public async Task ComparisonsPreserveObservedDifferencesAndReferenceDurations()
    {
        Seed(72 * 60, 8);
        using var history = TrafficStore.OpenAnalytics(Database);
        var core = new TrafficAnalytics(history);
        var comparison = await core.CompareAsync(Period(24, 48), Period(0, 24), new(), Origin.AddHours(30));
        Assert.Equal(TimeSpan.FromHours(6), comparison.Reference.End - comparison.Reference.Start);
        Assert.Equal(0m, comparison.Total.ObservedBytes);
        Assert.Equal(0m, comparison.Total.RelativePercent);
        var full = await core.CompareAsync(Period(24, 48), Period(0, 24), new(), Origin.AddHours(30), AnalyticsComparisonMode.Full);
        Assert.Equal(TimeSpan.FromDays(1), full.Reference.End - full.Reference.Start);
        Assert.Null(full.Total.RelativePercent);
        Assert.Equal(0m, full.Total.CalendarDayMeanChange);
        using (var db = Open())
        using (var command = db.CreateCommand())
        {
            command.CommandText = "UPDATE traffic_minute SET bytes_received = 0 WHERE minute_epoch < $cutoff;";
            command.Parameters.AddWithValue("$cutoff", Origin.AddDays(1).ToUnixTimeSeconds());
            command.ExecuteNonQuery();
        }
        comparison = await core.CompareAsync(Period(24, 48), Period(0, 24), new(), Origin.AddHours(30));
        Assert.Equal(0m, comparison.Reference.Observed!.Value.Total);
        Assert.Null(comparison.Total.RelativePercent);
    }

    [Fact]
    public void CalendarHandlesDstLeapDaysAndIsoWeek53()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var spring = AnalyticsCalendar.FromDates(new(2024, 3, 10), new(2024, 3, 11), zone);
        var autumn = AnalyticsCalendar.FromDates(new(2024, 11, 3), new(2024, 11, 4), zone);
        Assert.Equal(23, AnalyticsCalendar.Split(spring, AnalyticsGranularity.Hour).Count);
        Assert.Equal(25, AnalyticsCalendar.Split(autumn, AnalyticsGranularity.Hour).Count);
        var leap = AnalyticsCalendar.Resolve(AnalyticsPreset.Today, new DateTimeOffset(2024, 2, 29, 18, 0, 0, TimeSpan.Zero), zone);
        Assert.Equal(28, TimeZoneInfo.ConvertTime(AnalyticsCalendar.Reference(leap, AnalyticsPreset.Today,
            AnalyticsReference.PreviousYear).Start, zone).Day);
        var beforeLeap = AnalyticsCalendar.Resolve(AnalyticsPreset.Today, leap.Start.AddHours(-1), zone);
        Assert.Equal(TimeSpan.FromDays(1), AnalyticsCalendar.Reference(beforeLeap, AnalyticsPreset.Today, AnalyticsReference.PreviousYear).Duration);
        var isoWeek = AnalyticsCalendar.Resolve(AnalyticsPreset.Week, new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc);
        Assert.Equal(new DateTimeOffset(2020, 12, 28, 0, 0, 0, TimeSpan.Zero), isoWeek.Start);
        Assert.Equal(52, ISOWeek.GetWeekOfYear(AnalyticsCalendar.Reference(isoWeek, AnalyticsPreset.Week,
            AnalyticsReference.PreviousYear).Start.UtcDateTime));
    }

    [Theory]
    [InlineData(29, 29)]
    [InlineData(30, 30)]
    [InlineData(31, 31)]
    public void BillingRestoresOriginalAnchorAfterFebruary(int anchor, int march)
    {
        var cycle = new BudgetCycle(BudgetCycleKind.Billing, new(2024, 1, anchor));
        var during = new DateTimeOffset(2024, 3, 1, 0, 0, 0, TimeSpan.Zero);
        var period = cycle.At(during, TimeZoneInfo.Utc)!;
        Assert.Equal(29, period.Start.Day);
        Assert.Equal(march, period.End.Day);
        var nonLeap = cycle.At(during.AddYears(1), TimeZoneInfo.Utc)!;
        Assert.Equal(28, nonLeap.Start.Day);
        Assert.Equal(march, nonLeap.End.Day);
    }

    [Theory]
    [InlineData(AnalyticsForecastMethod.RecentMean)]
    [InlineData(AnalyticsForecastMethod.RecencyWeighted)]
    [InlineData(AnalyticsForecastMethod.WeeklyProfile)]
    public async Task StableForecastUsesWholeDaysAndSeparatesProjection(AnalyticsForecastMethod method)
    {
        Seed(15 * 1440, 60);
        using var store = TrafficStore.OpenAnalytics(Database);
        var engine = new TrafficAnalytics(store);
        var period = Period(14 * 24, 15 * 24);
        var at = period.Start.AddHours(12);
        var estimate = await TrafficForecast.EstimateAsync(engine, period, new(), at, method, limitBytes: 70_000);
        Assert.Equal(43_200m, estimate.Observed!.Value.Total);
        Assert.Equal(86_400m, estimate.EstimatedEndVolume!.Value.Total);
        Assert.Equal(period.Start.AddSeconds(70_000), estimate.EstimatedLimitAt);
        Assert.True(estimate.ExceedsLimit);
        var repeat = await TrafficForecast.EstimateAsync(engine, period, new(), at, method);
        Assert.Equal(estimate.EstimatedEndVolume, repeat.EstimatedEndVolume);
        var alreadyExceeded = await TrafficForecast.EstimateAsync(engine, period, new(), at, method, limitBytes: 40_000);
        Assert.True(alreadyExceeded.ExceedsLimit);
        Assert.Null(alreadyExceeded.EstimatedLimitAt);
    }

    [Fact]
    public async Task ForecastDeclinesInsufficientOrInterruptedHistory()
    {
        Seed(2 * 1440, 70);
        using var store = TrafficStore.OpenAnalytics(Database);
        var engine = new TrafficAnalytics(store);
        var shortHistory = await TrafficForecast.EstimateAsync(engine, Period(24, 48), new(), Origin.AddHours(26));
        Assert.Equal("recent_history_is_incomplete", shortHistory.UnavailableReason);
        var beyond = await TrafficForecast.EstimateAsync(engine, Period(48, 72), new(), Origin.AddHours(50));
        Assert.Equal("period_to_date_is_incomplete", beyond.UnavailableReason);
    }

    [Fact]
    public async Task WeightedAndWeeklyForecastsRespondToObservedPatterns()
    {
        Seed(15 * 1440, 10);
        using (var db = Open())
        using (var command = db.CreateCommand())
        {
            command.CommandText = """
                UPDATE traffic_minute SET bytes_received =
                  CASE WHEN ((minute_epoch - $start) / 86400) % 7 = 0 THEN 100
                       WHEN ((minute_epoch - $start) / 86400) = 13 THEN 50 ELSE 10 END;
                """;
            command.Parameters.AddWithValue("$start", Origin.ToUnixTimeSeconds());
            command.ExecuteNonQuery();
        }
        using var history = TrafficStore.OpenAnalytics(Database);
        var core = new TrafficAnalytics(history);
        var period = Period(14 * 24, 15 * 24);
        var when = period.Start.AddHours(12);
        var mean = await TrafficForecast.EstimateAsync(core, period, new(), when);
        var weighted = await TrafficForecast.EstimateAsync(core, period, new(), when, AnalyticsForecastMethod.RecencyWeighted);
        var profile = await TrafficForecast.EstimateAsync(core, period, new(), when, AnalyticsForecastMethod.WeeklyProfile);
        Assert.Equal(144_000m, profile.EstimatedEndVolume!.Value.Total);
        Assert.NotEqual(mean.EstimatedEndVolume, weighted.EstimatedEndVolume);
        Assert.True(mean.EstimatedEndVolume!.Value.Total < profile.EstimatedEndVolume.Value.Total);
    }

    [Fact]
    public async Task BudgetAlertsSurviveReopeningDeduplicateAndReset()
    {
        Seed(2 * 1440, 100);
        var id = Guid.NewGuid();
        var store = new NetworkBudgetStore(BudgetFile);
        store.Create(Budget(id, 10_000));
        using var history = TrafficStore.OpenAnalytics(Database);
        var at = Origin.AddHours(3);
        var service = new NetworkBudgetService(new(history), store);
        var first = Assert.Single(await service.EvaluateAsync(at));
        Assert.True(first.Exceeded);
        Assert.Equal(3, first.Alerts.Count);
        var reopened = new NetworkBudgetStore(BudgetFile);
        var second = Assert.Single(await new NetworkBudgetService(new(history), reopened).EvaluateAsync(at.AddMinutes(1)));
        Assert.Equal(first.Alerts, second.Alerts);
        reopened.Update(first.Budget with { Name = "Renamed fixture budget" });
        Assert.Equal(first.Alerts, reopened.ListAlerts());
        reopened.Update(first.Budget with { Limit = 9_000 });
        Assert.Empty(reopened.ListAlerts());
        var newCycle = Assert.Single(await service.EvaluateAsync(Origin.AddDays(1).AddMinutes(2)));
        Assert.Empty(newCycle.Alerts);
        Assert.Empty(reopened.ListAlerts());
        Assert.True(reopened.SetEnabled(id, false));
        Assert.False(Assert.Single(reopened.List()).Enabled);
        Assert.True(reopened.Delete(id));
        Assert.Empty(store.List());
    }

    [Fact]
    public async Task PartialBudgetCanProveAnOverageButCannotCertifyHeadroom()
    {
        Seed(30, 100);
        var store = new NetworkBudgetStore(BudgetFile);
        store.Create(Budget(Guid.NewGuid(), 1_000));
        store.Create(Budget(Guid.NewGuid(), 50_000));
        using var history = TrafficStore.OpenAnalytics(Database);
        var rows = await new NetworkBudgetService(new(history), store).EvaluateAsync(Origin.AddHours(3));
        Assert.True(rows[0].Exceeded);
        Assert.Null(rows[1].Exceeded);
        Assert.True(rows[1].RemainingIsUpperBound);
        Assert.Equal(AnalyticsQuality.Partial, rows[1].Coverage!.Quality);
    }

    [Fact]
    public async Task ConcurrentBudgetWritersKeepAllEntriesAndAnIndependentBackup()
    {
        var keys = Enumerable.Range(0, 16).Select(_ => Guid.NewGuid()).ToArray();
        await Task.WhenAll(keys.Select(key => Task.Run(() => new NetworkBudgetStore(BudgetFile).Create(Budget(key, 500)))));
        var store = new NetworkBudgetStore(BudgetFile);
        Assert.Equal(keys.Order(), store.List().Select(item => item.Id).Order());
        var backup = Path.Combine(directory, "backup.json");
        store.Backup(backup);
        Assert.Throws<IOException>(() => store.Backup(backup));
        store.Update(Budget(keys[0], 800));
        Assert.Equal(500, new NetworkBudgetStore(backup).List().Single(item => item.Id == keys[0]).LimitBytes);
        Assert.Equal(1_000_000_000, (Budget(keys[0], 1) with { Unit = BudgetUnit.GB }).LimitBytes);
        Assert.Equal(1_073_741_824, (Budget(keys[0], 1) with { Unit = BudgetUnit.GiB }).LimitBytes);
    }

    [Fact]
    public async Task AppTrafficKeepsAccountingScopesSeparateAndPropagatesLoss()
    {
        var history = new ApplicationTrafficHistory(Apps, Database);
        var app = new TrafficApplication("example", "Example", TrafficApplicationKind.Executable);
        history.Append(new AppTrafficBatch(Guid.NewGuid(), 0, Origin, Origin.AddHours(1),
            new(AppTrafficCapabilityState.Available, AppTrafficScope.TcpSocketPayloadCounters, AppTrafficPrecision.Partial, null, "fixture"),
            [new AppTrafficBucket(app, Origin, 250, 50)], EventsLost: 5));
        history.Append(new AppTrafficBatch(Guid.NewGuid(), 0, Origin, Origin.AddHours(1),
            new(AppTrafficCapabilityState.Available, AppTrafficScope.ProcessTcpUdpPayload, AppTrafficPrecision.Partial, null, "other"),
            [new AppTrafficBucket(app, Origin, 10_000, 90)]));
        using var store = TrafficStore.OpenAnalytics(Database);
        var engine = new TrafficAnalytics(store, history);
        var scope = new AnalyticsScope(AnalyticsScopeKind.Application, app.Id, "fixture", AppTrafficScope.TcpSocketPayloadCounters);
        var read = await engine.ReadAsync(new(Period(0, 2), AnalyticsGranularity.Hour, scope));
        Assert.Equal(300m, read.Observed!.Value.Total);
        Assert.Null(read.Intervals[1].Observed);
        Assert.Equal(5L, read.Coverage.ReportedEventsLost);
        Assert.Contains("only_observed_tcp_payload_udp_unmeasured", read.Coverage.Limitations);
        var rankings = await history.RankApplicationsAsync(new(Origin, Origin.AddHours(1), Count: 1));
        Assert.True(rankings.HasMore);
        Assert.Equal("other", Assert.Single(rankings.Items).Mechanism);
        Assert.Equal(1m, rankings.Items[0].ShareOfObservedTotal);
        Assert.Equal("application_scope_is_partial",
            (await TrafficForecast.EstimateAsync(engine, Period(0, 2), scope, Origin.AddHours(1))).UnavailableReason);
        Assert.False(File.Exists(Database));
    }

    [Fact]
    public async Task SqliteCancellationInterruptsAnAggregateBeforeItsFirstRow()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        db.CreateFunction("mark_reading", (long value) =>
        {
            started.TrySetResult();
            return value;
        });
        using var command = db.CreateCommand();
        command.CommandText = """
            WITH RECURSIVE numbers(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM numbers WHERE n < 100000000)
            SELECT SUM(CASE WHEN n = 1 THEN mark_reading(n) ELSE n END) FROM numbers;
            """;
        using var cancellation = new CancellationTokenSource();
        var reading = Task.Run(() =>
        {
            using var scope = SqliteReadCancellation.Observe(command, cancellation.Token);
            return Assert.Throws<SqliteException>(() => command.ExecuteScalar());
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        var error = await reading.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SqliteReadCancellation.Interrupted, error.SqliteErrorCode);
        using var check = db.CreateCommand();
        check.CommandText = "SELECT 42;";
        Assert.Equal(42L, (long)check.ExecuteScalar()!);
    }

    [Fact]
    public async Task ReportsUseStableUnitsAndEncodeUserControlledNames()
    {
        Seed(120, 3);
        using (var db = Open())
        using (var command = db.CreateCommand())
        {
            command.CommandText = "UPDATE traffic_minute SET bytes_received = 1 WHERE minute_epoch >= $boundary;";
            command.Parameters.AddWithValue("$boundary", Origin.AddHours(1).ToUnixTimeSeconds());
            command.ExecuteNonQuery();
        }
        using var store = TrafficStore.OpenAnalytics(Database);
        var analytics = new TrafficAnalytics(store);
        var snapshot = await analytics.ReadAsync(new(Period(0, 1), AnalyticsGranularity.Hour, new()));
        var comparison = await analytics.CompareAsync(Period(1, 2), Period(0, 1), new(), Origin.AddHours(2));
        var report = new AnalyticsReport(snapshot with
        {
            Ranking = [new("anything", "  =NAME <strong>&", new(1, 2), "raw_intervals")]
        }, comparison);
        var html = await Export(report, AnalyticsReportFormat.Html);
        Assert.Contains("&lt;strong&gt;&amp;", html, StringComparison.Ordinal);
        Assert.Contains("@media print", html, StringComparison.Ordinal);
        var csv = await Export(report, AnalyticsReportFormat.Csv);
        Assert.Contains("\"'  =NAME", csv, StringComparison.Ordinal);
        Assert.Contains("\"Total observed difference\",\"-120\",\"B\"", csv, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(await Export(report, AnalyticsReportFormat.Json));
        Assert.Equal(1, json.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("UTC", json.RootElement.GetProperty("statistics").GetProperty("period").GetProperty("timeZone").GetString());
    }

    private static async Task<string> Export(AnalyticsReport report, AnalyticsReportFormat format)
    {
        using var output = new MemoryStream();
        await AnalyticsReportWriter.WriteAsync(output, report, format);
        return Encoding.UTF8.GetString(output.ToArray());
    }

    private static NetworkBudget Budget(Guid id, int limit) => new(id, "Fixture budget", new(), AnalyticsDirection.Both, limit,
        BudgetUnit.Bytes, "UTC", new(BudgetCycleKind.Daily, DateOnly.FromDateTime(Origin.UtcDateTime)), [50, 100]);

    private static AnalyticsPeriod Period(int firstHour, int lastHour) => new(Origin.AddHours(firstHour), Origin.AddHours(lastHour), TimeZoneInfo.Utc);

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    private void Seed(int minutes, long bytes)
    {
        using (var store = new TrafficStore(Database)) { }
        using var database = Open();
        using var command = database.CreateCommand();
        command.CommandText = """
            INSERT INTO adapter_state VALUES ('fixture', 1, 'Synthetic interface', '', 'Ethernet', 0, 0, $last, 1);
            INSERT INTO collection_state VALUES (1, $first, $last, $first);
            WITH RECURSIVE minutes(i) AS (SELECT 0 UNION ALL SELECT i+1 FROM minutes WHERE i+1 < $length)
            INSERT INTO traffic_minute SELECT 1, $epoch + i*60, $bytes, 0, 60, 0, 60 FROM minutes;
            """;
        command.Parameters.AddWithValue("$first", Origin.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$last", Origin.AddMinutes(minutes - 1).ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$epoch", Origin.ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$length", minutes);
        command.Parameters.AddWithValue("$bytes", bytes);
        command.ExecuteNonQuery();
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
