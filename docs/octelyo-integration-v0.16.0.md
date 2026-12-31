# Integrating OctetLedger.Core v0.16.0 with Octelyo

Pin `OctetLedger.Core` to version 0.16.0. Download the `.nupkg` and its `.sha256` from the corresponding GitHub Release, verify the checksum, then place the package in a configured local NuGet source. The package targets .NET 10 and depends on `Microsoft.Data.Sqlite` 10.0.16 and `Microsoft.Diagnostics.Tracing.TraceEvent` 3.2.6. Source-based integration can pin the qualified commit `1fda60fda7a07863fea7602f1d41346dfc5787aa`. Retain the MIT license and 2026–2027 copyright notice. Octelyo keeps its own collector, GUI, data directory, settings and GPL-3.0 licensing.

## Discover and run the capture

```csharp
using OctetLedger.Core;

var provider = ApplicationTrafficProviders.ForCurrentPlatform();
var availability = provider.GetAvailability();
ShowCapability(availability);

if (provider is IApplicationTrafficCaptureProvider capture && availability.IsAvailable)
{
    var directory = GetOctelyoDataDirectory();
    var history = new ApplicationTrafficHistory(
        Path.Combine(directory, "octelyo-apps.db"),
        Path.Combine(directory, "octelyo-legacy-traffic.db"));
    var control = new ApplicationTrafficControl(directory);

    // Run on a worker after explicit opt-in and give the consumer an owned cancellation token.
    await control.CaptureAsync(capture, batch =>
    {
        history.Append(batch);
        return ValueTask.CompletedTask;
    }, stoppingToken);
}
```

The legacy database argument is optional when the caller intentionally uses Core's default interface history. With a custom Octelyo data root, pass the full path to Octelyo's compatible v7 legacy database, or a non-existing path in that root if there is no compatible legacy table. The sidecar opens lazily. If Octelyo intentionally keeps its own ETW collector, do not run both collectors into the same history.

Report actual start failures in the UI. Stop capture with cancellation or `RequestStop()` and await completion before closing the host. Keep regular interface polling on its existing schedule. Assign Core's callback to a worker context and dispatch UI updates through Octelyo's normal UI thread mechanism. On Windows, use the same `ApplicationTrafficControl` data directory across restarts so Core can validate and recover its recorded ETW session.

## Read or export recorded data

```csharp
var to = DateTimeOffset.UtcNow;
var query = new AppTrafficQuery(to.AddDays(-7), to, Count: 50, Offset: 0);
var ranking = await history.ReadTopAsync(query, cancellationToken);
var coverage = await history.ReadCoverageSummaryAsync(query.FromUtc, query.ToUtc, cancellationToken);
var rates = await history.ReadRecentRatesAsync(cancellationToken: cancellationToken);

if (ranking.Count > 0)
{
    var details = await history.ReadPeriodsAsync(
        query with { ApplicationId = ranking[0].Application.Id }, cancellationToken);
}
```

Use the returned properties for structured export or GUI view models. Application IDs are opaque. Keep mechanism and scope visible when presenting byte counts or exporting mixed history. A row missing from the rates API has no current rate. An empty history with measured coverage differs from a period without measurements. The documented boundaries are in [the architecture reference](architecture-v0.16.0.md).

## Existing history and rollback

The public v0.15.0 contracts and name-based `ApplicationTrafficStore` remain available. That store reads and writes legacy name-only data. The new history API reads legacy and current records as distinct scopes and handles storage internally. Keep both independent SQLite snapshots when archiving a profile. `ApplicationTrafficHistory.Backup`, `CheckIntegrity`, and `Restore` manage OLAP. Stop capture before restore and retain the previous file. Use Core's existing storage API for v7. After rollback, Core v0.15.0 continues to read v7 and preserves the OLAP file for a later upgrade.
