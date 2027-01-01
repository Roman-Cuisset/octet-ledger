using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OctetLedger.Core;

namespace OctetLedger.Benchmarks;

internal static class AnalyticsScenario
{
    internal static int Run(string[] args)
    {
        if (args.Length is < 3 or > 4 ||
            !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var days) || days is < 1 or > 1830 ||
            !int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out var appCount) || appCount is < 0 or > 500)
        {
            Console.Error.WriteLine("analytics <new-directory> <days 1..1830> <applications 0..500> [as-of ISO-8601]");
            return 2;
        }
        var root = Path.GetFullPath(args[0]);
        if (Directory.Exists(root) || File.Exists(root)) throw new IOException("Choose a new directory for the synthetic fixture.");
        var at = args.Length == 4 ? DateTimeOffset.Parse(args[3], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal)
            : DateTimeOffset.UtcNow;
        at = DateTimeOffset.FromUnixTimeSeconds(at.ToUnixTimeSeconds() / 60 * 60);
        var midnight = new DateTimeOffset(at.UtcDateTime.Date, TimeSpan.Zero);
        var start = midnight.AddDays(-days);
        var rawStart = days > 90 ? midnight.AddDays(-90) : start;
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "octetledger.db");
        var apps = new ApplicationTrafficHistory(Path.Combine(root, "octetledger-apps.db"), path);
        using (var initialize = new TrafficStore(path)) { }
        SeedInterfaceHistory(path, start, rawStart, at);
        SeedApplicationHistory(apps, start, at, appCount);
        SeedBudgets(root, midnight);
        using var reader = TrafficStore.OpenAnalytics(path);
        var analytics = new TrafficAnalytics(reader, apps, "synthetic-ethernet", TimeZoneInfo.Utc);
        var period = new AnalyticsPeriod(start, at, TimeZoneInfo.Utc);
        var query = new AnalyticsQuery(period, AnalyticsGranularity.Day, new AnalyticsScope());
        var report = analytics.ReadAsync(query).GetAwaiter().GetResult();
        var rank = apps.RankApplicationsAsync(new(period.Start, period.End)).GetAwaiter().GetResult();
        var metrics = new List<object>();
        for (var sample = 0; sample < 5; sample++)
        {
            var threadBytes = GC.GetAllocatedBytesForCurrentThread();
            var elapsed = Stopwatch.StartNew();
            var result = analytics.ReadAsync(query).GetAwaiter().GetResult();
            metrics.Add(new
            {
                elapsedMs = elapsed.Elapsed.TotalMilliseconds,
                callerAllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - threadBytes,
                intervals = result.Intervals.Count
            });
        }
        using var process = Process.GetCurrentProcess();
        var today = AnalyticsCalendar.Resolve(AnalyticsPreset.Today, at == midnight ? at.AddMinutes(-1) : at, TimeZoneInfo.Utc);
        var previous = AnalyticsCalendar.Reference(today, AnalyticsPreset.Today, AnalyticsReference.Previous);
        var budgets = new NetworkBudgetStore(Path.Combine(root, "budgets.json"));
        var operations = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["statistics"] = Measure(() => analytics.ReadAsync(query).GetAwaiter().GetResult().Intervals.Count),
            ["comparison"] = Measure(() => analytics.CompareAsync(today, previous, query.Scope, at).GetAwaiter().GetResult()
                .Current.Observed is null ? 0 : 1),
            ["applicationRanking"] = Measure(() => apps.RankApplicationsAsync(new(period.Start, period.End))
                .GetAwaiter().GetResult().Items.Count),
            ["forecast"] = Measure(() => TrafficForecast.EstimateAsync(analytics, today, query.Scope, at)
                .GetAwaiter().GetResult().EstimatedEndVolume is null ? 0 : 1),
            ["budgetsPreview"] = Measure(() => new NetworkBudgetService(analytics, budgets).EvaluateAsync(at, persistAlerts: false)
                .GetAwaiter().GetResult().Count)
        };
        var export = new AnalyticsReport(report, Applications: rank.Items, ApplicationCoverage: rank.Coverage);
        foreach (var format in new[] { AnalyticsReportFormat.Json, AnalyticsReportFormat.Csv, AnalyticsReportFormat.Html })
        {
            operations[format.ToString()] = Measure(() =>
            {
                using var output = new FileStream(Path.Combine(root, "report-test.tmp"), FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 4096, FileOptions.DeleteOnClose);
                AnalyticsReportWriter.WriteAsync(output, export, format).GetAwaiter().GetResult();
                return output.Length;
            });
        }
        process.Refresh();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            days,
            appCount,
            at,
            bytes = report.Observed?.Total,
            interfaceDbBytes = new FileInfo(path).Length,
            applicationRowsOnFirstPage = rank.Items.Count,
            metrics,
            operations,
            applicationDbBytes = File.Exists(Path.Combine(root, "octetledger-apps.db"))
                ? new FileInfo(Path.Combine(root, "octetledger-apps.db")).Length : 0,
            budgetFileBytes = new FileInfo(Path.Combine(root, "budgets.json")).Length,
            peakWorkingSetBytes = process.PeakWorkingSet64,
            totalCpuMs = process.TotalProcessorTime.TotalMilliseconds
        }));
        return report.Observed is { Total: > 0 } ? 0 : 1;

        object[] Measure(Func<long> action)
        {
            var samples = new object[5];
            for (var sample = 0; sample < samples.Length; sample++)
            {
                process.Refresh();
                var cpu = process.TotalProcessorTime;
                var allocated = GC.GetTotalAllocatedBytes(precise: true);
                var elapsed = Stopwatch.StartNew();
                var size = action();
                elapsed.Stop();
                var allocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - allocated;
                process.Refresh();
                samples[sample] = new
                {
                    elapsedMs = elapsed.Elapsed.TotalMilliseconds,
                    cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds,
                    allocatedBytes,
                    result = size
                };
            }
            return samples;
        }
    }

    private static void SeedInterfaceHistory(string path, DateTimeOffset start, DateTimeOffset rawStart, DateTimeOffset end)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO adapter_state VALUES
              ('synthetic-ethernet', 1, 'Studio Ethernet', 'Synthetic wired interface', 'Ethernet', 0, 0, $end, 1),
              ('synthetic-vpn', 2, 'Example tunnel with a deliberately long adapter name', 'Synthetic VPN tunnel', 'Tunnel', 0, 0, $end, 0);
            INSERT INTO collection_state VALUES (1, $first, $end, $rawFirst);
            WITH RECURSIVE timeline(i) AS (SELECT 0 UNION ALL SELECT i+1 FROM timeline WHERE i+1 < $minutes)
            INSERT INTO traffic_minute
              SELECT 1, $epoch + i*60,
                     112000 + (i/1440*17%11)*46000 + (i%1440 BETWEEN 660 AND 1140)*240000 + (i%255=0)*880000,
                     38000 + (i/1440*7%13)*13000 + (i%1440 BETWEEN 750 AND 1200)*42000,
                     60, 0, 60 FROM timeline
              WHERE NOT ($epoch+i*60 >= $gapStart AND $epoch+i*60 < $gapEnd);
            WITH RECURSIVE archive(i) AS (SELECT 0 WHERE $archived > 0 UNION ALL SELECT i+1 FROM archive WHERE i+1 < $archived)
            INSERT INTO traffic_archive_day SELECT 1, $firstEpoch+i*86400, 370000000+i%11*27000000,
              100000000+i%13*5200000, 86400, 0, 60 FROM archive;
            INSERT INTO collection_gap(start_utc,end_utc,reason)
              SELECT $gapFirst,$gapLast,'unknown_collection_gap' WHERE $gapStart > $epoch;
            """;
        var gapEnd = new DateTimeOffset(end.UtcDateTime.Date, TimeSpan.Zero).AddDays(-10);
        var gapStart = gapEnd.AddDays(-2);
        command.Parameters.AddWithValue("$first", start.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$rawFirst", rawStart.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$end", end.AddMinutes(-1).ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$epoch", rawStart.ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$firstEpoch", start.ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$minutes", (long)(end - rawStart).TotalMinutes);
        command.Parameters.AddWithValue("$archived", (long)(rawStart - start).TotalDays);
        command.Parameters.AddWithValue("$gapStart", gapStart.ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$gapEnd", gapEnd.ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$gapFirst", gapStart.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$gapLast", gapEnd.ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private static void SeedApplicationHistory(ApplicationTrafficHistory history, DateTimeOffset start, DateTimeOffset end, int count)
    {
        if (count == 0) return;
        string[] names = ["Browser", "Video conference", "Workspace sync", "Package manager", "Studio audio"];
        var apps = Enumerable.Range(0, count).Select(i => new TrafficApplication(
            FormattableString.Invariant($"fixture:app:{i}"),
            i < names.Length ? names[i] : i == 5 ? "Synthetic application with a deliberately long display name for the responsive layout"
                : FormattableString.Invariant($"Synthetic application {i:D3}"), TrafficApplicationKind.Executable)).ToArray();
        var mechanism = new AppTrafficAvailability(AppTrafficCapabilityState.Available, AppTrafficScope.ProcessTcpUdpPayload,
            AppTrafficPrecision.Partial, null, "windows-etw");
        var capture = Guid.Parse("15000000-0000-4000-8000-000000000000");
        var index = 0;
        for (var day = start; day.AddHours(1) <= end; day = day.AddDays(1))
        {
            var dayEnd = day.AddDays(1) < end ? day.AddDays(1) : end;
            var values = new List<AppTrafficBucket>();
            for (var hour = day; hour.AddHours(1) <= dayEnd; hour = hour.AddHours(8))
                for (var app = 0; app < count; app++)
                    values.Add(new(apps[app], hour, 20_000_000 / (app + 1) + hour.Hour * 1750, 3_000_000 / (app + 1)));
            history.Append(new(capture, index++, day, dayEnd, mechanism, values,
                EventsLost: index % 13 == 0 ? 8 : 0, OverflowObservations: 0));
        }
    }

    private static void SeedBudgets(string root, DateTimeOffset at)
    {
        var storage = new NetworkBudgetStore(Path.Combine(root, "budgets.json"));
        var day = DateOnly.FromDateTime(at.UtcDateTime);
        storage.Create(new(Guid.Parse("01000000-0000-4000-8000-000000000001"), "Home internet", new(), AnalyticsDirection.Both,
            3, BudgetUnit.GB, "UTC", new(BudgetCycleKind.Monthly, day.AddMonths(-2)), [50, 75, 90, 100]));
        storage.Create(new(Guid.Parse("01000000-0000-4000-8000-000000000002"), "Daily upload allowance", new(), AnalyticsDirection.Sent,
            750, BudgetUnit.MB, "UTC", new(BudgetCycleKind.Daily, day), [50, 80, 100]));
        storage.Create(new(Guid.Parse("01000000-0000-4000-8000-000000000003"), "Conference application", new(AnalyticsScopeKind.Application,
            "fixture:app:1", "windows-etw", AppTrafficScope.ProcessTcpUdpPayload), AnalyticsDirection.Both,
            1, BudgetUnit.GB, "UTC", new(BudgetCycleKind.Billing, day.AddMonths(-1)), [75, 100]));
    }
}
