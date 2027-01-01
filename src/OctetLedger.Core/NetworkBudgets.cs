using System.Globalization;
using System.Text.Json.Serialization;

namespace OctetLedger.Core;

public enum BudgetCycleKind { Daily, Weekly, Monthly, Yearly, Billing, Fixed }
public enum BudgetUnit { Bytes, KB, MB, GB, TB, KiB, MiB, GiB, TiB }
public enum BudgetAlertKind { Threshold, Exceeded, ForecastRisk }

/// <summary>A billing cycle anchored on the original start day, clamped independently each month.</summary>
public sealed record BudgetCycle(BudgetCycleKind Kind, DateOnly StartDate, DateOnly? EndDateExclusive = null)
{
    public AnalyticsPeriod? At(DateTimeOffset instant, TimeZoneInfo zone)
    {
        Validate();
        var local = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);
        if (local < StartDate) return null;
        if (Kind == BudgetCycleKind.Fixed)
            return local >= EndDateExclusive!.Value ? null : AnalyticsCalendar.FromDates(StartDate, EndDateExclusive.Value, zone);
        if (Kind == BudgetCycleKind.Billing)
        {
            var month = new DateOnly(local.Year, local.Month, 1);
            DateOnly Clamped(DateOnly date) => new(date.Year, date.Month,
                Math.Min(StartDate.Day, DateTime.DaysInMonth(date.Year, date.Month)));
            if (local < Clamped(month)) month = month.AddMonths(-1);
            return AnalyticsCalendar.FromDates(Clamped(month), Clamped(month.AddMonths(1)), zone);
        }
        var preset = Kind switch
        {
            BudgetCycleKind.Daily => AnalyticsPreset.Today,
            BudgetCycleKind.Weekly => AnalyticsPreset.Week,
            BudgetCycleKind.Monthly => AnalyticsPreset.Month,
            _ => AnalyticsPreset.Year
        };
        var period = AnalyticsCalendar.Resolve(preset, instant, zone);
        var start = AnalyticsCalendar.Boundary(StartDate, zone);
        return start > period.Start ? period with { Start = start } : period;
    }

    internal void Validate()
    {
        if (!Enum.IsDefined(Kind) || StartDate.Year is < 1900 or > 9996 ||
            (Kind == BudgetCycleKind.Fixed ? EndDateExclusive is not { } end || end <= StartDate || end.Year > 9997
                : EndDateExclusive is not null))
            throw new ArgumentException("Invalid budget cycle. Fixed cycles require an exclusive end date after the start.");
    }
}

public sealed record NetworkBudget(Guid Id, string Name, AnalyticsScope Scope, AnalyticsDirection Direction,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] decimal Limit,
    BudgetUnit Unit, string TimeZoneId, BudgetCycle Cycle, IReadOnlyList<int> ThresholdPercents, bool Enabled = true)
{
    public string LimitText => Limit.ToString(CultureInfo.InvariantCulture);
    public long LimitBytes
    {
        get
        {
            var multiplier = Unit switch
            {
                BudgetUnit.Bytes => 1L,
                BudgetUnit.KB => 1_000L,
                BudgetUnit.MB => 1_000_000L,
                BudgetUnit.GB => 1_000_000_000L,
                BudgetUnit.TB => 1_000_000_000_000L,
                BudgetUnit.KiB => 1_024L,
                BudgetUnit.MiB => 1_048_576L,
                BudgetUnit.GiB => 1_073_741_824L,
                BudgetUnit.TiB => 1_099_511_627_776L,
                _ => throw new ArgumentException("Invalid budget unit.")
            };
            if (Limit <= 0 || Limit > long.MaxValue / (decimal)multiplier)
                throw new ArgumentOutOfRangeException(nameof(Limit), "The limit must fit in a positive signed 64-bit byte count.");
            var bytes = Limit * multiplier;
            if (bytes != decimal.Truncate(bytes))
                throw new ArgumentException("The budget must represent a whole number of bytes.");
            return (long)bytes;
        }
    }

    internal void Validate()
    {
        if (Id == Guid.Empty || string.IsNullOrWhiteSpace(Name) || Name.Length > 120 || Name.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(TimeZoneId) || TimeZoneId.Length > 128 || Scope is null || Cycle is null ||
            !Enum.IsDefined(Direction) || ThresholdPercents is null || ThresholdPercents.Count > 20 ||
            ThresholdPercents.Any(value => value is < 1 or > 100) || ThresholdPercents.Distinct().Count() != ThresholdPercents.Count)
            throw new ArgumentException("Invalid budget name, identity, scope, direction, time zone or thresholds.");
        Scope.Validate();
        Cycle.Validate();
        _ = LimitBytes;
        _ = ResolveZone();
    }

    internal TimeZoneInfo ResolveZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(TimeZoneId); }
        catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException)
        { throw new ArgumentException("Unknown or invalid budget time zone.", nameof(TimeZoneId), error); }
    }
}

public sealed record BudgetAlert(Guid BudgetId, DateTimeOffset CycleStart, BudgetAlertKind Kind,
    int? ThresholdPercent, DateTimeOffset FirstObservedAt, bool Active);

public sealed record NetworkBudgetStatus(
    NetworkBudget Budget, AnalyticsPeriod? Period, DateTimeOffset CheckedAt, decimal? ObservedBytes,
    decimal? RemainingBytes, bool RemainingIsUpperBound, decimal? PercentUsed, bool? Exceeded,
    TimeSpan? TimeRemaining, decimal? MeanObservedBytesPerElapsedDay, decimal? AvailableBytesPerRemainingDay,
    AnalyticsCoverage? Coverage, AnalyticsForecast? Forecast, IReadOnlyList<BudgetAlert> Alerts);

/// <summary>Evaluates a local budget on demand and records newly observed alert conditions.</summary>
public sealed class NetworkBudgetService(TrafficAnalytics analytics, NetworkBudgetStore storage)
{
    public async Task<IReadOnlyList<NetworkBudgetStatus>> EvaluateAsync(DateTimeOffset at,
        bool persistAlerts = true, CancellationToken cancellationToken = default)
    {
        var budgets = storage.ReadEntries();
        var output = new List<NetworkBudgetStatus>(budgets.Count);
        var queries = new Dictionary<(AnalyticsScope Scope, DateTimeOffset Start, DateTimeOffset End, string Zone), AnalyticsStatistics>();
        foreach (var entry in budgets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var budget = entry.Budget;
            var period = budget.Enabled ? budget.Cycle.At(at, budget.ResolveZone()) : null;
            if (period is null)
            {
                output.Add(new(budget, null, at, null, null, false, null, null, null, null, null, null, null, []));
                continue;
            }
            var floor = DateTimeOffset.FromUnixTimeSeconds(at.ToUnixTimeSeconds() / 60 * 60);
            var cutoff = floor < period.End ? floor : period.End;
            var timeLeft = period.End - at;
            if (cutoff <= period.Start)
            {
                var newCycleEvents = persistAlerts ? storage.Record(entry, period.Start, at, []) : [];
                output.Add(new(budget, period, at, null, null, false, null, null, timeLeft, null, null, null, null, newCycleEvents));
                continue;
            }
            var key = (budget.Scope, period.Start, cutoff, period.TimeZone.Id);
            if (!queries.TryGetValue(key, out var measured))
            {
                measured = await analytics.ReadAsync(new(period with { End = cutoff }, AnalyticsGranularity.Total, budget.Scope),
                    cancellationToken).ConfigureAwait(false);
                queries.Add(key, measured);
            }
            var forecast = await TrafficForecast.EstimateFromObservedAsync(analytics, period, budget.Scope,
                AnalyticsForecastMethod.RecentMean, budget.Direction, budget.LimitBytes, measured, cancellationToken).ConfigureAwait(false);
            var observed = measured.Observed?.In(budget.Direction);
            var remaining = observed is { } value ? Math.Max(0, budget.LimitBytes - value) : (decimal?)null;
            var partial = measured.Coverage.Quality != AnalyticsQuality.Complete || cutoff < at;
            var percent = observed / budget.LimitBytes * 100;
            bool? exceeded = observed > budget.LimitBytes ? true : observed.HasValue && !partial ? false : null;
            var signals = new List<(BudgetAlertKind Kind, int? Threshold)>();
            foreach (var threshold in budget.ThresholdPercents)
                if (percent >= threshold) signals.Add((BudgetAlertKind.Threshold, threshold));
            if (exceeded == true) signals.Add((BudgetAlertKind.Exceeded, null));
            if (forecast.ExceedsLimit == true && exceeded != true) signals.Add((BudgetAlertKind.ForecastRisk, null));
            cancellationToken.ThrowIfCancellationRequested();
            var alerts = persistAlerts ? storage.Record(entry, period.Start, at, signals)
                : entry.Cycle == period.Start ? entry.Alerts : [];
            output.Add(new(budget, period, at, observed, remaining, partial && remaining > 0,
                percent, exceeded, timeLeft, observed / (decimal)(cutoff - period.Start).TotalDays,
                timeLeft > TimeSpan.Zero ? remaining / (decimal)timeLeft.TotalDays : null,
                measured.Coverage, forecast, alerts));
        }
        return output;
    }
}
