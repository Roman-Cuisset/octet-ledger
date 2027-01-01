# OctetLedger 0.17.0 architecture

OctetLedger 0.17.0 adds a shared analytics engine for the CLI, the local dashboard, and Core consumers.

## Design

- Core resolves calendar periods and reads indexed OLDG v7 and OLAP v1 histories through their existing stores. The result contracts carry observed integral byte counts, the requested perimeter, the effective half-open period and explicit coverage.
- The new CLI and dashboard share a query adapter. Period arithmetic, aggregation, forecasts and budget evaluation belong to Core. Dashboard JavaScript renders the results and handles form state.
- The dashboard uses a compact navigation rail on desktop and a wrapping horizontal navigation on mobile. Overview puts observed usage and coverage first, then the traffic series, period comparison and budgets. History exposes the series, activity calendar and statistics. Interfaces and Applications use separate measurement views. Budgets and Reports have dedicated workflows.
- The dashboard uses system typography, tabular numbers, high-contrast text and a local light and dark palette. Blue identifies received traffic, teal identifies sent traffic, and semantic warning styling accompanies text. Layout uses 4, 8, 12, 16, 24 and 32 px spacing, compact controls, labelled forms, visible focus and native keyboard navigation. The chart has a table equivalent. Missing records, partial observations and estimates have separate presentation states.

## Persistence and operations

The collector uses the existing storage and capture paths. Budget configuration and active-cycle alert state live in a versioned local file beside the histories. Checkout, installation and backup paths can be isolated with `--data-dir`. The M1 test fixtures use separate synthetic histories.

## Measurement and calendar rules

- Periods are half-open. The calendar resolves local midnight, starts weeks on Monday, handles daylight-saving folds and computes actual elapsed durations. Previous-year weeks use ISO week numbers, with week 53 mapped to the last ISO week when needed. The same calendar day in a non-leap year clamps February 29 to February 28.
- Interface analytics use the minute containing the recorded counter difference. The engine keeps only complete timestamp buckets at query edges. A delta belongs to its stored minute, including counter movement across a collection interruption when OLDG retained it. Coverage signals that imprecision.
- Network scope shares the collector's interface classification, with the saved interface preferred, then recorded physical interfaces, then one deterministic last-observed fallback. Explicit interface scopes use stored IDs. This analytics policy is stable across reference periods and is distinct from the legacy CLI's per-report automatic traffic-volume fallback. Rankings and shares apply to the selected accounting perimeter. Use the interface view and explicit interface queries to inspect excluded adapters separately.
- Each observed volume is an exact integral decimal byte count. Large SQL aggregates use integer sub-totals. Recorded zero spans contribute zeros and their reported time. Missing series intervals carry null observed volumes. Interface coverage uses stored interruption reasons, precision and per-interface measured duration with a 0.1% tolerance for stored interval timing. Selected interfaces can overlap in time. Observed seconds are only exposed for a single raw interface. Old records without collection evidence remain partial.
- A daily archive contributes only when its stored start aligns to a day in the configured archive zone and that day fits the period. The default archive zone is the host's local zone. OLDG v7 does not store the originating zone or the exact per-minute breakdown of archived rows. For archives moved between zones, pass the originating archive zone to Core. A day crossing a series boundary contributes to the period total when its entire day fits the period. The finer series marks the unavailable resolution.
- Application volumes use whole UTC hour keys from OLAP v1, with a separate legacy ETW path. A group maintains its identity, mechanism and accounting scope. Application shares use the observed denominator for that mechanism and scope, before search and pagination. Unattributed rows keep their recorded identity. Linux TCP socket payload coverage excludes UDP, ETW measures process TCP/UDP payload with possible event loss, and nettop reports process socket counters with provider-specific limits. No application amount is subtracted from the interface total. Application silence remains unknown for an individual application.
- Distribution statistics use complete intervals only. Percentiles linearly interpolate between adjacent ordered values at zero-based index `p × (n − 1)`. The mean per valid interval divides by its sample count. Calendar rates divide by elapsed hours or elapsed seconds divided by 86,400, including across DST transitions. These are means. Maximum and record values refer to complete aggregation intervals.
- Comparisons report both effective durations and coverage states. The elapsed mode matches elapsed seconds for an ongoing current period, bounded by both periods. The full-reference mode keeps the full requested reference. The absolute change compares observed byte counts. Relative change requires complete, equal-duration periods and a positive baseline. Comparable daily mean change requires complete coverage and normalizes each side by its own elapsed duration.

## Forecasts and budgets

The default forecast projects the mean per elapsed second from the previous seven complete local days. The weighted method uses weights 1 through 7 from oldest to newest. The weekly profile uses fourteen complete days and separate weekday means. These options handle stable traffic, changing demand and repeating weekday patterns with small, inspectable inputs. Recency weighting reacts faster to changes and responds more strongly to isolated peaks. The weekly model requires two observations of each weekday. No forecast is emitted for incomplete recent history, incomplete elapsed coverage, finished periods or application scopes. The estimate adds projected remaining traffic to measured traffic, then rounds each direction to the nearest whole byte with ties to even. A threshold time is derived from the first projected segment that reaches the configured limit. The engine returns the method, sample period and coverage.

Daily, ISO weekly, monthly and yearly budgets use calendar boundaries and clip the first cycle to the configured start date. A billing cycle uses its original anchor day, clamped independently for each month. For example, a 31st anchor starts on February 28 or 29, then on March 31. Fixed periods have an exclusive end. Limits and thresholds use decimal arithmetic with whole-byte limits. GB uses 1,000,000,000 bytes and GiB uses 1,073,741,824 bytes.

An observed overage remains an overage with partial coverage. Remaining bytes in partial data are an upper bound within the selected measurement convention. An unknown observed volume has unknown remaining bytes. The consumed percentage is based on recorded bytes. The observed daily mean uses elapsed days and is labelled as observed. Application budgets measure their specified source scope.

Alert evaluation is on demand through `budget evaluate`, `alerts --evaluate` or **Check alerts** in the dashboard. Dashboard and report reads preview budget status. No collector query or permanent service is added for budgets. A threshold generates one record per cycle, a strict overage has its own record, and a forecast risk can clear. A material budget edit resets alert state. A rename preserves it. Evaluation on the next cycle starts a fresh state. `alerts` lists the last persisted current-cycle assessment and its timestamps.

Budget state uses a small versioned JSON file with a separate cross-process lock, sync to a same-directory temporary file, and atomic replacement. Unix writes use user-only file mode. Windows uses the profile directory's inherited security. `budget backup` creates a consistent new copy. `database backup-profile` includes the budget file when present and snapshots OLDG v7 and OLAP v1 through read-only connections. A v0.16.0 rollback retains the file and continues to use the existing legacy monthly settings. Store backups and restore operations for OLDG and OLAP retain their original formats.

OLAP publications from callers sharing one history object run in sequence. The backup path retries transient SQLite lock results with fresh connections and a finite retry window. Failures still reach the caller when storage is unavailable or contention persists.

## Local API and export boundaries

The dashboard listens on its advertised loopback authority. Only the budget action accepts JSON POST. It requires the exact browser Origin, the application action header and the current dashboard launch key. The fragment in the launch URL transfers the key to browser session storage and is removed before normal navigation. The server rejects foreign fetch metadata and caps the body at 16 KiB. GET queries, report parameters and simultaneous analytical requests are bounded. HTML is escaped, CSV text cells are protected from spreadsheet formulas, and export routes use fixed file names. Downloads are progressively written from bounded aggregate results. CLI export paths are explicit and existing destinations are rejected. No PDF engine or external service is involved.

OLAP rankings aggregate accounting groups before joining application names. Broad requests can scan primary-key order, while narrow requests can seek by hour. Analytics use SQLite's progress handler to observe cancellation during statement execution, including grouping before the first result row. Native dashboard validation redacts launch fragments before archiving its journals.

## M2 qualification inputs

Run Release with the repository-pinned SDK and the six native targets. Retest the v0.16.0 command and profile compatibility, the existing capture mechanisms, OLDG/OLAP backup integrity and read-only exports. Include unit, live provider and dashboard checks on each relevant target. Repeat Windows and Unix budget file concurrency, abrupt restart and access-control checks in isolated profiles. Verify platform-specific coverage is identical through Core, the CLI and the browser.

The analytics fixture creates new synthetic histories with configurable days and application cardinality. Assign separate disposable destinations to the 7, 30, 90, 365 and 1,825-day runs. Use the same as-of instant for every comparison. Set application cardinalities to 0, 25, 150 and 500 according to the workload. The older portion of histories longer than 90 days uses daily archives.

```text
dotnet run -c Release --project tests/OctetLedger.Benchmarks -- analytics NEW_DIRECTORY 30 150 2026-12-31T18:18:00Z
```

Record query latency, caller allocations, peak working set, concurrent query/write behavior and export throughput separately. Compare like-for-like reference scenarios. Use `scripts/verify-analytics-dashboard.mjs` with the generated fixture and an empty isolated server. Set `OCTET_DASHBOARD_BUDGET_ACCESS` to the launch key of the fixture dashboard in the test process. Review the browser captures at each width and theme.
