namespace OctetLedger.Core;

/// <summary>Shared analysis of stored interface and application traffic. Use one request at a time per TrafficStore.</summary>
public sealed class TrafficAnalytics
{
    private readonly TrafficStore interfaces;
    private readonly ApplicationTrafficHistory? applications;
    private readonly string? preferredInterfaceId;
    private readonly TimeZoneInfo archiveTimeZone;

    public TrafficAnalytics(TrafficStore interfaces, ApplicationTrafficHistory? applications = null,
        string? preferredInterfaceId = null, TimeZoneInfo? archiveTimeZone = null)
    {
        ArgumentNullException.ThrowIfNull(interfaces);
        this.interfaces = interfaces;
        this.applications = applications;
        this.preferredInterfaceId = preferredInterfaceId;
        this.archiveTimeZone = archiveTimeZone ?? TimeZoneInfo.Local;
    }

    public AnalyticsPeriod ResolvePeriod(AnalyticsPreset preset, DateTimeOffset at, TimeZoneInfo zone) =>
        AnalyticsCalendar.Resolve(preset, at, zone, preset == AnalyticsPreset.AllTime ? interfaces.GetFirstAvailableDateUtc() : null);

    public IReadOnlyList<string> GetIncludedInterfaceIds() =>
        interfaces.ResolveAnalyticsInterfaces(new AnalyticsScope(), preferredInterfaceId);

    /// <summary>Builds an ordered series. A null observed value represents missing data.</summary>
    public Task<AnalyticsStatistics> ReadAsync(AnalyticsQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        query.Scope.Validate();
        if (query.RankingLimit is < 1 or > 500 || query.RankingOffset < 0 || !Enum.IsDefined(query.Sort))
            throw new ArgumentOutOfRangeException(nameof(query), "Invalid ranking sort or page.");
        var bins = AnalyticsCalendar.Split(query.Period, query.Granularity);
        return query.Scope.Kind == AnalyticsScopeKind.Application
            ? ReadApplicationAsync(query, bins, cancellationToken)
            : Task.FromResult(ReadInterfaces(query, bins, interfaces.ResolveAnalyticsInterfaces(query.Scope, preferredInterfaceId), cancellationToken));
    }

    /// <summary>Compares observed volumes and computes percentage changes only with comparable coverage and duration.</summary>
    public async Task<AnalyticsComparison> CompareAsync(AnalyticsPeriod current, AnalyticsPeriod reference, AnalyticsScope scope,
        DateTimeOffset asOf, AnalyticsComparisonMode mode = AnalyticsComparisonMode.Elapsed, CancellationToken cancellationToken = default)
    {
        current.Validate();
        reference.Validate();
        scope.Validate();
        if (asOf <= current.Start || reference.End > asOf || !Enum.IsDefined(mode))
            throw new ArgumentException("The current period must have started and the reference must have ended.");
        var first = current with { End = current.End < asOf ? current.End : asOf };
        var second = reference;
        if (mode == AnalyticsComparisonMode.Elapsed && current.End > asOf)
        {
            var duration = first.Duration < second.Duration ? first.Duration : second.Duration;
            first = first with { End = first.Start + duration };
            second = second with { End = second.Start + duration };
        }

        var firstQuery = new AnalyticsQuery(first, AnalyticsGranularity.Total, scope);
        var secondQuery = firstQuery with { Period = second };
        AnalyticsStatistics one;
        AnalyticsStatistics two;
        if (scope.Kind == AnalyticsScopeKind.Application)
        {
            one = await ReadAsync(firstQuery, cancellationToken).ConfigureAwait(false);
            two = await ReadAsync(secondQuery, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var ids = interfaces.ResolveAnalyticsInterfaces(scope, preferredInterfaceId);
            one = ReadInterfaces(firstQuery, [first], ids, cancellationToken);
            two = ReadInterfaces(secondQuery, [second], ids, cancellationToken);
        }

        var comparable = one.Coverage.Quality == AnalyticsQuality.Complete && two.Coverage.Quality == AnalyticsQuality.Complete;
        AnalyticsChange Change(decimal? a, decimal? b) => new(
            a - b,
            comparable && first.Duration == second.Duration && b is > 0 ? (a - b) / b * 100 : null,
            comparable ? a / (decimal)first.Duration.TotalDays - b / (decimal)second.Duration.TotalDays : null);
        return new(mode, current, reference,
            new(first.Start, first.End, one.Observed, one.Coverage),
            new(second.Start, second.End, two.Observed, two.Coverage),
            Change(one.Observed?.Received, two.Observed?.Received), Change(one.Observed?.Sent, two.Observed?.Sent),
            Change(one.Observed?.Total, two.Observed?.Total));
    }

    private AnalyticsStatistics ReadInterfaces(AnalyticsQuery query, IReadOnlyList<AnalyticsPeriod> bins, string[] ids, CancellationToken token)
    {
        var period = query.Period;
        var data = interfaces.ReadAnalytics(period, bins, ids, archiveTimeZone, token);
        var idSet = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
        var gaps = data.Gaps
            .Where(gap => gap.InterfaceId is null || idSet.Contains(gap.InterfaceId)).ToArray();
        var gapLookup = new HashSet<string>?[bins.Count];
        var gapKinds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var gap in gaps)
        {
            var end = gap.EndUtc ?? period.End;
            if (end < period.Start || gap.StartUtc >= period.End) continue;
            gapKinds.Add(gap.Reason);
            var i = Locate(bins, gap.StartUtc);
            for (; i < bins.Count && (bins[i].Start < end || bins[i].Start <= gap.StartUtc); i++)
                (gapLookup[i] ??= new(StringComparer.Ordinal)).Add(gap.Reason);
        }
        var intervals = bins.Select((bin, index) => new AnalyticsInterval(bin.Start, bin.End,
            data.Bins[index].HasData ? data.Bins[index].Volume : null,
            Quality(bin, data.Bins[index], gapLookup[index], false,
                data.ImpreciseSeries && !data.Bins[index].HasArchive && (!data.Bins[index].HasRaw ||
                    gapLookup[index]?.Contains("unknown_coverage") == true), ids.Length))).ToArray();
        var coverage = Quality(period, data.Total, gapKinds, data.ImpreciseArchives, data.ImpreciseSeries, ids.Length);
        return Build(query, data.Total.HasData ? data.Total.Volume : null, coverage, intervals, data.Ranking);
    }

    private static AnalyticsCoverage Quality(AnalyticsPeriod period, InterfaceAnalyticsCell sample,
        HashSet<string>? gapKinds, bool archiveBoundary, bool seriesPrecision, int interfaceCount)
    {
        var notes = gapKinds is null ? new HashSet<string>(StringComparer.Ordinal) : new(gapKinds, StringComparer.Ordinal);
        if (sample.HasArchive) notes.Add("archived_interval_coverage_unknown");
        if (archiveBoundary) notes.Add("archive_boundary_unresolved");
        if (seriesPrecision) notes.Add("archive_series_resolution_unavailable");
        if (interfaceCount == 0) notes.Add("no_selected_interface");
        var seconds = period.Duration.TotalSeconds;
        double? observedSeconds = interfaceCount == 1 && sample.HasRaw && !sample.HasArchive
            ? Math.Min(seconds, sample.AdapterSeconds) : null;
        // Adapter seconds can overlap; they are evidence of timing, not a union across interfaces.
        var rawSecondsSufficient = interfaceCount > 0 && sample.MinimumAdapterSeconds(interfaceCount) >= seconds * 0.999;
        if (sample.HasRaw && !rawSecondsSufficient) notes.Add("unmeasured_interval_duration");
        var complete = sample.HasRaw && !sample.HasArchive && rawSecondsSufficient && notes.Count == 0;
        return new(sample.HasData ? complete ? AnalyticsQuality.Complete : AnalyticsQuality.Partial : AnalyticsQuality.Missing,
            sample.Precision, seconds, observedSeconds, notes.Order(StringComparer.Ordinal).ToArray());
    }

    private async Task<AnalyticsStatistics> ReadApplicationAsync(AnalyticsQuery query,
        IReadOnlyList<AnalyticsPeriod> bins, CancellationToken token)
    {
        if (applications is null) throw new InvalidOperationException("Provide an application history to query applications.");
        var data = await applications.ReadAnalyticsAsync(query.Period, bins, query.Scope, token).ConfigureAwait(false);
        var notes = new List<string> { "application_partial_scope" };
        switch (query.Scope.ApplicationScope)
        {
            case AppTrafficScope.TcpSocketPayloadCounters: notes.Add("only_observed_tcp_payload_udp_unmeasured"); break;
            case AppTrafficScope.ProcessSocketCounters: notes.Add("nettop_process_socket_counters"); break;
            case AppTrafficScope.ProcessTcpUdpPayload: notes.Add("etw_tcp_udp_payload"); break;
        }
        if (data.Coverage is { InterruptedIntervals: > 0 }) notes.Add("application_collection_interrupted");
        if (data.Coverage is { ReportedEventsLost: > 0 }) notes.Add("application_events_lost");
        if (data.Coverage is { ReportedEventsLost: null }) notes.Add("application_event_loss_unknown");
        if (data.Coverage is { OverflowObservations: > 0 }) notes.Add("application_aggregation_overflow");
        if (data.Coverage is { UnavailableIntervals: > 0 }) notes.Add("application_capture_unavailable");
        if (data.Precision == "legacy_hourly") notes.Add("legacy_application_coverage_unknown");
        if (data.ImpreciseSeries) notes.Add("application_hour_crosses_series_boundary");
        if (query.Period.Start != ApplicationTrafficAggregation.Hour(query.Period.Start) ||
            query.Period.End != ApplicationTrafficAggregation.Hour(query.Period.End)) notes.Add("partial_application_hour_unavailable");
        var limitations = notes.ToArray();
        AnalyticsCoverage Coverage(AnalyticsPeriod period, AnalyticsVolume? volume) =>
            new(volume is null ? AnalyticsQuality.Missing : AnalyticsQuality.Partial, data.Precision,
                period.Duration.TotalSeconds, null, limitations);

        var intervals = bins.Select((bin, index) => new AnalyticsInterval(bin.Start, bin.End,
            data.Intervals[index], Coverage(bin, data.Intervals[index]))).ToArray();
        var summary = Coverage(query.Period, data.Total) with
        {
            ReportedEventsLost = data.Coverage?.ReportedEventsLost,
            OverflowObservations = data.Coverage?.OverflowObservations
        };
        return Build(query, data.Total, summary, intervals, []);
    }

    internal static int Locate(IReadOnlyList<AnalyticsPeriod> bins, DateTimeOffset time)
    {
        var low = 0;
        var high = bins.Count - 1;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (time < bins[middle].End) high = middle;
            else low = middle + 1;
        }
        return low;
    }

    private static AnalyticsStatistics Build(AnalyticsQuery query, AnalyticsVolume? total, AnalyticsCoverage coverage,
        AnalyticsInterval[] intervals, AnalyticsRanking[] ranks)
    {
        var complete = intervals.Where(item => item.Coverage.Quality == AnalyticsQuality.Complete && item.Observed.HasValue).ToArray();
        var active = complete.OrderByDescending(item => item.Observed!.Value.Total).ThenBy(item => item.Start).Take(10).ToArray();
        var samples = complete.Select(item => item.Observed!.Value.Total).Order().ToArray();
        var distribution = samples.Length == 0 ? new AnalyticsDistribution(0, null, null, null, null, null)
            : new AnalyticsDistribution(samples.Length, samples.Average(), samples[0], samples[^1],
                Quantile(samples, .5m), Quantile(samples, .95m));
        var ordered = query.Sort switch
        {
            AnalyticsSort.Received => ranks.OrderByDescending(item => item.Observed.Received),
            AnalyticsSort.Sent => ranks.OrderByDescending(item => item.Observed.Sent),
            AnalyticsSort.Name => ranks.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase),
            _ => ranks.OrderByDescending(item => item.Observed.Total)
        };
        var page = ordered.ThenBy(item => item.Identity, StringComparer.Ordinal)
            .Skip(query.RankingOffset).Take(query.RankingLimit + 1)
            .Select(item => item with { ShareOfObservedTotal = total is { Total: > 0 } value ? item.Observed.Total / value.Total : null }).ToArray();
        var validMean = coverage.Quality == AnalyticsQuality.Complete && total is not null;
        return new(query.Period, query.Scope, query.Granularity, total, coverage, intervals, distribution, active,
            page.Take(query.RankingLimit).ToArray(), page.Length > query.RankingLimit,
            validMean ? total!.Value.Total / (decimal)query.Period.Duration.TotalHours : null,
            validMean ? total!.Value.Total / (decimal)query.Period.Duration.TotalDays : null,
            total is { Total: > 0 } volume ? volume.Received / volume.Total : null,
            total is { Total: > 0 } bytes ? bytes.Sent / bytes.Total : null);
    }

    private static decimal Quantile(decimal[] values, decimal p)
    {
        var position = p * (values.Length - 1);
        var left = (int)decimal.Floor(position);
        var right = (int)decimal.Ceiling(position);
        return values[left] + (position - left) * (values[right] - values[left]);
    }
}
