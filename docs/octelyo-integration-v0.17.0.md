# Octelyo integration with OctetLedger Core 0.17.0

The MIT-licensed `OctetLedger.Core.0.17.0.nupkg` targets .NET 10. It depends on
`Microsoft.Data.Sqlite` 10.0.16 and `Microsoft.Diagnostics.Tracing.TraceEvent` 3.2.6.
Use an isolated Octelyo profile and explicit paths for both histories and the budget file.

## Shared interfaces

- `TrafficStore.OpenAnalytics(path)` validates OLDG v7 and opens it read-only. An absent history behaves as an empty in-memory history. Older schemas can be migrated through the existing, explicit writable OctetLedger workflow before opening them for analytics.
- `ApplicationTrafficHistory(olapPath, legacyPath)` reads OLAP v1 and optional legacy records. `RankApplicationsAsync` returns a bounded page with separate source/scope totals, observed shares and batch coverage.
- `TrafficAnalytics.ReadAsync` returns byte counts, calendar and sample means, complete-interval distribution, ordered intervals and ranked interfaces. `CompareAsync` exposes requested and effective comparison windows and the measurement coverage of each. One `TrafficStore` instance serves one request at a time.
- `AnalyticsCalendar` resolves half-open zoned dates and ISO weeks. `BudgetCycle.At` also resolves billing and fixed periods.
- `TrafficForecast.EstimateAsync` is local and deterministic for a fixed history and as-of time. Use nullable estimates and expose the returned method, history and unavailable reason.
- Forecasts are available for network and interface scopes with sufficient complete history. Application scopes have no forecast in this version.
- `NetworkBudgetStore` and `NetworkBudgetService` operate on an explicit budget path, independent of SQLite. Evaluate with `persistAlerts: false` for a read-only preview. Call the default evaluation mode to record local current-cycle events. Copy budget backups with profile backups.
- `AnalyticsReport` is presentation independent. `AnalyticsReportWriter` writes UTF-8 text, JSON schema version 1, CSV or standalone printable HTML to a caller-owned stream.

Existing v0.16.0 public constructors, capture contracts, history methods and backup formats remain available. The v0.17.0 additions use the same MIT-licensed Core. Octelyo can keep its independent interface, collection lifecycle, installation, settings and histories.

## Minimal consumer

```csharp
using OctetLedger.Core;

using var interfaces = TrafficStore.OpenAnalytics(interfaceDatabasePath);
var apps = new ApplicationTrafficHistory(applicationDatabasePath, interfaceDatabasePath);
var engine = new TrafficAnalytics(interfaces, apps, archiveTimeZone: TimeZoneInfo.Utc);
var now = DateTimeOffset.UtcNow;
var cycle = engine.ResolvePeriod(AnalyticsPreset.Month, now, TimeZoneInfo.Utc);
var elapsed = cycle with { End = now };
var scope = new AnalyticsScope();
var usage = await engine.ReadAsync(new(elapsed, AnalyticsGranularity.Day, scope), cancellationToken);
var forecast = await TrafficForecast.EstimateAsync(engine, cycle, scope, now, cancellationToken: cancellationToken);

var budgets = new NetworkBudgetStore(budgetConfigurationPath);
var evaluations = await new NetworkBudgetService(engine, budgets)
    .EvaluateAsync(now, persistAlerts: false, cancellationToken: cancellationToken);
await AnalyticsReportWriter.WriteAsync(outputStream, new(usage, Forecast: forecast, Budgets: evaluations),
    AnalyticsReportFormat.Json, cancellationToken);
```

Treat `Observed = null` as missing and zero-valued observed bytes as a measurement. A partial result represents only known bytes in its defined perimeter. Never subtract OLAP amounts from OLDG totals. Keep application mechanism and scope when storing a selection. Pass the archive creation zone if it differs from the host's zone. Complete samples, archive assumptions and provider-specific limits are described in the [analytics architecture](architecture-v0.17.0.md).

The analytics scenario in [OctetLedger.Benchmarks](../tests/OctetLedger.Benchmarks/AnalyticsScenario.cs) builds and runs as a separate console consumer with a single project reference to Core. It opens fresh synthetic histories and exercises analytics and application rankings without a CLI reference.
