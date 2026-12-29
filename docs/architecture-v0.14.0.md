# OctetLedger v0.14.0 — Storage v7 Architecture, Query APIs, and Network Reliability

> Status: **Released** on December 29, 2026 (qualified code commit `0c85472`, GitHub Actions run [`52512997092`](https://github.com/Roman-Cuisset/octet-ledger/actions/runs/52512997092), release [`v0.14.0`](https://github.com/Roman-Cuisset/octet-ledger/releases/tag/v0.14.0)).

## 1. Architecture Summary

### SQLite Storage — Schema v7 (`application_id = OLDG`, `user_version = 7`)

Analysis of schema v6 showed that every measured interval wrote a full row (~240–260 bytes including table B-tree, primary-key autoindex, and time index), repeating a ~38-byte GUID string and a 33-byte ISO-8601 timestamp string for every interface and every minute — including genuinely measured zero-traffic intervals (~60% of rows in the endurance profile reported by Octelyo).

Adopted design:

1. **`adapter_state`** retains `interface_id TEXT PRIMARY KEY` and adds `adapter_key INTEGER NOT NULL UNIQUE` (compact integer key assigned deterministically).
2. **`traffic_minute`** (`WITHOUT ROWID`) stores only positive intervals (`bytes_received > 0 OR bytes_sent > 0`), keyed by `(adapter_key, minute_epoch)` (integer Unix epoch seconds) with index `ix_traffic_minute_time(minute_epoch)`.
3. **`traffic_zero_span`** (`WITHOUT ROWID`) run-length encodes contiguous intervals **genuinely measured at zero** per interface, bounded to **1 UTC hour** (`55 s <= duration <= 90 s`, `longest_interval_seconds <= 90 s`). Isolated intervals or intervals after interruptions (`> 90 s`) remain unmerged to preserve exact duration and distinguish them from unmeasured time.
4. **`traffic_archive_day`** (`WITHOUT ROWID`) uses `(adapter_key, day_epoch)` with index `ix_traffic_archive_day_time(day_epoch)`.
5. **`collection_sample`** replaces text `captured_utc` with `captured_epoch_ms INTEGER NOT NULL` and index `ix_collection_sample_time(captured_epoch_ms)`.
6. **`collection_state`**, **`collection_gap`**, **`collection_archive_day`**, and **`application_traffic_hour`** remain unchanged.

### Considered and Rejected Alternatives

- **Pure sparse storage (dropping zero rows without coverage)**: rejected because it cannot distinguish measured zero traffic from unmeasured, disconnected, or interrupted periods.
- **Multi-day RLE without hourly boundaries**: rejected because it complicates local hourly/daily aggregations and DST/retention cutoffs without meaningful savings over 1-hour UTC spans (~0.4 MiB for 6 idle interfaces over 90 days).
- **Forcing `journal_mode = WAL` by default**: rejected to avoid regressions on single-file backup/restore workflows and external readers; `DELETE` remains the default, and `RunMaintenance` runs `wal_checkpoint(PASSIVE)` only when a database is already in `WAL` mode.
- **Automatic `VACUUM` after retention or migration**: rejected because it is blocking and write-intensive; SQLite automatically reuses freed pages. Explicit compaction remains available via `octetledger db vacuum`.
- **MAC-address-based deduplication**: rejected because it can wrongly merge legitimate or distinct interfaces.

## 2. Mandatory Measurement Semantics

| State | v7 Representation |
|---|---|
| Positive measured traffic | Row in `traffic_minute` (`bytes_received > 0 OR bytes_sent > 0`) |
| Zero measured traffic | Explicit span in `traffic_zero_span` (`interval_count`, `total_interval_seconds`, `longest_interval_seconds`) + count in `collection_sample` |
| Disconnected interface | `collection_gap` (`reason = 'interface_not_up'`) + `last_observed_active = 0` |
| Missing/excluded interface | `collection_gap` (`interface_not_observed` / `interface_excluded`) |
| Interruption / sleep | `collection_gap` (`unknown_collection_gap`); intervals `> 90 s` are never merged |
| Identity/type change | `collection_gap` (`interface_identity_changed`) + rebaseline |
| Negative/invalid counter | `collection_gap` (`counter_unavailable`) + rebaseline |
| Prior / untracked period | Synthesized `collection_gap` (`unknown_coverage`) |

Missing rows are never interpreted as zero traffic.

## 3. Migration and Backward Compatibility

Opening any supported schema (`v1`–`v6`) triggers automatic migration to `v7` in `TrafficStore`:

1. Validates `user_version` and `application_id` (`OLDG`). Databases with `user_version > 7` are refused immediately without modification (including without changing journal mode).
2. Validates referential integrity (rejects orphaned references before creating any backup).
3. Verifies free disk space (`max(2 × (db_size + wal_size), 1 MiB)`).
4. Creates a consistent, WAL-compatible pre-migration backup via `SqliteConnection.BackupDatabase` at `<db>.pre-v<X>-to-v7.bak`, validated with `TrafficDatabaseSchema.Validate` before atomic placement.
5. Migrates inside a single `IMMEDIATE` transaction (`foreign_keys = OFF` while rebuilding `adapter_state`, re-enabled and verified with `PRAGMA foreign_key_check` after commit).
6. Verifies **before/after** totals in the same transaction: `SUM(bytes_received)`, `SUM(bytes_sent)`, total interval count (`COUNT(*) + SUM(interval_count)`), total `interval_seconds`, maximum `longest_interval_seconds`, and daily archives. Any discrepancy triggers a full rollback.
7. Never fabricates missing historical information retroactively.

**Rollback**: `OctetLedger` v0.13.0 and earlier **refuse** to open a v7 database (`user_version = 7 > 6`). Downgrading requires restoring the compatible `.pre-v<X>-to-v7.bak` backup (traffic recorded after migration is not retro-converted).

**Explicit disk space reclamation**: migration does not run `VACUUM` automatically. Freed pages are reused by SQLite automatically; to reclaim disk space immediately:

```text
octetledger collector stop
octetledger db vacuum
octetledger db check
octetledger collector start
```

(`database` is also accepted in place of `db`.) Close any other processes using the database, verify free disk space, and retain the pre-migration backup until validation succeeds.

## 4. Network Engine Reliability

- **Linux / SR-IOV (`IFLA_MASTER` + `IFF_SLAVE`)**:
  - `LinuxNetlinkParser` exposes `IsSlave` (`IFF_SLAVE = 0x0800`).
  - `ReadViaProcNetDev` resolves `/sys/class/net/<if>/master`.
  - `NetworkInterfaceClassifier.ApplyBoundaryPolicy` excludes slave interfaces whose `MasterInterfaceName` is a counted physical interface from default physical totals (such as Azure/Hyper-V `enP* -> eth0`), while preserving physical interfaces attached to bridges (`br0`, `docker0`) or bonds (`bond0`). Individual counters remain accessible via explicit selection.
  - `NetworkInterfaceSelector.SelectPrimary(IEnumerable<NetworkInterfaceSample>, preferredInterfaceId)` applies the same boundary policy.
- **macOS (`getifaddrs` + `sysctl IFMIB_IFDATA`)**:
  - Validates `sdl_len >= 6` before reading `sdl_index` / `sdl_type`.
  - `scripts/probes/macos_ifmib_check.c` enforces explicit ABI size/offset assertions and exits non-zero on mismatch.
  - 64-bit parsing beyond 4 GiB (simulated > 1 TiB) is covered by unit tests without truncation.
- **Multi-VPN**: documents the overlapping-traffic limitation when multiple VPN/tunnel interfaces are active concurrently.
- **Collection continuity**: detects interface type changes under the same ID (`Ethernet <-> Tunnel/Loopback`) and negative counter readings in `TrafficStore.CollectFrame`.
- **POSIX SQLite restore locking**: combines exclusive `flock` (`FileShare.None`) and controlled WAL recovery with a non-mutating SQLite lock probe (`PRAGMA busy_timeout = 0;`, `BEGIN EXCLUSIVE;`, `ROLLBACK;` executed as separate commands) on files with a valid SQLite header.

## 5. Reproducible Synthetic Benchmark Results (Windows x64, .NET 10.0.16)

> These numbers are **reproducible synthetic benchmark results** generated by `tests/OctetLedger.Benchmarks`, not universal guarantees. Actual storage and latency depend on interface activity, retention settings, and hardware.

| Scenario | v0.13.0 Size | v0.14.0 Size | Size Change | `total-report` v0.13.0 | `total-report` v0.14.0 |
|---|---:|---:|---:|---:|---:|
| `octelyo-profile-4d-10if` (4 active, 6 idle, 4 d) | 14.27 MiB | **1.65 MiB** | -88.4% | 458.9 ms | **49.4 ms** |
| `all-idle-7d-10if` (0 active, 10 idle, 7 d) | 24.75 MiB | **0.52 MiB** | -97.9% | 730.0 ms | **4.3 ms** |
| `active-30d-1if` (100% active, 1 if, 30 d) | 14.32 MiB | **4.00 MiB** | -72.1% | 117.4 ms | **38.8 ms** |
| `mixed-vpn-30d-5if` (intermittent + VPN, 30 d) | 50.10 MiB | **3.62 MiB** | -92.8% | 734.2 ms | **43.0 ms** |
| `octelyo-90d-10if-raw` (4 active, 6 idle, 90 d) | 321.59 MiB | **35.31 MiB** | -89.0% | 5,816.5 ms | **409.0 ms** |
| `mixed-30d-20if` (5 active, 15 idle, 30 d) | 209.07 MiB | **15.16 MiB** | -92.7% | 14,415.0 ms | **246.7 ms** |
| `retained-1y-10if` (90 d raw + 275 d archived) | 322.16 MiB | **35.50 MiB** | -89.0% | 7,565.0 ms | **390.8 ms** |
| `retained-5y-10if` (90 d raw + 1,735 d archived) | 325.11 MiB | **36.48 MiB** | -88.8% | 15,082.5 ms | **476.0 ms** |

All 13 benchmark scenarios verified exact (`exact = True`). On a synthetic v6 → v7 migration (57,600 rows, 4 d, 10 interfaces): `2.26 s`, temporary backup `14.27 MiB`, post-migration size without `VACUUM` `15.55 MiB` (~13.9 MiB free pages reusable immediately by SQLite), exact totals.

New query APIs on the 5-year database (`36.48 MiB`):
- `GetHistoryBounds()`: **2.56 ms** (`1.7 KiB` allocated)
- `GetCollectionStatus()`: **0.71 ms** (`2.1 KiB` allocated)
- `ReadBucketsRange` (1 interface, 1 day, excluding zeros): **6.39 ms** (`226.5 KiB` allocated vs. `4,761 KiB` in v0.13.0)

Explicit compaction (`VACUUM`) on a synthetic 10-day / 10-interface v6 database (`35.64 MiB`, `144,000` rows): migration produces `38.76 MiB` (`8,906` free pages / `34.79 MiB` reusable) in `8.84 s`; `octetledger db vacuum` shrinks the file to **`3.64 MiB`** (`-89.8%` vs. v6) in `0.29 s` with `0` free pages and exact integrity.

## 6. Native Qualification Summary and Residual Limitations

Qualified natively across all six platforms in GitHub Actions run [`52512997092`](https://github.com/Roman-Cuisset/octet-ledger/actions/runs/52512997092) (commit `0c85472`):
- 1,801 passing tests, 0 failures, 8 Windows-only tests skipped on Unix.
- 13 exact benchmark scenarios.
- Formatting clean (`dotnet format --verify-no-changes`).
- Fixes landed during M2 qualification: orphan validation before backup, concurrent migration backup reuse, reading SQLite header from the existing `guard` stream on Linux, executing `PRAGMA busy_timeout = 0;`, `BEGIN EXCLUSIVE;`, and `ROLLBACK;` as separate commands, and temporarily releasing `flock` around Darwin `libsqlite3` lock probes.

**Residual limitations**:
- **macOS > 4 GiB live traffic**: ABI probe verified natively (`MACOS_ABI_OK=1` on Intel and Apple Silicon) and 64-bit parsing > 1 TiB verified by unit tests; CI runners only transferred ~111 MiB on `en0`.
- **POSIX restore locking**: rejects active SQLite transactions (read/write) and `flock` locks, but POSIX cannot block `rename()` against an *idle* third-party SQLite connection without an active transaction, and a theoretical TOCTOU window remains between the probe and `File.Replace`.
- **CLI `octetledger interfaces` listing**: intentionally displays individual counters for `eth0` and SR-IOV slave `enP*` (parity with `ip link`); SR-IOV deduplication applies in `NetworkInterfaceClassifier.ApplyBoundaryPolicy(samples)` and `NetworkInterfaceSelector.SelectPrimary(samples)`.
- **Multiple simultaneous VPNs**: overlapping traffic remains a documented limitation when multiple VPN/tunnel interfaces are active concurrently.
- **Unix automatic in-place updates**: `update install` and `rollback` remain Windows-only (planned for v0.15.0).
