using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using OctetLedger.Core;

namespace OctetLedger.Cli;

internal static class DashboardCommand
{
    public static async Task<int> RunAsync(string[] arguments)
    {
        if (!CommandLineArguments.ValidateOptions(arguments, ["--no-open"], ["--port"])) return 2;
        var port = CommandLineArguments.ReadPositiveInteger(arguments, "--port", 8765, 1024, 65535);
        if (port is null) return 2;
        var address = new Uri($"http://127.0.0.1:{port}/");
        var url = address.AbsoluteUri;
        using var listener = new HttpListener();
        listener.Prefixes.Add(url);
        try { listener.Start(); }
        catch (HttpListenerException exception)
        {
            Console.Error.WriteLine($"Dashboard could not listen at {url}: {exception.Message}");
            return 1;
        }
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, eventArgs) => { eventArgs.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += cancel;
        var budgetKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var analysisUrl = new Uri(address, "analysis#access=" + budgetKey).AbsoluteUri;
        Console.WriteLine($"OctetLedger dashboard: {analysisUrl}");
        Console.WriteLine("Press Ctrl+C to stop.");
        if (!CommandLineArguments.HasFlag(arguments, "--no-open"))
        {
            try
            {
                if (OperatingSystem.IsWindows())
                    Process.Start(new ProcessStartInfo(analysisUrl) { UseShellExecute = true })?.Dispose();
                else if (OperatingSystem.IsMacOS())
                    Process.Start(new ProcessStartInfo("open", analysisUrl) { UseShellExecute = false })?.Dispose();
                else if (OperatingSystem.IsLinux())
                {
                    if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")) ||
                        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
                        Process.Start(new ProcessStartInfo("xdg-open", analysisUrl) { UseShellExecute = false })?.Dispose();
                    else
                        Console.Error.WriteLine("No graphical display detected. Open the dashboard URL printed above.");
                }
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Console.Error.WriteLine($"Could not open a browser: {exception.Message}. Open the dashboard URL printed above.");
            }
        }
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                var context = await listener.GetContextAsync().WaitAsync(cancellation.Token);
                _ = Task.Run(() => Respond(context, address, ReadData, budgetKey), CancellationToken.None);
            }
        }
        catch (OperationCanceledException) { }
        finally { Console.CancelKeyPress -= cancel; }
        return 0;
    }

    internal static void Respond(HttpListenerContext context, Uri address, Func<byte[]> readData, string? budgetKey = null)
    {
        try
        {
            var response = context.Response;
            DashboardHttp.SetHeaders(response);
            var status = DashboardHttp.Validate(context.Request, address);
            if (status != HttpStatusCode.OK)
            {
                response.StatusCode = (int)status;
                if (status == HttpStatusCode.MethodNotAllowed) response.Headers["Allow"] =
                    context.Request.Url?.AbsolutePath == "/api/budget-action" ? "POST" : "GET, HEAD";
                Write(context, "Request rejected"u8.ToArray(), "text/plain; charset=utf-8");
                return;
            }

            var path = context.Request.Url!.AbsolutePath;
            if (path == "/api/budget-action" && context.Request.HttpMethod == "POST" &&
                !DashboardHttp.HasBudgetKey(context.Request, budgetKey))
            {
                response.StatusCode = (int)HttpStatusCode.Forbidden;
                Write(context, "{\"error\":\"Open the dashboard URL printed by OctetLedger to change budgets.\"}"u8.ToArray(),
                    "application/json; charset=utf-8");
                return;
            }
            if (DashboardAnalytics.Handles(path))
                DashboardAnalytics.RespondAsync(context, path).GetAwaiter().GetResult();
            else if (path == "/api/data")
                Write(context, readData(), "application/json; charset=utf-8");
            else if (path == "/api/applications")
            {
                var applications = ReadApplicationsAsync(context.Request).GetAwaiter().GetResult();
                response.StatusCode = applications is null ? (int)HttpStatusCode.BadRequest : (int)HttpStatusCode.OK;
                Write(context, applications ?? "{\"error\":\"Invalid application query\"}"u8.ToArray(), "application/json; charset=utf-8");
            }
            else if (DashboardAssets.Files.TryGetValue(path, out var asset))
                Write(context, asset.Bytes, asset.ContentType);
            else
            {
                response.StatusCode = (int)HttpStatusCode.NotFound;
                Write(context, "Not found"u8.ToArray(), "text/plain; charset=utf-8");
            }
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Dashboard request failed: {exception.Message}");
            try
            {
                context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                Write(context, "Dashboard data is unavailable. See the dashboard terminal for details."u8.ToArray(), "text/plain; charset=utf-8");
            }
            catch (Exception responseException) when (responseException is HttpListenerException or IOException or InvalidOperationException) { }
        }
        finally { context.Response.Close(); }
    }

    private static void Write(HttpListenerContext context, byte[] bytes, string contentType)
    {
        context.Response.ContentType = contentType;
        context.Response.ContentLength64 = bytes.Length;
        if (context.Request.HttpMethod != "HEAD") context.Response.OutputStream.Write(bytes);
    }

    private static async Task<byte[]?> ReadApplicationsAsync(HttpListenerRequest request)
    {
        var parameters = request.QueryString;
        var period = parameters["days"] ?? "30";
        var offset = parameters["offset"] ?? "0";
        var sortText = parameters["sort"] ?? "total";
        var search = parameters["search"];
        var identity = parameters["id"];
        if (!int.TryParse(period, NumberStyles.None, CultureInfo.InvariantCulture, out var days) || days is < 1 or > 366 ||
            !int.TryParse(offset, NumberStyles.None, CultureInfo.InvariantCulture, out var skip) ||
            sortText is not ("total" or "received" or "sent" or "name") ||
            search?.Length > 256 || identity?.Length > 512) return null;

        var to = DateTimeOffset.UtcNow;
        var from = to.AddDays(-days);
        var history = new ApplicationTrafficHistory();
        var query = new AppTrafficQuery(from, to, 26, skip, search, Sort: Enum.Parse<AppTrafficSort>(sortText, true));
        var applications = await history.ReadTopAsync(query);
        var hours = identity is null ? [] : await history.ReadPeriodsAsync(query with
        {
            Count = 100,
            Offset = 0,
            Search = null,
            ApplicationId = identity
        });
        var control = new ApplicationTrafficControl();
        var active = control.IsRunning;
        var rates = active ? await history.ReadRecentRatesAsync(100) : [];
        var coverage = await history.ReadCoverageSummaryAsync(from, to);
        var latest = await history.ReadCoverageAsync(DateTimeOffset.UnixEpoch, to.AddSeconds(1), 1);
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1,
            active,
            coverage,
            latest = latest.Count == 0 ? null : latest[0],
            hours,
            rates,
            applications = applications.Take(25),
            hasNext = applications.Count > 25,
            capability = ApplicationTrafficProviders.ForCurrentPlatform().GetAvailability()
        }, ApplicationTrafficCommand.Json);
    }

    private static byte[] ReadData()
    {
        using var store = new TrafficStore();
        var now = DateTimeOffset.UtcNow;
        var localToday = now.ToLocalTime().Date;
        var today = localToday.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var start = new DateTimeOffset(localToday.AddDays(-29)).ToUniversalTime();
        var settings = OctetLedgerSettings.Load();
        var buckets = TrafficReport.SelectInterface(store.ReadBuckets(start), null, settings.PreferredInterfaceId);
        var rows = TrafficReport.Daily(buckets).OrderBy(row => row.Period).ToArray();
        var lastCollectionUtc = store.GetStatus().LastCollectionUtc;
        var collector = AppDataPaths.IsPortable
            ? new CollectorTaskStatus(false, "Portable/manual collection")
            : CollectorTaskManager.GetStatus();
        var nextExpectedUtc = CollectionDisplay.NextExpectedUtc(collector, lastCollectionUtc);
        var history = store.ReadCollectionHistory(start, now);
        var events = CollectorTaskManager.ReadEvents(start, now);
        var selectedIds = buckets.Select(bucket => bucket.InterfaceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var calendar = Enumerable.Range(0, 30).Select(index =>
        {
            var date = localToday.AddDays(index - 29);
            var period = date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var day = history.Days.FirstOrDefault(value => value.Period == period);
            var from = new DateTimeOffset(date).ToUniversalTime();
            var to = new DateTimeOffset(date.AddDays(1)).ToUniversalTime();
            var gaps = GetGapIndicators(history.Gaps, selectedIds, from, to, now);
            return new
            {
                period,
                observations = day?.Observations ?? 0,
                measuredIntervals = day?.MeasuredIntervals ?? 0,
                zeroTrafficIntervals = day?.ZeroTrafficIntervals ?? 0,
                noActiveInterfaceObservations = day?.NoActiveInterfaceObservations ?? 0,
                hasCollectorGap = gaps.Collector,
                hasInterfaceGap = gaps.Interface,
                hasUnknownCoverage = gaps.UnknownCoverage
            };
        }).ToArray();
        var preferred = buckets.FirstOrDefault(bucket =>
            string.Equals(bucket.InterfaceId, settings.PreferredInterfaceId, StringComparison.OrdinalIgnoreCase));
        var interfaceScope = buckets.Count == 0
            ? "No stored traffic in this period"
            : preferred is not null
                ? $"Filtered: {preferred.InterfaceName}"
                : $"Automatic: {string.Join(", ", buckets.Select(bucket => bucket.InterfaceName).Distinct(StringComparer.OrdinalIgnoreCase))}";
        var timeZone = TimeZoneInfo.Local.DisplayName;
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            generatedAt = now,
            today,
            lastCollectionUtc,
            nextExpectedUtc,
            collectorState = collector.State,
            watchdogInstalled = collector.WatchdogInstalled,
            consecutiveErrors = collector.ConsecutiveErrors,
            interfaceScope,
            timeZone,
            rows,
            history,
            events,
            calendar
        });
    }

    internal static (bool Collector, bool Interface, bool UnknownCoverage) GetGapIndicators(
        IReadOnlyList<CollectionGap> gaps, IReadOnlySet<string> selectedIds,
        DateTimeOffset from, DateTimeOffset to, DateTimeOffset now)
    {
        var collector = false;
        var networkInterface = false;
        var unknownCoverage = false;
        foreach (var gap in gaps)
        {
            var end = gap.EndUtc ?? now;
            // Closed zero-duration clock events and a gap opened just now still belong to their start day.
            var instantaneous = end == gap.StartUtc;
            if (gap.StartUtc >= to || gap.StartUtc > now ||
                (instantaneous ? gap.StartUtc < from : end <= from))
                continue;

            if (gap.InterfaceId is not null)
                networkInterface |= selectedIds.Contains(gap.InterfaceId);
            else if (gap.Reason is "unknown_collection_gap" or "clock_not_advanced")
                collector = true;
            else if (gap.Reason == "no_active_interfaces")
                networkInterface = true;
            else if (gap.Reason == "unknown_coverage")
                unknownCoverage = true;
        }
        return (collector, networkInterface, unknownCoverage);
    }
}
