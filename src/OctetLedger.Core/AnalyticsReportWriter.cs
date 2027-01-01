using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OctetLedger.Core;

public enum AnalyticsReportFormat { Text, Json, Csv, Html }

/// <summary>Versioned presentation-independent result for CLI, dashboard and third-party applications.</summary>
public sealed record AnalyticsReport(
    AnalyticsStatistics Statistics, AnalyticsComparison? Comparison = null,
    AnalyticsForecast? Forecast = null, IReadOnlyList<NetworkBudgetStatus>? Budgets = null,
    IReadOnlyList<BudgetAlert>? Alerts = null, IReadOnlyList<AnalyticsRanking>? Applications = null,
    AppTrafficCoverageSummary? ApplicationCoverage = null)
{
    public int SchemaVersion { get; } = 1;
}

/// <summary>Writes a bounded analytics result progressively to a caller-owned stream.</summary>
public static class AnalyticsReportWriter
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false), new TimeZoneIdConverter() },
        MaxDepth = 32
    };

    public static JsonSerializerOptions JsonOptions => new(Json);

    public static async Task WriteAsync(Stream stream, AnalyticsReport report, AnalyticsReportFormat format,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(report);
        if (!Enum.IsDefined(format)) throw new ArgumentOutOfRangeException(nameof(format));
        if (format == AnalyticsReportFormat.Json)
        {
            await JsonSerializer.SerializeAsync(stream, report, Json, cancellationToken).ConfigureAwait(false);
            return;
        }

        using var writer = new StreamWriter(stream, leaveOpen: true) { NewLine = format == AnalyticsReportFormat.Csv ? "\r\n" : "\n" };
        if (format == AnalyticsReportFormat.Html) await writer.WriteLineAsync(HtmlHeader.AsMemory(), cancellationToken).ConfigureAwait(false);
        if (format == AnalyticsReportFormat.Text)
            await writer.WriteLineAsync("OctetLedger analytics report".AsMemory(), cancellationToken).ConfigureAwait(false);
        if (format == AnalyticsReportFormat.Csv)
            await writer.WriteLineAsync("section,label,value,unit,quality".AsMemory(), cancellationToken).ConfigureAwait(false);

        foreach (var row in Rows(report))
        {
            var line = format switch
            {
                AnalyticsReportFormat.Text => $"[{Plain(row.Section)}] {Plain(row.Label)}  {Plain(row.Value)} {row.Unit}  {Plain(row.Quality)}".TrimEnd(),
                AnalyticsReportFormat.Csv => string.Join(',', Csv(row.Section), Csv(row.Label), Csv(row.Value, row.Numeric), Csv(row.Unit), Csv(row.Quality)),
                _ => $"<tr><td>{WebUtility.HtmlEncode(row.Section)}</td><th scope=\"row\">{WebUtility.HtmlEncode(row.Label)}</th>" +
                    $"<td>{WebUtility.HtmlEncode(row.Value)}</td><td>{WebUtility.HtmlEncode(row.Unit)}</td><td>{WebUtility.HtmlEncode(row.Quality)}</td></tr>"
            };
            await writer.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
        }

        if (format == AnalyticsReportFormat.Html)
            await writer.WriteLineAsync("</tbody></table></main></body></html>".AsMemory(), cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static IEnumerable<ReportCell> Rows(AnalyticsReport report)
    {
        var stats = report.Statistics;
        yield return new("Summary", "Period", Range(stats.Period.Start, stats.Period.End), "", stats.Period.TimeZone.Id);
        yield return new("Summary", "Scope", stats.Scope.Identity ?? stats.Scope.Kind.ToString(), "", stats.Scope.Mechanism ?? "");
        yield return new("Coverage", "Precision", stats.Coverage.Precision, "", stats.Coverage.Quality.ToString());
        yield return new("Coverage", "Calendar duration", Number((decimal)stats.Coverage.CalendarSeconds), "s");
        yield return new("Coverage", "Recorded adapter duration", Number((decimal?)stats.Coverage.ObservedSeconds), "s");
        foreach (var note in stats.Coverage.Limitations) yield return new("Coverage", "Limitation", note);
        foreach (var row in VolumeRows("Summary", "Observed", stats.Observed, stats.Coverage.Quality.ToString())) yield return row;
        yield return Value("Summary", "Mean per calendar hour", stats.MeanBytesPerCalendarHour, "B/h");
        yield return Value("Summary", "Mean per 24 elapsed hours", stats.MeanBytesPerCalendarDay, "B/day");
        yield return Value("Distribution", "Valid intervals", stats.Distribution.ValidIntervals, "intervals");
        yield return Value("Distribution", "Mean per valid interval", stats.Distribution.MeanPerValidInterval, "B");
        yield return Value("Distribution", "Minimum", stats.Distribution.Minimum, "B");
        yield return Value("Distribution", "Maximum", stats.Distribution.Maximum, "B");
        yield return Value("Distribution", "Median", stats.Distribution.Median, "B");
        yield return Value("Distribution", "95th percentile", stats.Distribution.Percentile95, "B");

        if (report.Comparison is { } comparison)
        {
            yield return new("Comparison", "Mode", comparison.Mode.ToString());
            foreach (var side in new[] { ("Current", comparison.Current), ("Reference", comparison.Reference) })
            {
                yield return new("Comparison", side.Item1, Range(side.Item2.Start, side.Item2.End), "", side.Item2.Coverage.Quality.ToString());
                foreach (var row in VolumeRows("Comparison", side.Item1, side.Item2.Observed, side.Item2.Coverage.Precision)) yield return row;
            }
            foreach (var (label, change) in new[] { ("Received", comparison.Received), ("Sent", comparison.Sent), ("Total", comparison.Total) })
            {
                yield return Value("Comparison", label + " observed difference", change.ObservedBytes, "B");
                yield return Value("Comparison", label + " relative change", change.RelativePercent, "%");
                yield return Value("Comparison", label + " daily mean difference", change.CalendarDayMeanChange, "B/day");
            }
        }

        if (report.Forecast is { } forecast)
        {
            yield return new("Forecast", "Method", forecast.Method.ToString(), "", forecast.UnavailableReason ?? "");
            if (forecast.ObservationPeriod is { } history)
                yield return new("Forecast", "Observation period", Range(history.Start, history.End), "", forecast.ObservationCoverage?.Quality.ToString() ?? "");
            foreach (var row in VolumeRows("Forecast", "Estimated end", forecast.EstimatedEndVolume, "Estimate")) yield return row;
            yield return new("Forecast", "Estimated threshold at", forecast.EstimatedLimitAt?.ToString("O", CultureInfo.InvariantCulture) ?? "Unavailable");
        }

        foreach (var budget in report.Budgets ?? [])
        {
            yield return Value("Budget", budget.Budget.Name + " observed", budget.ObservedBytes, "B");
            yield return Value("Budget", budget.Budget.Name + " limit", budget.Budget.LimitBytes, "B");
            yield return Value("Budget", budget.Budget.Name + " used", budget.PercentUsed, "%");
            yield return new("Budget", budget.Budget.Name + " status",
                !budget.Budget.Enabled ? "Disabled" : budget.Exceeded is true ? "Exceeded" : budget.Exceeded is false ? "Within limit" : "Uncertain");
        }
        foreach (var alert in report.Alerts ?? [])
            yield return new("Alert", alert.BudgetId.ToString(), alert.Kind + (alert.ThresholdPercent is { } threshold ?
                " " + Number(threshold) + "%" : ""), "", alert.Active ? "Active" : "Cleared");

        if (report.ApplicationCoverage is { } apps)
        {
            yield return Value("Applications", "Measured batches", apps.MeasuredIntervals, "batches");
            yield return Value("Applications", "Interrupted batches", apps.InterruptedIntervals, "batches");
            yield return Value("Applications", "Reported lost events", apps.ReportedEventsLost, "events");
        }
        foreach (var row in stats.Ranking)
            foreach (var item in VolumeRows("Interfaces", row.Name + " (" + row.Identity + ")", row.Observed, row.Precision)) yield return item;
        foreach (var row in report.Applications ?? [])
            foreach (var item in VolumeRows("Applications", row.Name + " (" + row.Mechanism + "/" + row.ApplicationScope + ")",
                row.Observed, row.Precision)) yield return item;
        foreach (var interval in stats.Intervals)
            foreach (var row in VolumeRows("Series", Range(interval.Start, interval.End), interval.Observed,
                interval.Coverage.Quality + " / " + interval.Coverage.Precision)) yield return row;
    }

    private static IEnumerable<ReportCell> VolumeRows(string section, string label, AnalyticsVolume? volume, string quality)
    {
        yield return new(section, label + " · received", Number(volume?.Received), "B", quality);
        yield return new(section, label + " · sent", Number(volume?.Sent), "B", quality);
        yield return new(section, label + " · total", Number(volume?.Total), "B", quality);
    }

    private static ReportCell Value(string section, string label, decimal? number, string unit) =>
        new(section, label, Number(number), unit, Numeric: number.HasValue);

    private static string Range(DateTimeOffset from, DateTimeOffset to) =>
        from.ToString("O", CultureInfo.InvariantCulture) + " / " + to.ToString("O", CultureInfo.InvariantCulture);

    private static string Number(decimal? value) => value?.ToString("0.############################", CultureInfo.InvariantCulture) ?? "Unavailable";

    private static string Plain(string value) => string.Concat(value.Select(character => char.IsControl(character) ? ' ' : character));

    private static string Csv(string value, bool numeric = false)
    {
        var trimmed = value.AsSpan().TrimStart();
        if (!numeric && (trimmed.Length > 0 && trimmed[0] is '=' or '+' or '-' or '@' ||
            value.Length > 0 && value[0] is '\t' or '\r' or '\n'))
            value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private sealed record ReportCell(string Section, string Label, string Value, string Unit = "", string Quality = "", bool Numeric = false);

    private sealed class TimeZoneIdConverter : JsonConverter<TimeZoneInfo>
    {
        public override TimeZoneInfo Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            TimeZoneInfo.FindSystemTimeZoneById(reader.GetString() ?? throw new JsonException("Time zone ID required."));
        public override void Write(Utf8JsonWriter writer, TimeZoneInfo value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.Id);
    }

    private const string HtmlHeader = """
        <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width">
        <title>OctetLedger analytics report</title><style>
        body{font:15px/1.5 system-ui,sans-serif;margin:2rem;color:#16263a;background:#f5f8fb}
        main{max-width:72rem;margin:auto}h1{letter-spacing:-.025em}table{width:100%;border-collapse:collapse}
        td,th{padding:.4rem .6rem;border-bottom:1px solid #c5d1dd;text-align:left;overflow-wrap:anywhere}
        thead th{background:#e6edf5}tbody th{font-weight:500}
        @media print{body{background:white;margin:0;font-size:9pt}thead{display:table-header-group}tr{break-inside:avoid}}
        </style></head><body><main><h1>OctetLedger analytics report</h1>
        <table><thead><tr><th>Section</th><th>Metric</th><th>Value</th><th>Unit</th><th>Quality</th></tr></thead><tbody>
        """;
}
