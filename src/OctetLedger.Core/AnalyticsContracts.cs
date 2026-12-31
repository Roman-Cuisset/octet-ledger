namespace OctetLedger.Core;

public enum AnalyticsScopeKind { Network, Interface, Application }
public enum AnalyticsDirection { Both, Received, Sent }
public enum AnalyticsQuality { Missing, Partial, Complete }
public enum AnalyticsSort { Total, Received, Sent, Name }

/// <summary>Identifies a measured perimeter. Applications must identify a single mechanism and scope.</summary>
public sealed record AnalyticsScope(
    AnalyticsScopeKind Kind = AnalyticsScopeKind.Network,
    string? Identity = null,
    string? Mechanism = null,
    AppTrafficScope? ApplicationScope = null)
{
    internal void Validate()
    {
        var valid = Kind switch
        {
            AnalyticsScopeKind.Network => Identity is null && Mechanism is null && ApplicationScope is null,
            AnalyticsScopeKind.Interface => !string.IsNullOrWhiteSpace(Identity) && Mechanism is null && ApplicationScope is null,
            AnalyticsScopeKind.Application => !string.IsNullOrWhiteSpace(Identity) && !string.IsNullOrWhiteSpace(Mechanism) &&
                ApplicationScope is { } scope && Enum.IsDefined(scope),
            _ => false
        };
        if (!valid || Identity?.Length > 512 || Mechanism?.Length > 128)
            throw new ArgumentException("Invalid analytics scope. Application scopes require identity, mechanism and accounting scope.");
    }
}

/// <summary>Integer byte counts. Decimal preserves exact sums across interfaces and both directions.</summary>
public readonly record struct AnalyticsVolume(decimal Received, decimal Sent)
{
    public decimal Total => Received + Sent;

    public decimal In(AnalyticsDirection direction) => direction switch
    {
        AnalyticsDirection.Received => Received,
        AnalyticsDirection.Sent => Sent,
        AnalyticsDirection.Both => Total,
        _ => throw new ArgumentOutOfRangeException(nameof(direction))
    };

    public static AnalyticsVolume operator +(AnalyticsVolume left, AnalyticsVolume right) =>
        new(left.Received + right.Received, left.Sent + right.Sent);
}

public sealed record AnalyticsCoverage(
    AnalyticsQuality Quality, string Precision, double CalendarSeconds, double? ObservedSeconds,
    IReadOnlyList<string> Limitations, long? ReportedEventsLost = null, long? OverflowObservations = null);

public sealed record AnalyticsInterval(
    DateTimeOffset Start, DateTimeOffset End, AnalyticsVolume? Observed, AnalyticsCoverage Coverage)
{
    public decimal? MeanBytesPerCalendarSecond =>
        Observed is { } volume && Coverage.Quality == AnalyticsQuality.Complete
            ? volume.Total / (decimal)Coverage.CalendarSeconds : null;
}

public sealed record AnalyticsRanking(string Identity, string Name, AnalyticsVolume Observed, string Precision,
    string? Mechanism = null, AppTrafficScope? ApplicationScope = null, TrafficApplicationKind? ApplicationKind = null,
    decimal? ShareOfObservedTotal = null);

/// <summary>Application shares use the observed total of each separate accounting mechanism and scope.</summary>
public sealed record ApplicationAnalyticsRankingPage(
    IReadOnlyList<AnalyticsRanking> Items, bool HasMore, AppTrafficCoverageSummary Coverage);

public sealed record AnalyticsDistribution(
    int ValidIntervals, decimal? MeanPerValidInterval, decimal? Minimum, decimal? Maximum,
    decimal? Median, decimal? Percentile95);

public sealed record AnalyticsQuery(AnalyticsPeriod Period, AnalyticsGranularity Granularity,
    AnalyticsScope Scope, int RankingLimit = 20, int RankingOffset = 0, AnalyticsSort Sort = AnalyticsSort.Total);

public sealed record AnalyticsStatistics(
    AnalyticsPeriod Period, AnalyticsScope Scope, AnalyticsGranularity Granularity, AnalyticsVolume? Observed,
    AnalyticsCoverage Coverage, IReadOnlyList<AnalyticsInterval> Intervals, AnalyticsDistribution Distribution,
    IReadOnlyList<AnalyticsInterval> MostActiveIntervals, IReadOnlyList<AnalyticsRanking> Ranking, bool HasMoreRanking,
    decimal? MeanBytesPerCalendarHour, decimal? MeanBytesPerCalendarDay,
    decimal? ObservedReceivedShare, decimal? ObservedSentShare);

public sealed record AnalyticsChange(decimal? ObservedBytes, decimal? RelativePercent, decimal? CalendarDayMeanChange);
public sealed record AnalyticsComparison(AnalyticsComparisonMode Mode, AnalyticsPeriod RequestedCurrent,
    AnalyticsPeriod RequestedReference, AnalyticsInterval Current, AnalyticsInterval Reference,
    AnalyticsChange Received, AnalyticsChange Sent, AnalyticsChange Total);
