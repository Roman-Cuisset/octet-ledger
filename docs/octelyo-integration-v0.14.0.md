# Octelyo Integration Guide — `OctetLedger.Core` v0.14.0

This guide is prepared for integrating **`OctetLedger.Core` v0.14.0** into **Octelyo** (GPL-3.0). No changes were made to the Octelyo repository.

## 1. Official Package & Coordinates

- **License**: MIT (compatible with GPL-3.0 when retaining `LICENSE` and copyright notices).
- **Version**: `0.14.0`
- **Commit / Tag**: qualified code commit `0c85472`, release tag [`v0.14.0`](https://github.com/Roman-Cuisset/octet-ledger/releases/tag/v0.14.0) (CI run [`52512997092`](https://github.com/Roman-Cuisset/octet-ledger/actions/runs/52512997092), 6/6 native platforms green)
- **Package**: `OctetLedger.Core.0.14.0.nupkg` (`133,547` bytes)
- **Official Download URL**: <https://github.com/Roman-Cuisset/octet-ledger/releases/download/v0.14.0/OctetLedger.Core.0.14.0.nupkg>
- **SHA-256**: `68b2203ce6615766f8b68683675ad6321f7517402d65cdbb264eeae997e3607b`
- **Sole Dependency**: `Microsoft.Data.Sqlite` `10.0.16`
- **Distribution note**: published on GitHub Releases (not published to NuGet.org).
- **Integration options**:
  1. Local NuGet package downloaded from GitHub Releases and verified against its `.sha256` file (verified in M2 with an isolated `.NET 10` consumer: `EXTERNAL_NUGET_CONSUMER=OK`).
  2. Git submodule pinned to tag `v0.14.0`.

## 2. Migrating an Existing Octelyo Database (Schema v6 → v7)

- Migration is **automatic and transactional** on the first `new TrafficStore(dbPath)`.
- Before modifying the database, the engine:
  1. Refuses any database with `user_version > 7` or `application_id != OLDG` without modifying it.
  2. Checks referential integrity (rejects orphaned references) and free disk space (`max(2 × (db + wal), 1 MiB)`).
  3. Creates a consistent, WAL-compatible backup at `<db>.pre-v6-to-v7.bak`, verified with `TrafficDatabaseSchema.Validate`.
  4. Converts the schema inside a single `IMMEDIATE` transaction and verifies RX/TX totals, interval counts, `interval_seconds` sums, `longest_interval_seconds` max, and daily archives before/after.
  5. Handles concurrent first-open calls cleanly (reusing a valid existing backup and re-checking schema version under the write lock).
- **Backup & rollback precaution**: binaries embedding `OctetLedger.Core` v0.13.0 **refuse** to open a schema v7 database (`user_version = 7 > 6`). Downgrading requires restoring `<db>.pre-v6-to-v7.bak` (data recorded after migration is not retro-converted).
- **Explicit compaction only**: no automatic `VACUUM` runs after migration or retention. SQLite reuses freed pages automatically. To reclaim disk space immediately (with collector stopped and no other database readers open):
  - API: `store.Vacuum();`
  - CLI: `octetledger collector stop`, `octetledger db vacuum`, `octetledger db check`, `octetledger collector start` (`database` is also accepted in place of `db`).
  - Measured on a synthetic 10-day / 10-interface v6 database (4 active, 6 idle): `35.64 MiB` (v6) → `38.76 MiB` after migration (`8,906` free pages / `34.79 MiB` reusable) → **`3.64 MiB`** after `VACUUM` (`0.29 s`, `-89.8%` vs. v6, exact totals and integrity).

## 3. Replacing Direct SQL Queries with Public APIs

Internal table structures have changed (`adapter_key`, `minute_epoch`, `day_epoch`, `captured_epoch_ms`, `WITHOUT ROWID`, `traffic_zero_span`). **Octelyo must no longer execute direct SQL queries against the internal schema.**

All v0.13.0 public methods remain intact (`Collect`, `CollectCurrent`, `ReadBuckets(fromUtc)`, `ReadTotalReportRows(nowUtc)`, `GetStatus`, `ReadCollectionHistory`, `ApplyRetention`, `Backup`, `Restore`, `CheckIntegrity`, `Vacuum`).

### New Additive `TrafficStore` Public APIs

```csharp
// Fast bounds and status lookups (no full history scan)
DateTimeOffset? first = store.GetFirstAvailableDateUtc(includeDailyArchives: true);
DateTimeOffset? last  = store.GetLastAvailableDateUtc(includeDailyArchives: true);
TrafficHistoryBounds bounds = store.GetHistoryBounds();
IReadOnlyList<TrafficInterfaceSummary> interfaces = store.ListInterfaces();
CollectionStatusSnapshot status = store.GetCollectionStatus();
TrafficStorageStatistics stats = store.GetStorageStatistics();

// Bounded, filtered, paginated, and streaming reads (cancellable)
var filter = new TrafficQueryFilter(
    FromUtc: startUtc,
    ToUtc: endUtc,
    InterfaceIds: [interfaceId], // ID or name
    IncludeDailyArchives: true,
    IncludeZeroTraffic: true);   // false when UI only needs > 0 intervals

IReadOnlyList<TrafficBucket> range = store.ReadBucketsRange(filter, cancellationToken);
TrafficPage<TrafficBucket> page = store.ReadBucketsPage(filter, pageSize: 200, cursor: null, cancellationToken);

await foreach (var bucket in store.StreamBucketsAsync(filter, cancellationToken))
{
    // Releases SQLite resources immediately on break or cancellation.
}

// Direct SQL aggregations and unmeasured periods
IReadOnlyList<TrafficReportRow> daily = store.QueryAggregated(
    TrafficAggregationGranularity.Day, // Hour, Day, Week, Month, Total
    filter,
    TimeZoneInfo.Local,
    cancellationToken);

IReadOnlyList<CollectionGap> gaps = store.ReadUnmeasuredPeriods(
    startUtc, endUtc, interfaceId: null, cancellationToken);

// Non-blocking maintenance (passive WAL checkpoint when in WAL mode + PRAGMA optimize)
MaintenanceResult maintenance = store.RunMaintenance(checkpointWal: true, optimize: true);
```

## 4. Network Interface Selection and Semantics

- Missing rows **never** imply zero traffic: genuinely measured zero intervals are recorded in `traffic_zero_span` (bounded to 1 UTC hour, never merged beyond `90 s`).
- Use `NetworkInterfaceSelector.SelectPrimary(samples, preferredId)` (`IEnumerable<NetworkInterfaceSample>`) to benefit from automatic Linux SR-IOV slave exclusion (`IFLA_MASTER` / `IFF_SLAVE`).
- `NetworkInterfaceSample.IsSlave` exposes `IFF_SLAVE`, and `MeasurementBoundaryRole.ExcludedSlave` marks slaves excluded from default physical totals.
- On POSIX, `TrafficStore.Restore` rejects active SQLite transactions (read/write) and active `flock` locks.

## 5. Reproducible Synthetic Benchmarks (v0.14.0 vs. v0.13.0, Windows x64)

> Synthetic, reproducible benchmark results from `tests/OctetLedger.Benchmarks` — not universal guarantees.

| Scenario | v0.13.0 Size | v0.14.0 Size | `total-report` v0.14.0 |
|---|---:|---:|---:|
| `octelyo-profile-4d-10if` (4 active, 6 idle, 4 d) | 14.27 MiB | **1.65 MiB** (-88.4%) | **49.4 ms** (vs. 458.9 ms) |
| `octelyo-90d-10if-raw` (4 active, 6 idle, 90 d) | 321.59 MiB | **35.31 MiB** (-89.0%) | **409.0 ms** (vs. 5,816.5 ms) |
| `all-active-90d-10if` (worst case, 0 idle, 90 d) | ~321.6 MiB | **80.88 MiB** (-74.9%) | **1,139.8 ms** |
| `all-idle-90d-20if` (20 idle, 90 d) | — | **7.09 MiB** | **31.1 ms** |
| `retained-1y-20if` → `retained-5y-20if` (20 interfaces) | — | **66.91 → 68.74 MiB** (+1.83 MiB / 4 yrs) | 719.9 → 1,390.3 ms |
| `GetHistoryBounds` / `GetCollectionStatus` (5 yrs, 20 if) | — | — | **10.5 ms / 0.87 ms** |

## 6. Known Limitations

- **macOS > 4 GiB live traffic**: ABI probe verified natively (`MACOS_ABI_OK=1` on Intel and Apple Silicon) and 64-bit parsing > 1 TiB verified by unit tests; CI runners only transferred ~111 MiB on `en0`.
- **POSIX SQLite restore locking**: cannot block `rename()` against an *idle* third-party SQLite connection without an active transaction; a theoretical TOCTOU window remains between the probe and atomic file replacement.
- **Multiple simultaneous VPNs**: overlapping traffic remains a documented limitation when multiple VPN/tunnel interfaces are active concurrently.
- **Unix automatic in-place updates**: Windows-only in v0.14.0 (planned for v0.15.0).
