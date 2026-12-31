namespace OctetLedger.Core;

public enum AnalyticsForecastMethod { RecentMean, RecencyWeighted, WeeklyProfile }

public sealed record AnalyticsForecast(
    AnalyticsForecastMethod Method, AnalyticsPeriod ForecastPeriod, DateTimeOffset AsOf,
    AnalyticsPeriod? ObservationPeriod, int ValidDays, int RequiredDays, AnalyticsVolume? Observed,
    AnalyticsVolume? EstimatedEndVolume, DateTimeOffset? EstimatedLimitAt, bool? ExceedsLimit,
    string? UnavailableReason, AnalyticsCoverage? ObservationCoverage);

/// <summary>Projects the remaining elapsed time from recent complete local days using stored interface observations.</summary>
public static class TrafficForecast
{
    public static async Task<AnalyticsForecast> EstimateAsync(TrafficAnalytics analytics, AnalyticsPeriod period,
        AnalyticsScope scope, DateTimeOffset asOf, AnalyticsForecastMethod method = AnalyticsForecastMethod.RecentMean,
        AnalyticsDirection direction = AnalyticsDirection.Both, long? limitBytes = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(analytics);
        period.Validate();
        scope.Validate();
        if (!Enum.IsDefined(method) || !Enum.IsDefined(direction) || limitBytes is <= 0)
            throw new ArgumentException("Invalid forecasting method, direction or limit.");
        var needed = method == AnalyticsForecastMethod.WeeklyProfile ? 14 : 7;
        var floor = DateTimeOffset.FromUnixTimeSeconds(asOf.ToUnixTimeSeconds() / 60 * 60);
        var cutoff = floor < period.End ? floor : period.End;
        AnalyticsForecast Unavailable(string reason, AnalyticsVolume? volume = null, AnalyticsStatistics? sample = null, int valid = 0) =>
            new(method, period, cutoff, sample?.Period, valid, needed, volume, null, null, null, reason, sample?.Coverage);

        if (scope.Kind == AnalyticsScopeKind.Application) return Unavailable("application_scope_is_partial");
        if (cutoff <= period.Start || cutoff >= period.End) return Unavailable("period_is_not_in_progress");

        var visible = await analytics.ReadAsync(new(period with { End = cutoff }, AnalyticsGranularity.Total, scope),
            cancellationToken).ConfigureAwait(false);
        return await EstimateFromObservedAsync(analytics, period, scope, method, direction, limitBytes, visible,
            cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<AnalyticsForecast> EstimateFromObservedAsync(TrafficAnalytics analytics, AnalyticsPeriod period,
        AnalyticsScope scope, AnalyticsForecastMethod method, AnalyticsDirection direction, long? limitBytes,
        AnalyticsStatistics visible, CancellationToken token)
    {
        var cutoff = visible.Period.End;
        var needed = method == AnalyticsForecastMethod.WeeklyProfile ? 14 : 7;
        AnalyticsForecast Unavailable(string reason, AnalyticsStatistics? sample = null, int valid = 0) =>
            new(method, period, cutoff, sample?.Period, valid, needed, visible.Observed, null, null, null, reason, sample?.Coverage);
        if (scope.Kind == AnalyticsScopeKind.Application) return Unavailable("application_scope_is_partial");
        if (cutoff >= period.End) return Unavailable("period_is_not_in_progress");
        if (visible.Coverage.Quality != AnalyticsQuality.Complete || visible.Observed is not { } observed)
            return Unavailable("period_to_date_is_incomplete");

        var localDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(cutoff, period.TimeZone).DateTime);
        var historyPeriod = AnalyticsCalendar.FromDates(localDay.AddDays(-needed), localDay, period.TimeZone);
        var history = await analytics.ReadAsync(new(historyPeriod, AnalyticsGranularity.Day, scope), token).ConfigureAwait(false);
        var intervals = history.Intervals.Where(day => day.Coverage.Quality == AnalyticsQuality.Complete && day.Observed.HasValue).ToArray();
        if (intervals.Length != needed) return Unavailable("recent_history_is_incomplete", history, intervals.Length);

        AnalyticsVolume Rate(IEnumerable<AnalyticsInterval> series)
        {
            var sum = default(AnalyticsVolume);
            var seconds = 0m;
            var index = 0;
            foreach (var item in series)
            {
                index++;
                var weight = method == AnalyticsForecastMethod.RecencyWeighted ? index : 1;
                var volume = item.Observed!.Value;
                sum += new AnalyticsVolume(volume.Received * weight, volume.Sent * weight);
                seconds += (decimal)(item.End - item.Start).TotalSeconds * weight;
            }
            return new(sum.Received / seconds, sum.Sent / seconds);
        }

        var commonRate = Rate(intervals);
        var byWeekday = method == AnalyticsForecastMethod.WeeklyProfile
            ? intervals.GroupBy(item => TimeZoneInfo.ConvertTime(item.Start, period.TimeZone).DayOfWeek)
                .ToDictionary(group => group.Key, Rate)
            : null;
        var projected = observed;
        DateTimeOffset? limitAt = null;
        if (limitBytes is { } bytes && observed.In(direction) >= bytes) limitAt = cutoff;
        var remaining = period with { Start = cutoff };
        var segments = AnalyticsCalendar.Split(remaining, byWeekday is null ? AnalyticsGranularity.Total : AnalyticsGranularity.Day);
        foreach (var segment in segments)
        {
            token.ThrowIfCancellationRequested();
            var rate = byWeekday is null ? commonRate : byWeekday[TimeZoneInfo.ConvertTime(segment.Start, period.TimeZone).DayOfWeek];
            var seconds = (decimal)segment.Duration.TotalSeconds;
            var prior = projected.In(direction);
            projected += new AnalyticsVolume(rate.Received * seconds, rate.Sent * seconds);
            if (limitAt is null && limitBytes is { } threshold && prior < threshold && projected.In(direction) >= threshold)
            {
                var offset = (double)((threshold - prior) / rate.In(direction));
                var estimate = segment.Start.AddSeconds(offset);
                limitAt = estimate < segment.End ? estimate : segment.End;
            }
        }
        bool? exceeds = limitBytes is { } limit ? projected.In(direction) > limit : null;
        return new(method, period, cutoff, historyPeriod, needed, needed, observed,
            new(decimal.Round(projected.Received), decimal.Round(projected.Sent)), limitAt, exceeds, null, history.Coverage);
    }
}
