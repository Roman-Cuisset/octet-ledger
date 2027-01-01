using System.Globalization;

namespace OctetLedger.Core;

public enum AnalyticsGranularity { Hour, Day, Week, Month, Year, Total }
public enum AnalyticsPreset { Today, Week, Month, Year, AllTime }
public enum AnalyticsReference { Previous, PreviousYear }
public enum AnalyticsComparisonMode { Elapsed, Full }

/// <summary>A half-open instant range, with a display and calendar time zone.</summary>
public sealed record AnalyticsPeriod(DateTimeOffset Start, DateTimeOffset End, TimeZoneInfo TimeZone)
{
    public TimeSpan Duration => End - Start;
    public string DisplayTimeZoneId => TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZone.Id, out var id) ? id : TimeZone.Id;

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(TimeZone);
        if (Start >= End || Start.Year < 1900 || End.Year > 9997)
            throw new ArgumentException("The period must be increasing and within calendar years 1900–9997.");
    }
}

/// <summary>Resolves local calendar boundaries independently of the host time zone.</summary>
public static class AnalyticsCalendar
{
    public static AnalyticsPeriod FromDates(DateOnly start, DateOnly endExclusive, TimeZoneInfo zone)
    {
        var period = new AnalyticsPeriod(Boundary(start, zone), Boundary(endExclusive, zone), zone);
        period.Validate();
        return period;
    }

    public static AnalyticsPeriod Resolve(AnalyticsPreset preset, DateTimeOffset instant, TimeZoneInfo zone,
        DateTimeOffset? firstAvailable = null)
    {
        if (preset == AnalyticsPreset.AllTime)
            return new AnalyticsPeriod(firstAvailable is { } first && first < instant ? first : instant.AddDays(-1), instant, zone);
        var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);
        var start = StartOf(date, preset);
        return FromDates(start, Next(start, preset), zone);
    }

    public static AnalyticsPeriod Reference(AnalyticsPeriod period, AnalyticsPreset preset, AnalyticsReference reference)
    {
        period.Validate();
        var start = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(period.Start, period.TimeZone).DateTime);
        if (preset == AnalyticsPreset.AllTime) throw new ArgumentException("All-time references require custom dates.");
        var priorYear = preset == AnalyticsPreset.Week ? PriorIsoWeek(start) : start.AddYears(-1);
        return reference switch
        {
            AnalyticsReference.Previous => FromDates(Previous(start, preset), start, period.TimeZone),
            AnalyticsReference.PreviousYear => FromDates(priorYear, Next(priorYear, preset), period.TimeZone),
            _ => throw new ArgumentOutOfRangeException(nameof(reference))
        };
    }

    internal static DateTimeOffset Boundary(DateOnly date, TimeZoneInfo zone) =>
        CalendarPeriods.StartOfDayUtc(date.ToDateTime(TimeOnly.MinValue), zone);

    internal static DateOnly Monday(DateOnly date) => date.AddDays(-(((int)date.DayOfWeek + 6) % 7));

    private static DateOnly PriorIsoWeek(DateOnly date)
    {
        var start = date.ToDateTime(TimeOnly.MinValue);
        var year = ISOWeek.GetYear(start) - 1;
        var week = Math.Min(ISOWeek.GetWeekOfYear(start), ISOWeek.GetWeeksInYear(year));
        return DateOnly.FromDateTime(ISOWeek.ToDateTime(year, week, DayOfWeek.Monday));
    }

    internal static IReadOnlyList<AnalyticsPeriod> Split(AnalyticsPeriod period, AnalyticsGranularity granularity)
    {
        period.Validate();
        var periods = new List<AnalyticsPeriod>();
        for (var start = period.Start; start < period.End;)
        {
            if (periods.Count >= 10_000)
                throw new ArgumentException("The requested resolution exceeds 10,000 intervals. Select a coarser resolution.");
            var local = TimeZoneInfo.ConvertTime(start, period.TimeZone);
            var date = DateOnly.FromDateTime(local.DateTime);
            var end = granularity switch
            {
                AnalyticsGranularity.Hour => start.AddTicks(TimeSpan.TicksPerHour - local.TimeOfDay.Ticks % TimeSpan.TicksPerHour),
                AnalyticsGranularity.Day => Boundary(date.AddDays(1), period.TimeZone),
                AnalyticsGranularity.Week => Boundary(Monday(date).AddDays(7), period.TimeZone),
                AnalyticsGranularity.Month => Boundary(new DateOnly(date.Year, date.Month, 1).AddMonths(1), period.TimeZone),
                AnalyticsGranularity.Year => Boundary(new DateOnly(date.Year + 1, 1, 1), period.TimeZone),
                AnalyticsGranularity.Total => period.End,
                _ => throw new ArgumentOutOfRangeException(nameof(granularity))
            };
            end = end < period.End ? end : period.End;
            periods.Add(new AnalyticsPeriod(start, end, period.TimeZone));
            start = end;
        }
        return periods;
    }

    private static DateOnly StartOf(DateOnly date, AnalyticsPreset preset) => preset switch
    {
        AnalyticsPreset.Today => date,
        AnalyticsPreset.Week => Monday(date),
        AnalyticsPreset.Month => new(date.Year, date.Month, 1),
        AnalyticsPreset.Year => new(date.Year, 1, 1),
        _ => throw new ArgumentOutOfRangeException(nameof(preset))
    };

    private static DateOnly Next(DateOnly start, AnalyticsPreset preset) => preset switch
    {
        AnalyticsPreset.Today => start.AddDays(1),
        AnalyticsPreset.Week => start.AddDays(7),
        AnalyticsPreset.Month => start.AddMonths(1),
        AnalyticsPreset.Year => start.AddYears(1),
        _ => throw new ArgumentOutOfRangeException(nameof(preset))
    };

    private static DateOnly Previous(DateOnly start, AnalyticsPreset preset) => preset switch
    {
        AnalyticsPreset.Today => start.AddDays(-1),
        AnalyticsPreset.Week => start.AddDays(-7),
        AnalyticsPreset.Month => start.AddMonths(-1),
        AnalyticsPreset.Year => start.AddYears(-1),
        _ => throw new ArgumentOutOfRangeException(nameof(preset))
    };
}
