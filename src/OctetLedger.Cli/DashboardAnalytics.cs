using System.Globalization;
using System.Net;
using System.Text.Json;
using OctetLedger.Core;

namespace OctetLedger.Cli;

internal static class DashboardAnalytics
{
    private static readonly JsonSerializerOptions Json = AnalyticsReportWriter.JsonOptions;
    private static readonly SemaphoreSlim Requests = new(3);

    internal static bool Handles(string path) => path is "/api/analytics" or "/api/report" or "/api/interfaces"
        or "/api/application-rankings" or "/api/budgets" or "/api/budget-action";

    internal static async Task RespondAsync(HttpListenerContext context, string path)
    {
        if (path == "/api/budget-action" && context.Request.HttpMethod != "POST")
        {
            context.Response.Headers["Allow"] = "POST";
            await ReplyAsync(context, new { error = "POST required." }, HttpStatusCode.MethodNotAllowed, CancellationToken.None);
            return;
        }
        if (context.Request.HttpMethod == "HEAD")
        {
            context.Response.ContentType = "application/json; charset=utf-8";
            return;
        }
        if (!await Requests.WaitAsync(0))
        {
            await ReplyAsync(context, new { error = "The local dashboard is busy. Try again." }, HttpStatusCode.ServiceUnavailable, CancellationToken.None);
            return;
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        try
        {
            var request = context.Request;
            if (request.Url!.Query.Length > 4096) throw new ArgumentException("Query exceeds 4096 characters.");
            if (path == "/api/budget-action")
            {
                await ChangeBudgetAsync(context, token);
                return;
            }
            var now = DateTimeOffset.UtcNow;
            if (path == "/api/application-rankings")
            {
                var query = request.QueryString;
                if (!int.TryParse(query["days"] ?? "30", NumberStyles.None, CultureInfo.InvariantCulture, out var days) ||
                    days is < 1 or > 366 ||
                    !int.TryParse(query["offset"] ?? "0", NumberStyles.None, CultureInfo.InvariantCulture, out var offset) ||
                    offset is < 0 or > 1_000_000) throw new ArgumentException("Invalid application ranking period or page.");
                var from = now.AddDays(-days);
                var page = await new ApplicationTrafficHistory().RankApplicationsAsync(new(from, now, 25, offset,
                    query["search"], Sort: AnalyticsCommand.Parse(query["sort"], AppTrafficSort.Total)), token);
                await ReplyAsync(context, new
                {
                    page.Items,
                    page.HasMore,
                    page.Coverage,
                    active = new ApplicationTrafficControl().IsRunning,
                    capability = ApplicationTrafficProviders.ForCurrentPlatform().GetAvailability()
                }, HttpStatusCode.OK, token);
                return;
            }
            using var history = TrafficStore.OpenAnalytics();
            if (path == "/api/interfaces")
            {
                var collection = history.GetCollectionStatus();
                await ReplyAsync(context, new
                {
                    interfaces = history.ListInterfaces(),
                    selected = AnalyticsCommand.Engine(history).GetIncludedInterfaceIds(),
                    collection.LastSuccessUtc,
                    gaps = collection.OngoingGaps
                }, HttpStatusCode.OK, token);
                return;
            }
            if (path == "/api/budgets")
            {
                var storage = new NetworkBudgetStore();
                var budgets = await new NetworkBudgetService(AnalyticsCommand.Engine(history), storage)
                    .EvaluateAsync(now, persistAlerts: false, token);
                await ReplyAsync(context, new { schemaVersion = 1, budgets }, HttpStatusCode.OK, token);
                return;
            }

            var options = AnalyticsCommand.ParseOptions(key => request.QueryString[key],
                request.QueryString["full"] == "true", "report");
            var report = await AnalyticsCommand.ReadAsync(history, options, AnalyticsCommand.MinuteNow(), token);
            if (path == "/api/analytics")
            {
                await ReplyAsync(context, report, HttpStatusCode.OK, token);
                return;
            }
            var format = AnalyticsCommand.Parse(request.QueryString["format"], AnalyticsReportFormat.Html);
            var (contentType, extension) = format switch
            {
                AnalyticsReportFormat.Json => ("application/json", "json"),
                AnalyticsReportFormat.Csv => ("text/csv", "csv"),
                AnalyticsReportFormat.Text => ("text/plain", "txt"),
                _ => ("text/html", "html")
            };
            context.Response.ContentType = contentType + "; charset=utf-8";
            context.Response.Headers["Content-Disposition"] = $"attachment; filename=octetledger-report.{extension}";
            context.Response.SendChunked = true;
            await AnalyticsReportWriter.WriteAsync(context.Response.OutputStream, report, format, token);
        }
        catch (Exception error) when (error is ArgumentException or JsonException or FormatException or KeyNotFoundException)
        {
            var code = error is KeyNotFoundException ? HttpStatusCode.NotFound : HttpStatusCode.BadRequest;
            await ReplyAsync(context, new { error = error.Message }, code, CancellationToken.None);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            await ReplyAsync(context, new { error = "The local query timed out. Try a shorter period." },
                HttpStatusCode.ServiceUnavailable, CancellationToken.None);
        }
        finally { Requests.Release(); }
    }

    private static async Task ChangeBudgetAsync(HttpListenerContext context, CancellationToken token)
    {
        var command = await JsonSerializer.DeserializeAsync<BudgetAction>(context.Request.InputStream, Json, token)
            ?? throw new ArgumentException("Budget action required.");
        var storage = new NetworkBudgetStore();
        switch (command.Action)
        {
            case "create" when command.Budget is not null:
                var created = storage.Create(command.Budget with { Id = Guid.NewGuid() });
                await ReplyAsync(context, created, HttpStatusCode.Created, token);
                return;
            case "update" when command.Budget is not null:
                await ReplyAsync(context, storage.Update(command.Budget), HttpStatusCode.OK, token);
                return;
            case "evaluate":
                await ReplyAsync(context, new { budgets = await AnalyticsCommand.EvaluateAsync(storage, token) }, HttpStatusCode.OK, token);
                return;
            case "delete":
                if (!storage.Delete(command.Id)) throw new KeyNotFoundException("Budget not found.");
                break;
            case "enable":
            case "disable":
                if (!storage.SetEnabled(command.Id, command.Action == "enable")) throw new KeyNotFoundException("Budget not found.");
                break;
            default: throw new ArgumentException("Invalid or incomplete budget action.");
        }
        await ReplyAsync(context, new { id = command.Id }, HttpStatusCode.OK, token);
    }

    private static async Task ReplyAsync<T>(HttpListenerContext context, T content, HttpStatusCode status, CancellationToken token)
    {
        context.Response.StatusCode = (int)status;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.SendChunked = true;
        await JsonSerializer.SerializeAsync(context.Response.OutputStream, content, Json, token);
    }

    private sealed record BudgetAction(string Action, Guid Id, NetworkBudget? Budget);
}
