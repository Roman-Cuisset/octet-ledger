using System.Globalization;
using System.Text.Json;
using OctetLedger.Core;
using static OctetLedger.Cli.CommandLineArguments;

namespace OctetLedger.Cli;

internal static class AnalyticsCommand
{
    internal const string Help = """
        octetledger stats|compare|forecast|report [options]
          --period today|week|month|year|all-time    Default month
          --from YYYY-MM-DD --to YYYY-MM-DD         Custom dates (exclusive end)
          --zone <IANA-or-Windows-ID>                Default system time zone
          --granularity hour|day|week|month|year|total
          --interface <stored-ID>
          --application <ID> --mechanism <source> --app-scope <scope>
          --sort total|received|sent|name --limit N --offset N
          --format text|json|csv|html
          --reference previous|previous-year
          --reference-from YYYY-MM-DD --reference-to YYYY-MM-DD
          --full                                    Keep the full reference period
          --forecast-method recent-mean|recency-weighted|weekly-profile
          --limit-bytes N --direction both|received|sent
          --include comparison,forecast,applications,budgets,alerts
          --output <new-file>                       Default standard output

        octetledger budget list|evaluate [--json]
        octetledger budget create|update <budget.json>   create supplies a fresh ID
        octetledger budget enable|disable|delete <ID>
        octetledger budget backup <new-file>
        octetledger budget [status|set <size>|remove]     Legacy monthly settings
        octetledger alerts [--evaluate] [--json]
        """;

    private static readonly string[] ValueOptions =
    [
        "--period", "--from", "--to", "--zone", "--granularity", "--interface", "--application",
        "--mechanism", "--app-scope", "--sort", "--limit", "--offset", "--format", "--reference",
        "--reference-from", "--reference-to", "--forecast-method", "--limit-bytes", "--direction", "--include", "--output"
    ];
    private static readonly JsonSerializerOptions Json = AnalyticsReportWriter.JsonOptions;

    internal static async Task<int> RunAsync(string command, string[] args)
    {
        if (args is ["--help"] or ["-h"]) { Console.WriteLine(Help); return 0; }
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, signal) => { signal.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            if (command is "budget" or "alerts")
                return await BudgetsAsync(command, args, cancellation.Token);
            if (!ValidateOptions(args, ["--full", "--json"], ValueOptions)) return 2;
            var format = HasFlag(args, "--json") ? AnalyticsReportFormat.Json : Parse(ReadOption(args, "--format"), AnalyticsReportFormat.Text);
            var at = MinuteNow();
            var options = ParseOptions(key => ReadOption(args, "--" + key), HasFlag(args, "--full"), command);
            using var history = TrafficStore.OpenAnalytics();
            var report = await ReadAsync(history, options, at, cancellation.Token);
            var path = ReadOption(args, "--output");
            using var stream = path is null ? Console.OpenStandardOutput() : new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            await AnalyticsReportWriter.WriteAsync(stream, report, format, cancellation.Token);
            return 0;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return 130; }
        catch (Exception error) when (error is ArgumentException or FormatException or JsonException or KeyNotFoundException)
        {
            Console.Error.WriteLine($"OctetLedger: {error.Message}");
            return 2;
        }
        finally { Console.CancelKeyPress -= cancel; }
    }

    internal static DateTimeOffset MinuteNow() =>
        DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60 * 60);

    internal static TrafficAnalytics Engine(TrafficStore history, ApplicationTrafficHistory? appHistory = null) =>
        new(history, appHistory ?? new ApplicationTrafficHistory(), OctetLedgerSettings.Load().PreferredInterfaceId);

    internal static AnalyticsOptions ParseOptions(Func<string, string?> option, bool full, string command)
    {
        var zone = TimeZoneInfo.Local;
        if (option("zone") is { } zoneId)
        {
            if (zoneId.Length > 128) throw new ArgumentException("Time zone ID is too long.");
            try { zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId); }
            catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException)
            { throw new ArgumentException("Unknown or invalid time zone.", error); }
        }
        var main = ReadDates(option("from"), option("to"), zone);
        if (main is not null && option("period") is not null)
            throw new ArgumentException("Select a preset or custom dates.");
        var preset = Parse(option("period"), AnalyticsPreset.Month);
        var granularity = Parse(option("granularity"), preset switch
        {
            AnalyticsPreset.Today => AnalyticsGranularity.Hour,
            AnalyticsPreset.AllTime => AnalyticsGranularity.Year,
            AnalyticsPreset.Year => AnalyticsGranularity.Month,
            _ => AnalyticsGranularity.Day
        });
        var reference = ReadDates(option("reference-from"), option("reference-to"), zone);
        if (reference is not null && option("reference") is not null)
            throw new ArgumentException("Select a reference preset or reference dates.");
        var selector = option("interface");
        var application = option("application");
        var mechanism = option("mechanism");
        var scope = option("app-scope");
        if (application is not null && (selector is not null || mechanism is null || scope is null) ||
            application is null && (mechanism is not null || scope is not null))
            throw new ArgumentException("Use --interface or the three application scope options together.");
        var perimeter = application is not null ? new AnalyticsScope(AnalyticsScopeKind.Application, application, mechanism,
            Parse(scope, AppTrafficScope.Unknown)) : selector is null ? new AnalyticsScope() : new(AnalyticsScopeKind.Interface, selector);
        var include = (option("include") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        if (include.Any(section => section is not ("comparison" or "forecast" or "applications" or "budgets" or "alerts")))
            throw new ArgumentException("Invalid report section.");
        if (command == "compare") include.Add("comparison");
        if (command == "forecast") include.Add("forecast");
        long? forecastLimit = null;
        if (option("limit-bytes") is { } limit)
        {
            if (!long.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) || bytes <= 0)
                throw new ArgumentException("The forecast limit must be a positive integer byte count.");
            forecastLimit = bytes;
        }
        return new(preset, zone, main, granularity, perimeter, Parse(option("sort"), AnalyticsSort.Total),
            Integer(option("limit"), 20, 1, 100), Integer(option("offset"), 0, 0, 1_000_000),
            Parse(option("reference"), AnalyticsReference.Previous), reference, full ? AnalyticsComparisonMode.Full : AnalyticsComparisonMode.Elapsed,
            Parse(option("forecast-method"), AnalyticsForecastMethod.RecentMean),
            Parse(option("direction"), AnalyticsDirection.Both), forecastLimit, include);
    }

    internal static async Task<AnalyticsReport> ReadAsync(TrafficStore history, AnalyticsOptions options, DateTimeOffset at, CancellationToken token)
    {
        var apps = new ApplicationTrafficHistory();
        var engine = Engine(history, apps);
        var requested = options.Custom ?? engine.ResolvePeriod(options.Preset, at, options.Zone);
        var measured = requested.End > at ? requested with { End = at } : requested;
        if (measured.Start >= measured.End) throw new ArgumentException("The period has no elapsed time.");
        var stats = await engine.ReadAsync(new(measured, options.Granularity, options.Scope, options.Limit, options.Offset, options.Sort), token);
        AnalyticsComparison? comparison = null;
        if (options.Include.Contains("comparison"))
        {
            var reference = options.CustomReference ?? (options.Custom is not null || options.Preset == AnalyticsPreset.AllTime
                ? throw new ArgumentException("Custom and all-time comparisons require explicit reference dates.")
                : AnalyticsCalendar.Reference(requested, options.Preset, options.Reference));
            comparison = await engine.CompareAsync(requested, reference, options.Scope, at, options.Mode, token);
        }
        var forecast = options.Include.Contains("forecast")
            ? await TrafficForecast.EstimateAsync(engine, requested, options.Scope, at, options.Method,
                options.Direction, options.ForecastLimit, token) : null;
        var budgets = options.Include.Contains("budgets")
            ? await new NetworkBudgetService(engine, new NetworkBudgetStore()).EvaluateAsync(at, persistAlerts: false, token) : null;
        var alerts = options.Include.Contains("alerts") ? new NetworkBudgetStore().ListAlerts() : null;
        IReadOnlyList<AnalyticsRanking>? rankings = null;
        AppTrafficCoverageSummary? coverage = null;
        if (options.Include.Contains("applications"))
        {
            var page = await apps.RankApplicationsAsync(new(measured.Start, measured.End, options.Limit, options.Offset,
                Sort: (AppTrafficSort)options.Sort), token);
            coverage = page.Coverage;
            rankings = page.Items;
        }
        return new(stats, comparison, forecast, budgets, alerts, rankings, coverage);
    }

    private static async Task<int> BudgetsAsync(string command, string[] args, CancellationToken token)
    {
        var storage = new NetworkBudgetStore();
        if (command == "alerts")
        {
            if (!ValidateOptions(args, ["--evaluate", "--json"], [])) return 2;
            if (HasFlag(args, "--evaluate")) await EvaluateAsync(storage, token);
            var alerts = storage.ListAlerts();
            if (HasFlag(args, "--json")) Console.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, alerts }, Json));
            else if (alerts.Count == 0) Console.WriteLine("No recorded budget alerts.");
            else foreach (var alert in alerts) Console.WriteLine(FormattableString.Invariant(
                $"{alert.FirstObservedAt:O}  {alert.BudgetId}  {alert.Kind}  {alert.ThresholdPercent}%  {(alert.Active ? "active" : "cleared")}"));
            return 0;
        }

        var action = args.FirstOrDefault()?.ToLowerInvariant();
        if (action is "list" or "evaluate")
        {
            if (!ValidateOptions(args[1..], ["--json"], [])) return 2;
            var json = HasFlag(args, "--json");
            if (action == "list")
            {
                var budgets = storage.List();
                if (json) Console.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, budgets }, Json));
                else if (budgets.Count == 0) Console.WriteLine("No budgets configured.");
                else foreach (var item in budgets) Console.WriteLine(FormattableString.Invariant(
                    $"{item.Id}  {item.Name}  {item.Limit} {item.Unit}  {item.Cycle.Kind}  {(item.Enabled ? "enabled" : "disabled")}"));
            }
            else
            {
                var budgets = await EvaluateAsync(storage, token);
                if (json) Console.WriteLine(JsonSerializer.Serialize(new { schemaVersion = 1, budgets }, Json));
                else if (budgets.Count == 0) Console.WriteLine("No budgets configured.");
                else foreach (var item in budgets) Console.WriteLine(FormattableString.Invariant(
                    $"{item.Budget.Name}  {item.ObservedBytes?.ToString(CultureInfo.InvariantCulture) ?? "unavailable"} B observed  {item.Coverage?.Quality}  {item.Alerts.Count} alert(s)"));
            }
            return 0;
        }

        if (args.Length != 2) throw new ArgumentException("Run 'octetledger help budget' for local budget actions.");
        if (action is "create" or "update")
        {
            await using var file = new FileStream(args[1], FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > 16_384) throw new ArgumentException("Budget input exceeds 16 KiB.");
            var budget = await JsonSerializer.DeserializeAsync<NetworkBudget>(file, Json, token) ?? throw new JsonException("Budget object required.");
            var saved = action == "create" ? storage.Create(budget with { Id = Guid.NewGuid() }) : storage.Update(budget);
            Console.WriteLine(saved.Id);
            return 0;
        }
        if (action == "backup") { storage.Backup(args[1]); return 0; }
        if (!Guid.TryParse(args[1], out var id)) throw new ArgumentException("A budget GUID is required.");
        var found = action switch
        {
            "enable" => storage.SetEnabled(id, true),
            "disable" => storage.SetEnabled(id, false),
            "delete" => storage.Delete(id),
            _ => throw new ArgumentException("Unknown budget action.")
        };
        if (!found) { Console.Error.WriteLine("Budget not found."); return 1; }
        return 0;
    }

    internal static async Task<IReadOnlyList<NetworkBudgetStatus>> EvaluateAsync(NetworkBudgetStore storage, CancellationToken token)
    {
        using var history = TrafficStore.OpenAnalytics();
        return await new NetworkBudgetService(Engine(history), storage).EvaluateAsync(DateTimeOffset.UtcNow, cancellationToken: token);
    }

    internal static T Parse<T>(string? text, T fallback) where T : struct, Enum
    {
        if (text is null) return fallback;
        var value = text.Replace("-", "", StringComparison.Ordinal);
        if (!Enum.GetNames<T>().Any(name => string.Equals(name, value, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException($"Invalid value '{text}' for {typeof(T).Name}.");
        return Enum.Parse<T>(value, true);
    }

    private static int Integer(string? text, int fallback, int min, int max) => text is null ? fallback :
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= min && number <= max
            ? number : throw new ArgumentException(FormattableString.Invariant($"Expected an integer from {min} to {max}."));

    private static AnalyticsPeriod? ReadDates(string? from, string? to, TimeZoneInfo zone)
    {
        if (from is null && to is null) return null;
        if (!DateOnly.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
            !DateOnly.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end))
            throw new ArgumentException("Both dates are required in YYYY-MM-DD format, with an exclusive end.");
        return AnalyticsCalendar.FromDates(start, end, zone);
    }
}

internal sealed record AnalyticsOptions(AnalyticsPreset Preset, TimeZoneInfo Zone, AnalyticsPeriod? Custom,
    AnalyticsGranularity Granularity, AnalyticsScope Scope, AnalyticsSort Sort, int Limit, int Offset,
    AnalyticsReference Reference, AnalyticsPeriod? CustomReference, AnalyticsComparisonMode Mode,
    AnalyticsForecastMethod Method, AnalyticsDirection Direction, long? ForecastLimit, HashSet<string> Include);
