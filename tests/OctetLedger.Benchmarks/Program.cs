using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OctetLedger.Core;

namespace OctetLedger.Benchmarks;

internal sealed record ScenarioConfig(
    string Name,
    int TotalInterfaces,
    int ActiveInterfaces,
    int Days,
    bool SimulateInterruptions,
    bool SimulateInterfaceChurn,
    bool ApplyRetention,
    int RetentionRawDays,
    bool RunQueries,
    bool MeasureInsertLoop,
    int InsertLoopMinutes = 240,
    bool ActiveInterfacesIntermittent = false,
    bool IncludeVpnInterfaces = false);

internal sealed record QueryMetric(string Name, double ElapsedMs, long AllocatedBytes, long ResultCount);

internal sealed record ScenarioResult(
    string Scenario,
    string EngineVersion,
    int SchemaVersion,
    int TotalInterfaces,
    int ActiveInterfaces,
    int Days,
    bool RetentionApplied,
    long DatabaseBytes,
    long WalBytes,
    long TotalBytesOnDisk,
    long TrafficMinuteRows,
    long ZeroSpanRows,
    long TrafficArchiveDayRows,
    long CollectionSampleRows,
    long CollectionGapRows,
    long AdapterStateRows,
    double GenerationSeconds,
    double? InsertLoopSeconds,
    double? InsertCpuMs,
    long? InsertAllocatedBytes,
    long WorkingSetBytes,
    long ExpectedTotalRx,
    long ExpectedTotalTx,
    long ActualTotalRx,
    long ActualTotalTx,
    bool TotalsExact,
    IReadOnlyList<QueryMetric> Queries,
    double? MigrationSeconds = null,
    long? MigrationTempBytes = null,
    long? PostMigrationBytes = null,
    bool? PostMigrationTotalsExact = null);

internal static class Program
{
    private static readonly DateTimeOffset BaseStart = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static int Main(string[] args)
    {
        if (args.FirstOrDefault() == "analytics") return AnalyticsScenario.Run(args[1..]);
        var outputPath = ReadOption(args, "--output") ?? "benchmark-results.json";
        var label = ReadOption(args, "--label") ?? "v0.13.0";
        var mode = ReadOption(args, "--mode") ?? "m1"; // "m1" or "full"
        var migrateFromPath = ReadOption(args, "--migrate-from");

        var scenarios = mode == "full" ? BuildFullMatrix() : [.. BuildM1Matrix()];
        var results = new List<ScenarioResult>();

        Console.WriteLine($"OctetLedger Benchmark Harness — label={label}, mode={mode}, scenarios={scenarios.Count}");
        var tempRoot = Path.Combine(Path.GetTempPath(), $"octetledger-bench-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            foreach (var scenario in scenarios)
            {
                var dbPath = Path.Combine(tempRoot, $"{scenario.Name}.db");
                try
                {
                    var result = RunScenario(scenario, label, dbPath);
                    results.Add(result);
                    PrintSummary(result);
                }
                finally
                {
                    SqliteConnection.ClearAllPools();
                    TryDeleteDbFiles(dbPath);
                }
            }

            if (migrateFromPath is not null && File.Exists(migrateFromPath))
            {
                var copyPath = Path.Combine(tempRoot, "migration-test.db");
                File.Copy(migrateFromPath, copyPath, overwrite: true);
                var migResult = RunMigrationBenchmark(copyPath, label);
                results.Add(migResult);
                PrintSummary(migResult);
                SqliteConnection.ClearAllPools();
                TryDeleteDbFiles(copyPath);
            }
            else if (args.Contains("--bench-migration", StringComparer.OrdinalIgnoreCase))
            {
                var legacyPath = Path.Combine(tempRoot, "synthetic-v6-4d-10if.db");
                SeedSyntheticV6ForMigration(legacyPath, totalInterfaces: 10, activeInterfaces: 4, days: 4);
                var migResult = RunMigrationBenchmark(legacyPath, label);
                results.Add(migResult);
                PrintSummary(migResult);
                SqliteConnection.ClearAllPools();
                TryDeleteDbFiles(legacyPath);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }

        var outputDir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(outputDir)) Directory.CreateDirectory(outputDir);
        var payload = new
        {
            label,
            mode,
            generatedAtUtc = DateTimeOffset.UtcNow,
            runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
            scenarios = results
        };
        File.WriteAllText(outputPath, JsonSerializer.Serialize(payload, JsonOptions));
        Console.WriteLine($"Saved benchmark results to {outputPath}");
        return 0;
    }

    private static IReadOnlyList<ScenarioConfig> BuildM1Matrix() =>
    [
        // Matches reported Octelyo RC1 profile: 10 interfaces (4 active, 6 idle), ~4.37 days (6,288 min)
        new("octelyo-profile-4d-10if", TotalInterfaces: 10, ActiveInterfaces: 4, Days: 4,
            SimulateInterruptions: false, SimulateInterfaceChurn: false, ApplyRetention: false, RetentionRawDays: 90,
            RunQueries: true, MeasureInsertLoop: true, InsertLoopMinutes: 120),
        // All-idle stress test (10 idle interfaces, 7 days)
        new("all-idle-7d-10if", TotalInterfaces: 10, ActiveInterfaces: 0, Days: 7,
            SimulateInterruptions: true, SimulateInterfaceChurn: false, ApplyRetention: false, RetentionRawDays: 90,
            RunQueries: true, MeasureInsertLoop: false),
        // Single active interface, 30 days
        new("active-30d-1if", TotalInterfaces: 1, ActiveInterfaces: 1, Days: 30,
            SimulateInterruptions: true, SimulateInterfaceChurn: false, ApplyRetention: false, RetentionRawDays: 90,
            RunQueries: true, MeasureInsertLoop: false),
        // 5 interfaces (2 active, 3 idle, intermittent + VPN), 30 days
        new("mixed-vpn-30d-5if", TotalInterfaces: 5, ActiveInterfaces: 2, Days: 30,
            SimulateInterruptions: true, SimulateInterfaceChurn: true, ApplyRetention: false, RetentionRawDays: 90,
            RunQueries: true, MeasureInsertLoop: false, ActiveInterfacesIntermittent: true, IncludeVpnInterfaces: true),
        // 10 interfaces (4 active, 6 idle), 90 days raw (at retention threshold)
        new("octelyo-90d-10if-raw", TotalInterfaces: 10, ActiveInterfaces: 4, Days: 90,
            SimulateInterruptions: true, SimulateInterfaceChurn: false, ApplyRetention: false, RetentionRawDays: 90,
            RunQueries: true, MeasureInsertLoop: false),
        // 20 interfaces (5 active, 15 idle), 30 days
        new("mixed-30d-20if", TotalInterfaces: 20, ActiveInterfaces: 5, Days: 30,
            SimulateInterruptions: false, SimulateInterfaceChurn: false, ApplyRetention: false, RetentionRawDays: 90,
            RunQueries: true, MeasureInsertLoop: false),
        // 1 year with 90-day retention applied (10 interfaces, 4 active)
        new("retained-1y-10if", TotalInterfaces: 10, ActiveInterfaces: 4, Days: 365,
            SimulateInterruptions: true, SimulateInterfaceChurn: false, ApplyRetention: true, RetentionRawDays: 90,
            RunQueries: true, MeasureInsertLoop: false),
        // 5 years with 90-day retention applied (10 interfaces, 4 active)
        new("retained-5y-10if", TotalInterfaces: 10, ActiveInterfaces: 4, Days: 1825,
            SimulateInterruptions: true, SimulateInterfaceChurn: false, ApplyRetention: true, RetentionRawDays: 90,
            RunQueries: true, MeasureInsertLoop: false)
    ];

    private static List<ScenarioConfig> BuildFullMatrix()
    {
        var list = BuildM1Matrix().ToList();
        list.Add(new("all-active-90d-10if", 10, 10, 90, true, false, false, 90, true, false));
        list.Add(new("all-idle-90d-20if", 20, 0, 90, true, false, false, 90, true, false));
        list.Add(new("intermittent-90d-20if", 20, 10, 90, true, true, false, 90, true, false, ActiveInterfacesIntermittent: true, IncludeVpnInterfaces: true));
        list.Add(new("retained-1y-20if", 20, 8, 365, true, true, true, 90, true, false, IncludeVpnInterfaces: true));
        list.Add(new("retained-5y-20if", 20, 8, 1825, true, true, true, 90, true, false, IncludeVpnInterfaces: true));
        return list;
    }

    private static ScenarioResult RunScenario(ScenarioConfig config, string label, string dbPath)
    {
        var genWatch = Stopwatch.StartNew();
        long expectedRx = 0;
        long expectedTx = 0;

        double? insertLoopSeconds = null;
        double? insertCpuMs = null;
        long? insertAllocBytes = null;

        // First measure realistic TrafficStore.Collect loop for scenarios that request it
        if (config.MeasureInsertLoop)
        {
            var loopPath = dbPath + ".loop.db";
            try
            {
                using var loopStore = new TrafficStore(loopPath);
                var adapters = BuildAdapters(config.TotalInterfaces, config.IncludeVpnInterfaces);
                var rx = new long[adapters.Length];
                var tx = new long[adapters.Length];
                // Baseline
                loopStore.Collect(BuildSnapshots(adapters, rx, tx, BaseStart));
                var proc = Process.GetCurrentProcess();
                var cpuBefore = proc.TotalProcessorTime;
                var allocBefore = GC.GetAllocatedBytesForCurrentThread();
                var loopWatch = Stopwatch.StartNew();
                for (var m = 1; m <= config.InsertLoopMinutes; m++)
                {
                    AdvanceCounters(rx, tx, config.ActiveInterfaces, config.ActiveInterfacesIntermittent, m);
                    loopStore.Collect(BuildSnapshots(adapters, rx, tx, BaseStart.AddMinutes(m)));
                }
                loopWatch.Stop();
                insertLoopSeconds = loopWatch.Elapsed.TotalSeconds;
                insertCpuMs = (proc.TotalProcessorTime - cpuBefore).TotalMilliseconds;
                insertAllocBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                TryDeleteDbFiles(loopPath);
            }
        }

        // Seed synthetic database using the active schema version so 1y/5y complete in seconds
        var schemaVersion = SeedSyntheticDatabase(dbPath, config, out expectedRx, out expectedTx);
        genWatch.Stop();

        var dbBytes = File.Exists(dbPath) ? new FileInfo(dbPath).Length : 0;
        var walBytes = File.Exists(dbPath + "-wal") ? new FileInfo(dbPath + "-wal").Length : 0;

        var counts = ReadTableCounts(dbPath);
        long actualRx = 0;
        long actualTx = 0;
        var queries = new List<QueryMetric>();

        using (var store = new TrafficStore(dbPath))
        {
            var endUtc = BaseStart.AddDays(config.Days);
            var totals = Measure("total-report", () => store.ReadTotalReportRows(endUtc), out var totalRows);
            queries.Add(totals with { ResultCount = totalRows.Count });
            actualRx = totalRows.Sum(r => r.BytesReceived);
            actualTx = totalRows.Sum(r => r.BytesSent);

            if (config.RunQueries)
            {
                var recentFrom = endUtc.AddDays(-1);
                var qToday = Measure("read-buckets-last-1d", () => store.ReadBuckets(recentFrom), out var todayBuckets);
                queries.Add(qToday with { ResultCount = todayBuckets.Count });

                var fourDaysFrom = endUtc.AddDays(-4);
                var q4d = Measure("read-buckets-last-4d", () => store.ReadBuckets(fourDaysFrom), out var d4Buckets);
                queries.Add(q4d with { ResultCount = d4Buckets.Count });

                var qStatus = Measure("get-status", () => store.GetStatus(), out _);
                queries.Add(qStatus with { ResultCount = 1 });

                var qHist = Measure("collection-history-7d", () => store.ReadCollectionHistory(endUtc.AddDays(-7), endUtc), out var hist);
                queries.Add(qHist with { ResultCount = hist.Days.Count });

                // v0.14.0 optimized shared query APIs
                var qBounds = Measure("get-history-bounds", () => store.GetHistoryBounds(), out _);
                queries.Add(qBounds with { ResultCount = 1 });

                var qColStatus = Measure("get-collection-status", () => store.GetCollectionStatus(), out _);
                queries.Add(qColStatus with { ResultCount = 1 });

                var qDailySql = Measure("query-daily-sql-4d", () => store.QueryAggregated(
                    TrafficAggregationGranularity.Day,
                    new TrafficQueryFilter(FromUtc: fourDaysFrom, ToUtc: endUtc)), out var dailyRows);
                queries.Add(qDailySql with { ResultCount = dailyRows.Count });

                var qPage = Measure("read-buckets-page-100", () => store.ReadBucketsPage(
                    new TrafficQueryFilter(FromUtc: fourDaysFrom, ToUtc: endUtc), 100), out var page);
                queries.Add(qPage with { ResultCount = page.Items.Count });

                var qFirstIf = Measure("read-1if-last-1d-nozero", () => store.ReadBucketsRange(
                    new TrafficQueryFilter(FromUtc: recentFrom, ToUtc: endUtc, InterfaceIds: ["Wi-Fi"], IncludeZeroTraffic: false)), out var ifBuckets);
                queries.Add(qFirstIf with { ResultCount = ifBuckets.Count });
            }
        }

        var workingSet = Process.GetCurrentProcess().WorkingSet64;
        return new ScenarioResult(
            config.Name,
            label,
            schemaVersion,
            config.TotalInterfaces,
            config.ActiveInterfaces,
            config.Days,
            config.ApplyRetention,
            dbBytes,
            walBytes,
            dbBytes + walBytes,
            counts.TrafficMinute,
            counts.ZeroSpan,
            counts.ArchiveDay,
            counts.CollectionSample,
            counts.CollectionGap,
            counts.AdapterState,
            genWatch.Elapsed.TotalSeconds,
            insertLoopSeconds,
            insertCpuMs,
            insertAllocBytes,
            workingSet,
            expectedRx,
            expectedTx,
            actualRx,
            actualTx,
            expectedRx == actualRx && expectedTx == actualTx,
            queries);
    }

    private static ScenarioResult RunMigrationBenchmark(string dbPath, string label)
    {
        var dir = Path.GetDirectoryName(dbPath)!;
        var beforeFiles = Directory.GetFiles(dir).ToHashSet(StringComparer.OrdinalIgnoreCase);
        long beforeRx = 0;
        long beforeTx = 0;
        int beforeVersion;
        using (var probe = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False"))
        {
            probe.Open();
            using var cmd = probe.CreateCommand();
            cmd.CommandText = "PRAGMA user_version;";
            beforeVersion = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            cmd.CommandText = """
                SELECT COALESCE((SELECT SUM(bytes_received) FROM traffic_minute), 0) +
                       COALESCE((SELECT SUM(bytes_received) FROM traffic_archive_day), 0),
                       COALESCE((SELECT SUM(bytes_sent) FROM traffic_minute), 0) +
                       COALESCE((SELECT SUM(bytes_sent) FROM traffic_archive_day), 0);
                """;
            using var r = cmd.ExecuteReader();
            if (r.Read()) { beforeRx = r.GetInt64(0); beforeTx = r.GetInt64(1); }
        }

        var watch = Stopwatch.StartNew();
        long afterRx = 0;
        long afterTx = 0;
        int afterVersion;
        using (var store = new TrafficStore(dbPath))
        {
            watch.Stop();
            afterVersion = TrafficStore.CurrentSchemaVersion;
            var totals = store.ReadTotalReportRows(DateTimeOffset.UtcNow);
            afterRx = totals.Sum(t => t.BytesReceived);
            afterTx = totals.Sum(t => t.BytesSent);
        }

        var tempFiles = Directory.GetFiles(dir).Where(f => !beforeFiles.Contains(f)).ToArray();
        var tempBytes = tempFiles.Sum(f => new FileInfo(f).Length);
        var afterBytes = new FileInfo(dbPath).Length;
        var counts = ReadTableCounts(dbPath);
        return new ScenarioResult(
            $"migration-v{beforeVersion}-to-v{afterVersion}",
            label,
            afterVersion,
            (int)counts.AdapterState,
            0,
            0,
            false,
            afterBytes,
            File.Exists(dbPath + "-wal") ? new FileInfo(dbPath + "-wal").Length : 0,
            afterBytes,
            counts.TrafficMinute,
            counts.ZeroSpan,
            counts.ArchiveDay,
            counts.CollectionSample,
            counts.CollectionGap,
            counts.AdapterState,
            watch.Elapsed.TotalSeconds,
            null,
            null,
            null,
            Process.GetCurrentProcess().WorkingSet64,
            beforeRx,
            beforeTx,
            afterRx,
            afterTx,
            beforeRx == afterRx && beforeTx == afterTx,
            [],
            MigrationSeconds: watch.Elapsed.TotalSeconds,
            MigrationTempBytes: tempBytes,
            PostMigrationBytes: afterBytes,
            PostMigrationTotalsExact: beforeRx == afterRx && beforeTx == afterTx);
    }

    private static int SeedSyntheticDatabase(string dbPath, ScenarioConfig config, out long expectedRx, out long expectedTx)
    {
        expectedRx = 0;
        expectedTx = 0;

        using (var init = new TrafficStore(dbPath)) { }

        int schemaVersion;
        using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        conn.Open();
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA user_version;";
            schemaVersion = Convert.ToInt32(pragma.ExecuteScalar(), CultureInfo.InvariantCulture);
            pragma.CommandText = "PRAGMA synchronous = OFF; PRAGMA journal_mode = MEMORY;";
            pragma.ExecuteNonQuery();
        }

        var adapters = BuildAdapters(config.TotalInterfaces, config.IncludeVpnInterfaces);
        var isV7 = schemaVersion >= 7;
        var rawDays = config.ApplyRetention ? Math.Min(config.Days, config.RetentionRawDays) : config.Days;
        var archivedDays = config.ApplyRetention ? Math.Max(0, config.Days - rawDays) : 0;

        using var tx = conn.BeginTransaction();
        using (var insAdapter = conn.CreateCommand())
        {
            insAdapter.Transaction = tx;
            insAdapter.CommandText = isV7
                ? "INSERT INTO adapter_state(interface_id, adapter_key, name, description, type, last_received, last_sent, last_seen_utc, last_observed_active) VALUES ($id,$key,$name,$desc,$type,0,0,$seen,1);"
                : "INSERT INTO adapter_state(interface_id, name, description, type, last_received, last_sent, last_seen_utc, last_observed_active) VALUES ($id,$name,$desc,$type,0,0,$seen,1);";
            var endStr = BaseStart.AddDays(config.Days).ToString("O", CultureInfo.InvariantCulture);
            for (var i = 0; i < adapters.Length; i++)
            {
                insAdapter.Parameters.Clear();
                insAdapter.Parameters.AddWithValue("$id", adapters[i].Id);
                if (isV7) insAdapter.Parameters.AddWithValue("$key", i + 1);
                insAdapter.Parameters.AddWithValue("$name", adapters[i].Name);
                insAdapter.Parameters.AddWithValue("$desc", adapters[i].Description);
                insAdapter.Parameters.AddWithValue("$type", adapters[i].Type);
                insAdapter.Parameters.AddWithValue("$seen", endStr);
                insAdapter.ExecuteNonQuery();
            }
        }

        // Seed archived days directly (respecting real retention semantics)
        if (archivedDays > 0)
        {
            using var insArch = conn.CreateCommand();
            insArch.Transaction = tx;
            insArch.CommandText = isV7
                ? "INSERT INTO traffic_archive_day(adapter_key, day_epoch, bytes_received, bytes_sent, interval_seconds, peak_bytes_per_second, longest_interval_seconds) VALUES ($id,$day,$rx,$tx,86400,$peak,60);"
                : "INSERT INTO traffic_archive_day(interface_id, day_utc, bytes_received, bytes_sent, interval_seconds, peak_bytes_per_second, longest_interval_seconds) VALUES ($id,$day,$rx,$tx,86400,$peak,60);";
            using var insColArch = conn.CreateCommand();
            insColArch.Transaction = tx;
            insColArch.CommandText = "INSERT INTO collection_archive_day(day_utc, observations, measured_intervals, zero_intervals, no_active_observations) VALUES ($day,1440,$m,$z,0);";
            for (var d = 0; d < archivedDays; d++)
            {
                var day = BaseStart.AddDays(d);
                var dayIso = day.ToString("O", CultureInfo.InvariantCulture);
                var dayEpoch = day.ToUnixTimeSeconds();
                var measuredDay = 1440 * adapters.Length;
                var zeroDay = 1440 * (adapters.Length - config.ActiveInterfaces);
                insColArch.Parameters.Clear();
                insColArch.Parameters.AddWithValue("$day", dayIso);
                insColArch.Parameters.AddWithValue("$m", measuredDay);
                insColArch.Parameters.AddWithValue("$z", zeroDay);
                insColArch.ExecuteNonQuery();

                for (var i = 0; i < adapters.Length; i++)
                {
                    var isActive = i < config.ActiveInterfaces;
                    var dRx = isActive ? (long)(1440 * (12_000 + i * 3_500)) : 0L;
                    var dTx = isActive ? (long)(1440 * (3_000 + i * 900)) : 0L;
                    expectedRx += dRx;
                    expectedTx += dTx;
                    insArch.Parameters.Clear();
                    insArch.Parameters.AddWithValue("$id", isV7 ? i + 1 : adapters[i].Id);
                    insArch.Parameters.AddWithValue("$day", isV7 ? dayEpoch : dayIso);
                    insArch.Parameters.AddWithValue("$rx", dRx);
                    insArch.Parameters.AddWithValue("$tx", dTx);
                    insArch.Parameters.AddWithValue("$peak", isActive ? (dRx + dTx) / 1440.0 / 60.0 : 0.0);
                    insArch.ExecuteNonQuery();
                }
            }
        }

        // Seed raw minutes
        var rawStart = BaseStart.AddDays(archivedDays);
        var totalMinutes = rawDays * 1440;
        var rng = new Random(140042);

        using var insMin = conn.CreateCommand();
        insMin.Transaction = tx;
        insMin.CommandText = isV7
            ? "INSERT INTO traffic_minute(adapter_key, minute_epoch, bytes_received, bytes_sent, interval_seconds, peak_bytes_per_second, longest_interval_seconds) VALUES ($k,$m,$rx,$tx,60,$peak,60);"
            : "INSERT INTO traffic_minute(interface_id, minute_utc, bytes_received, bytes_sent, interval_seconds, peak_bytes_per_second, longest_interval_seconds) VALUES ($k,$m,$rx,$tx,60,$peak,60);";
        var pMinK = insMin.Parameters.Add("$k", isV7 ? SqliteType.Integer : SqliteType.Text);
        var pMinM = insMin.Parameters.Add("$m", isV7 ? SqliteType.Integer : SqliteType.Text);
        var pMinRx = insMin.Parameters.Add("$rx", SqliteType.Integer);
        var pMinTx = insMin.Parameters.Add("$tx", SqliteType.Integer);
        var pMinPeak = insMin.Parameters.Add("$peak", SqliteType.Real);

        SqliteCommand? insZero = null;
        SqliteParameter? pZK = null, pZS = null, pZE = null, pZC = null, pZT = null;
        if (isV7)
        {
            insZero = conn.CreateCommand();
            insZero.Transaction = tx;
            insZero.CommandText = "INSERT INTO traffic_zero_span(adapter_key, start_minute_epoch, end_minute_epoch, interval_count, total_interval_seconds, longest_interval_seconds) VALUES ($k,$s,$e,$c,$t,60);";
            pZK = insZero.Parameters.Add("$k", SqliteType.Integer);
            pZS = insZero.Parameters.Add("$s", SqliteType.Integer);
            pZE = insZero.Parameters.Add("$e", SqliteType.Integer);
            pZC = insZero.Parameters.Add("$c", SqliteType.Integer);
            pZT = insZero.Parameters.Add("$t", SqliteType.Real);
        }

        using var insSample = conn.CreateCommand();
        insSample.Transaction = tx;
        insSample.CommandText = isV7
            ? "INSERT INTO collection_sample(captured_epoch_ms, measured_intervals, zero_intervals, no_active_interfaces) VALUES ($t,$m,$z,0);"
            : "INSERT INTO collection_sample(captured_utc, measured_intervals, zero_intervals, no_active_interfaces) VALUES ($t,$m,$z,0);";
        var pST = insSample.Parameters.Add("$t", isV7 ? SqliteType.Integer : SqliteType.Text);
        var pSM = insSample.Parameters.Add("$m", SqliteType.Integer);
        var pSZ = insSample.Parameters.Add("$z", SqliteType.Integer);

        // Track open UTC-hour zero span per adapter for v7
        var openStart = new long[adapters.Length];
        var openEnd = new long[adapters.Length];
        var openCount = new int[adapters.Length];
        Array.Fill(openStart, -1);

        void FlushZero(int idx)
        {
            if (insZero is null || openCount[idx] <= 0) return;
            pZK!.Value = idx + 1;
            pZS!.Value = openStart[idx];
            pZE!.Value = openEnd[idx];
            pZC!.Value = openCount[idx];
            pZT!.Value = openCount[idx] * 60.0;
            insZero.ExecuteNonQuery();
            openStart[idx] = -1;
            openCount[idx] = 0;
        }

        var gapCount = 0;
        for (var m = 0; m < totalMinutes; m++)
        {
            // Simulate a 15-minute collector interruption every 14 days
            if (config.SimulateInterruptions && m > 0 && (m % 20160) is >= 100 and < 115)
            {
                if (m % 20160 == 100)
                {
                    gapCount++;
                    using var insGap = conn.CreateCommand();
                    insGap.Transaction = tx;
                    insGap.CommandText = "INSERT INTO collection_gap(start_utc, end_utc, reason, interface_id, interface_name) VALUES ($s,$e,'unknown_collection_gap',NULL,NULL);";
                    insGap.Parameters.AddWithValue("$s", rawStart.AddMinutes(m).ToString("O", CultureInfo.InvariantCulture));
                    insGap.Parameters.AddWithValue("$e", rawStart.AddMinutes(m + 15).ToString("O", CultureInfo.InvariantCulture));
                    insGap.ExecuteNonQuery();
                    if (isV7)
                        for (var i = 0; i < adapters.Length; i++) FlushZero(i);
                }
                continue;
            }

            var at = rawStart.AddMinutes(m);
            var epochSec = at.ToUnixTimeSeconds();
            var atIso = at.ToString("O", CultureInfo.InvariantCulture);
            var zeroInFrame = 0;
            var measuredInFrame = 0;

            for (var i = 0; i < adapters.Length; i++)
            {
                var isActive = i < config.ActiveInterfaces;
                if (config.SimulateInterfaceChurn && i == adapters.Length - 1 && m % 5000 >= 2500)
                    continue;

                var hasTraffic = isActive && (!config.ActiveInterfacesIntermittent || (m % 10) < 3);
                long rx = hasTraffic ? 1024 + rng.Next(0, 65536) : 0;
                long txBytes = hasTraffic ? 512 + rng.Next(0, 16384) : 0;
                measuredInFrame++;
                if (rx == 0 && txBytes == 0) zeroInFrame++;
                expectedRx += rx;
                expectedTx += txBytes;

                if (isV7 && rx == 0 && txBytes == 0)
                {
                    if (openCount[i] > 0 && openStart[i] / 3600 == epochSec / 3600 && openEnd[i] + 60 == epochSec)
                    {
                        openEnd[i] = epochSec;
                        openCount[i]++;
                    }
                    else
                    {
                        FlushZero(i);
                        openStart[i] = epochSec;
                        openEnd[i] = epochSec;
                        openCount[i] = 1;
                    }
                }
                else
                {
                    pMinK.Value = isV7 ? i + 1 : adapters[i].Id;
                    pMinM.Value = isV7 ? epochSec : atIso;
                    pMinRx.Value = rx;
                    pMinTx.Value = txBytes;
                    pMinPeak.Value = (rx + txBytes) / 60.0;
                    insMin.ExecuteNonQuery();
                }
            }

            pST.Value = isV7 ? at.ToUnixTimeMilliseconds() : atIso;
            pSM.Value = measuredInFrame;
            pSZ.Value = zeroInFrame;
            insSample.ExecuteNonQuery();
        }

        if (isV7)
            for (var i = 0; i < adapters.Length; i++) FlushZero(i);

        using (var colState = conn.CreateCommand())
        {
            colState.Transaction = tx;
            colState.CommandText = "INSERT INTO collection_state(id, tracking_started_utc, last_success_utc, raw_history_from_utc) VALUES (1,$s,$l,$r);";
            colState.Parameters.AddWithValue("$s", BaseStart.ToString("O", CultureInfo.InvariantCulture));
            colState.Parameters.AddWithValue("$l", BaseStart.AddDays(config.Days).AddMinutes(-1).ToString("O", CultureInfo.InvariantCulture));
            colState.Parameters.AddWithValue("$r", rawStart.ToString("O", CultureInfo.InvariantCulture));
            colState.ExecuteNonQuery();
        }

        tx.Commit();
        insZero?.Dispose();
        using (var restorePragma = conn.CreateCommand())
        {
            restorePragma.CommandText = "PRAGMA journal_mode = DELETE; PRAGMA synchronous = FULL;";
            restorePragma.ExecuteNonQuery();
        }
        return schemaVersion;
    }

    private static void SeedSyntheticV6ForMigration(string dbPath, int totalInterfaces, int activeInterfaces, int days)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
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
                    PRIMARY KEY (interface_id, minute_utc), FOREIGN KEY (interface_id) REFERENCES adapter_state(interface_id));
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
        var adapters = BuildAdapters(totalInterfaces, false);
        var rng = new Random(140042);
        var endStr = BaseStart.AddDays(days).AddMinutes(-1).ToString("O", CultureInfo.InvariantCulture);
        using var tx = conn.BeginTransaction();
        foreach (var a in adapters)
        {
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO adapter_state VALUES ($id,$n,$d,$t,0,0,$s,1);";
            ins.Parameters.AddWithValue("$id", a.Id);
            ins.Parameters.AddWithValue("$n", a.Name);
            ins.Parameters.AddWithValue("$d", a.Description);
            ins.Parameters.AddWithValue("$t", a.Type);
            ins.Parameters.AddWithValue("$s", endStr);
            ins.ExecuteNonQuery();
        }
        using (var insMin = conn.CreateCommand())
        {
            insMin.Transaction = tx;
            insMin.CommandText = "INSERT INTO traffic_minute VALUES ($id,$m,$rx,$tx,60,$p,60);";
            var pId = insMin.Parameters.Add("$id", SqliteType.Text);
            var pM = insMin.Parameters.Add("$m", SqliteType.Text);
            var pRx = insMin.Parameters.Add("$rx", SqliteType.Integer);
            var pTx = insMin.Parameters.Add("$tx", SqliteType.Integer);
            var pP = insMin.Parameters.Add("$p", SqliteType.Real);
            using var insSample = conn.CreateCommand();
            insSample.Transaction = tx;
            insSample.CommandText = "INSERT INTO collection_sample(captured_utc,measured_intervals,zero_intervals,no_active_interfaces) VALUES ($t,$m,$z,0);";
            var pST = insSample.Parameters.Add("$t", SqliteType.Text);
            var pSM = insSample.Parameters.Add("$m", SqliteType.Integer);
            var pSZ = insSample.Parameters.Add("$z", SqliteType.Integer);
            for (var m = 0; m < days * 1440; m++)
            {
                var iso = BaseStart.AddMinutes(m).ToString("O", CultureInfo.InvariantCulture);
                for (var i = 0; i < adapters.Length; i++)
                {
                    var isAct = i < activeInterfaces;
                    var rx = isAct ? 1024L + rng.Next(0, 65536) : 0L;
                    var txB = isAct ? 512L + rng.Next(0, 16384) : 0L;
                    pId.Value = adapters[i].Id;
                    pM.Value = iso;
                    pRx.Value = rx;
                    pTx.Value = txB;
                    pP.Value = (rx + txB) / 60.0;
                    insMin.ExecuteNonQuery();
                }
                pST.Value = iso;
                pSM.Value = totalInterfaces;
                pSZ.Value = totalInterfaces - activeInterfaces;
                insSample.ExecuteNonQuery();
            }
        }
        using (var st = conn.CreateCommand())
        {
            st.Transaction = tx;
            st.CommandText = "INSERT INTO collection_state VALUES (1,$s,$l,$s);";
            st.Parameters.AddWithValue("$s", BaseStart.ToString("O", CultureInfo.InvariantCulture));
            st.Parameters.AddWithValue("$l", endStr);
            st.ExecuteNonQuery();
        }
        tx.Commit();
        using var restore = conn.CreateCommand();
        restore.CommandText = "PRAGMA journal_mode = DELETE; PRAGMA synchronous = FULL;";
        restore.ExecuteNonQuery();
    }

    private static (string Id, string Name, string Description, string Type)[] BuildAdapters(int count, bool includeVpn)
    {
        var list = new (string Id, string Name, string Description, string Type)[count];
        for (var i = 0; i < count; i++)
        {
            if (includeVpn && i == count - 1)
                list[i] = ($"{{{i + 1:D8}-0000-4000-8000-000000000001}}", "Tailscale", "Tailscale Tunnel", "Tunnel");
            else if (includeVpn && i == count - 2 && count >= 3)
                list[i] = ($"{{{i + 1:D8}-0000-4000-8000-000000000001}}", "wg0", "WireGuard Tunnel", "Tunnel");
            else if (i == 0)
                list[i] = ($"{{{i + 1:D8}-0000-4000-8000-000000000001}}", "Wi-Fi", "Intel(R) Wi-Fi 6 AX201", "Wireless80211");
            else
                list[i] = ($"{{{i + 1:D8}-0000-4000-8000-000000000001}}", $"Adapter-{i}", $"Synthetic Ethernet Adapter {i}", "Ethernet");
        }
        return list;
    }

    private static NetworkInterfaceSnapshot[] BuildSnapshots(
        (string Id, string Name, string Description, string Type)[] adapters,
        long[] rx, long[] tx, DateTimeOffset at)
    {
        var arr = new NetworkInterfaceSnapshot[adapters.Length];
        for (var i = 0; i < adapters.Length; i++)
            arr[i] = new NetworkInterfaceSnapshot(adapters[i].Id, adapters[i].Name, adapters[i].Description, adapters[i].Type, "Up", 1_000_000_000, rx[i], tx[i], at);
        return arr;
    }

    private static void AdvanceCounters(long[] rx, long[] tx, int activeCount, bool intermittent, int minute)
    {
        for (var i = 0; i < activeCount && i < rx.Length; i++)
        {
            if (intermittent && (minute % 10) >= 3) continue;
            rx[i] += 1024 + ((minute * 131 + i * 17) % 65536);
            tx[i] += 512 + ((minute * 97 + i * 13) % 16384);
        }
    }

    private static (long TrafficMinute, long ZeroSpan, long ArchiveDay, long CollectionSample, long CollectionGap, long AdapterState) ReadTableCounts(string dbPath)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
        conn.Open();
        long Count(string table)
        {
            using var check = conn.CreateCommand();
            check.CommandText = "SELECT 1 FROM sqlite_schema WHERE type='table' AND name=$n;";
            check.Parameters.AddWithValue("$n", table);
            if (check.ExecuteScalar() is null) return 0;
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT COUNT(*) FROM {table};";
            return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        return (Count("traffic_minute"), Count("traffic_zero_span"), Count("traffic_archive_day"),
                Count("collection_sample"), Count("collection_gap"), Count("adapter_state"));
    }

    private static QueryMetric Measure<T>(string name, Func<T> action, out T result)
    {
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var watch = Stopwatch.StartNew();
        result = action();
        watch.Stop();
        var alloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        return new QueryMetric(name, Math.Round(watch.Elapsed.TotalMilliseconds, 3), alloc, 0);
    }

    private static void PrintSummary(ScenarioResult r)
    {
        var mb = r.TotalBytesOnDisk / (1024.0 * 1024.0);
        Console.WriteLine($"  [{r.Scenario}] schema=v{r.SchemaVersion} size={mb:F2} MiB " +
                          $"min={r.TrafficMinuteRows} zeroSpans={r.ZeroSpanRows} arch={r.TrafficArchiveDayRows} samples={r.CollectionSampleRows} " +
                          $"exact={r.TotalsExact} gen={r.GenerationSeconds:F2}s");
        foreach (var q in r.Queries)
            Console.WriteLine($"      {q.Name,-24}: {q.ElapsedMs,8:F3} ms  alloc={q.AllocatedBytes / 1024.0,9:F1} KiB  rows={q.ResultCount}");
    }

    private static string? ReadOption(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        return null;
    }

    private static void TryDeleteDbFiles(string dbPath)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            var path = dbPath + suffix;
            try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { }
        }
    }
}
