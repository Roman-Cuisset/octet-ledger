# Changelog

## 0.17.0 — Advanced Statistics and Analytics

- Add Core statistics by calendar period, coverage-aware comparisons and local deterministic forecasts.
- Add interface and application rankings and a dashboard activity calendar.
- Add multiple network, interface and application budgets with recurring or fixed cycles and on-demand local alerts.
- Add analytics commands and UTF-8 text, JSON, CSV and standalone printable HTML reports.
- Add a responsive local dashboard with distinct application and interface views.
- Keep OLDG v7 and OLAP v1. Document the new [Core integration contracts](docs/octelyo-integration-v0.17.0.md).
- Preserve signed numeric comparison values in CSV. Forecast threshold timestamps describe future crossings within the forecast period.
- Qualify the packages natively on six targets with .NET SDK 10.0.405. See the [v0.17.0 release notes](docs/release-notes/v0.17.0.md).

## 0.16.0 — Per-Application Network Monitoring

The release packages were qualified natively on Windows, Linux, and macOS, each on x64 and ARM64.
The retained results include 2,166 passes, eight Windows-only skips on Unix, and zero failures.
See the [release notes](docs/release-notes/v0.16.0.md) for provider limits and backup instructions.

- Move opt-in Windows ETW capture into Core and add partial Linux TCP socket diagnostics and macOS nettop providers.
- Preserve application identity, separate measurement scopes, and expose coverage, event losses, missing data and capture control through shared APIs.
- Add application history and recent rate queries, JSON/CSV export, and an Applications section in the local dashboard.
- Store new application history in a separate SQLite file. Keep the existing interface v7 database and legacy hourly application rows readable.
- Add independent application database checks, backup and restore, and an explicit command for both profile snapshots.
- Recover a recorded Windows ETW session after process termination, and verify collector paths before modules have initialized.
- Refresh application rankings and coverage in the dashboard while retaining keyboard focus and submitted filters.
- Document [provider limits and permissions](docs/architecture-v0.16.0.md) and [Core integration for Octelyo](docs/octelyo-integration-v0.16.0.md).

## 0.15.0 (2026-12-30) — Native Platform Integration and Full Functional Parity

> **Status**: Released on December 30, 2026. Qualified natively across all six platforms (`win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`) on commit `ffbc56e` (GitHub Actions run `52791246890`): **2,031 passing tests, 0 failures, 8 Windows-only skips on Unix**. See [docs/release-notes/v0.15.0.md](docs/release-notes/v0.15.0.md) for the full list of packages, SHA-256 checksums, and known limitations.
>
> **Upgrade note (Linux/macOS)**: `v0.14.0` predates the built-in Unix self-updater. Perform a one-time manual upgrade using `install-unix.sh` from the `v0.15.0` archive; integrated updates become available starting from `v0.15.0`.

### M2 qualification fixes & hardening

- **Unix updater durability**: flush copied binaries and transaction journals with `FileStream.Flush(flushToDisk: true)` and call POSIX `fsync(dirfd)` (using arch-neutral `O_RDONLY = 0` and UTF-8 `byte[]` marshaling for `CA2101`) after atomic renames; surface corrupt transaction journals in `doctor` and `update status`; clean leftover temp backup files during idempotent recovery without touching `octetledger.rollback`.
- **Unix rollback compatibility fix (`0528b34`)**: populate `ProcessStartInfo.ArgumentList` before calling `Process.Start` in `UnixUpdateManager.CheckDatabaseCompatibilityAsync` so `database check` actually executes against the candidate database.
- **macOS `launchd` restart fix (`6777127`)**: re-bootstrap the `LaunchAgent` (`bootout` + `bootstrap`) on explicit `collector start`/`restart` to avoid stalling 15+ seconds on `ThrottleInterval=15`, while preserving throttling for real crash loops.
- **Real native M2 qualification**: verified `v0.14.0 → v0.15.0` migration via `install-unix.sh`, real `0.15.0 → 0.15.99` integrated update/rollback/incompatible-DB-refusal/read-only-dir-refusal, real `systemd --user` & `launchd` `install`/`status`/`dup`/`TMPDIR`-mismatch/`restart`/`stop`/`start`/`kill -9` crash recovery/`uninstall`, and **live macOS >4 GiB `lo0` loopback counter continuity** (`4.08 GiB` RX/TX exact match with `netstat` on both Intel and Apple Silicon).

### Native platform integration & functional parity

- Establish permanent cross-platform parity matrix in [docs/FUNCTIONAL_PARITY.md](docs/FUNCTIONAL_PARITY.md) and update [docs/ROADMAP.md](docs/ROADMAP.md) to *Native Platform Integration and Full Functional Parity*.
- Add [docs/architecture-v0.15.0.md](docs/architecture-v0.15.0.md).
- Preserve SQLite schema v7, all `v0.14.0` engine features, Windows behavior, and `OctetLedger.Core` API compatibility.

### Integrated Unix self-updater & rollback (`OctetLedger.Cli`)

- Add `UnixUpdateManager` implementing atomic, rollback-capable self-updates (`octetledger update install`, `rollback`, `recover`) on Linux and macOS:
  - Approved GitHub HTTPS downloads, SHA-256 verification (with explicit same-origin integrity note), and safe `.tar.gz` extraction via .NET `GZipStream` + `TarReader` (rejecting traversal, symlinks, hardlinks, devices, duplicates, and oversized archives).
  - ELF64 (Linux) and Mach-O 64-bit (macOS) architecture header validation and pre-staging disk-space checks.
  - Exclusive update lock (`.octetledger-update.lock`), recoverable JSON transaction journal (`.octetledger-update-state.json`), same-filesystem atomic POSIX rename, automatic rollback on post-replacement failure, and SQLite schema compatibility check before rollback.
  - External package-manager protection (refuses overwriting Homebrew, Linuxbrew, Snap, Flatpak, Nix, `/usr/bin`, or non-writable directories).
  - Strict respect for macOS Gatekeeper/SIP (never strips quarantine/xattrs).

### Linux `systemd --user` & macOS `launchd` hardening

- Add `CollectorServiceManagerInfo` and `CollectorTaskManager.GetServiceManagerInfo()` querying real service state (`systemctl --user is-enabled`/`is-active`, `launchctl print gui/<uid>/<label>`), detecting stale executable paths, and reading Linux `loginctl` linger state read-only (never enabled silently).
- Harden `BuildSystemdUserUnit` (`%` specifier escaping, `SuccessExitStatus=3`, `SyslogIdentifier=octetledger-collector`, atomic write, `restart` on reinstall) and `BuildLaunchAgentPlist` (`ProcessType=Background`, `ThrottleInterval=15`, `ExitTimeOut=20`).
- Move Unix lock files (`collector.lock`, `collector-control.lock`, settings lock, bounded journal lock) beside their target files/data directory so `TMPDIR` differences between interactive shells and daemons cannot bypass locking.
- Check Unix startup result explicitly in `CollectorTaskManager.StartCore` and stop the systemd unit cleanly during `StopCore`.
- Add cross-platform `octetledger collector restart` and enrich `octetledger collector status`.

### Installer scripts, diagnostics & CLI parity

- Add `scripts/install-unix.sh` and `scripts/uninstall-unix.sh` (bundled in Unix `.tar.gz` packages via `scripts/package-unix.sh`) supporting paths with spaces, upgrades with rollback copies, optional `--purge-data`, and package-manager refusal.
- Upgrade `octetledger doctor [--json]` to be non-destructive, offline, and comprehensive across all platforms (version, OS/arch, provider, service manager, autostart, linger, paths, permissions, config, SQLite schema/integrity, updater state, and platform limitations).
- Preserve `octetledger --version` with zero network/SQLite/settings dependencies (exit `0`).
- Harden Unix `DiagnosticsCommand.IsLocalExportPath` for container/tmpfs `DriveType.Unknown` while still rejecting network destinations.
- Guard headless Linux browser auto-open in `DashboardCommand`, align `interface_identity_changed`/`counter_unavailable` labels in `dashboard.js`, and remove stale Windows-only wording from CLI help topics and `database` usage strings.
- Extend `scripts/verify-unix.sh` for M2 native qualification.

## 0.14.0

### Storage efficiency & SQLite schema v7

- Migrate SQLite schema from v6 to v7 (`application_id = OLDG`, `user_version = 7`) while preserving all measurement semantics:
  - Add compact integer `adapter_key` on `adapter_state`.
  - Store positive intervals in `WITHOUT ROWID` `traffic_minute(adapter_key, minute_epoch)` with index `ix_traffic_minute_time`.
  - Compress contiguous measured zero-traffic intervals per UTC hour into `WITHOUT ROWID` `traffic_zero_span` (`55s <= interval <= 90s`; gaps and isolated readings remain unmerged).
  - Convert `traffic_archive_day` to `WITHOUT ROWID` `(adapter_key, day_epoch)` with index `ix_traffic_archive_day_time`.
  - Store `collection_sample.captured_epoch_ms` as an integer timestamp with index `ix_collection_sample_time`.
- Implement safe WAL-compatible transactional migration from v1–v6 to v7 with free-disk-space check, verified pre-migration online backup (`.pre-v<X>-to-v7.bak`), atomic table swap, before/after aggregate verification, and automatic rollback on failure.
- Preserve exact zero-vs-missing semantics across retention (including splitting zero spans across retention cutoffs and sub-hour timezone midnights).

### Shared query APIs (`OctetLedger.Core`)

- Add `TrafficStoreQueries.cs` with additive, cancellable public APIs: `GetFirstAvailableDateUtc`, `GetLastAvailableDateUtc`, `GetHistoryBounds`, `ListInterfaces`, `GetCollectionStatus`, `ReadUnmeasuredPeriods`, `ReadBucketsRange`, `ReadBucketsPage` (keyset pagination), `StreamBucketsAsync`, `QueryAggregated` (`Hour`/`Day`/`Week`/`Month`/`Total`), `GetStorageStatistics`, and non-blocking `RunMaintenance` (passive WAL checkpoint + `PRAGMA optimize`).
- Preserve all v0.13.0 public APIs on `TrafficStore`.

### Network engine reliability & POSIX restore hardening

- **Linux SR-IOV**: parse `IFF_SLAVE` (`0x0800`) in `LinuxNetlinkParser`, resolve `/sys/class/net/<if>/master` in the `/proc/net/dev` fallback, add `NetworkInterfaceSample.IsSlave` and `MeasurementBoundaryRole.ExcludedSlave`, exclude enslaved SR-IOV interfaces whose `IFLA_MASTER` is a counted physical interface from default totals (without excluding bridge/bond slaves or deduplicating by MAC), and add sample-aware `NetworkInterfaceSelector.SelectPrimary`.
- **macOS**: validate `sockaddr_dl.sdl_len >= 6` before reading index/type and add explicit ABI assertions returning non-zero on mismatch in `scripts/probes/macos_ifmib_check.c`.
- **Multi-VPN**: document overlapping-traffic limitation when multiple VPN/tunnel interfaces are active simultaneously.
- **Continuity**: rebaseline with explicit `interface_identity_changed` and `counter_unavailable` gaps on ID/type changes or negative counter readings.
- **POSIX restore locking**: add non-mutating SQLite `BEGIN EXCLUSIVE; ROLLBACK;` lock probe alongside `flock` (`FileShare.None`) when the destination has a valid SQLite header.

### Benchmarks, qualification & documentation

- Add reproducible benchmark harness (`tests/OctetLedger.Benchmarks`) comparing v0.13.0 vs v0.14.0 across 1–20 interfaces and 4d–5y histories, plus synthetic v6-to-v7 migration benchmark (72.1%–97.9% smaller SQLite databases across tested synthetic scenarios; not a universal guarantee).
- Qualified natively across all six platforms (`win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`) in GitHub Actions run `52512997092` (commit `0c85472`): 1,801 passing tests, 0 failures, 8 Windows-only tests skipped on Unix, 13 exact benchmark scenarios, formatting clean, and schema v7 migration verified.
- Note on migration and disk space: v1–v6 databases migrate automatically with a verified `.pre-v<X>-to-v7.bak` backup. Older binaries cannot open schema v7 databases (restore the backup to downgrade). Physical file size may not shrink immediately until explicit compaction (`octetledger collector stop`, `octetledger db vacuum`, `octetledger db check`, `octetledger collector start`).
- Add `docs/architecture-v0.14.0.md`, `docs/octelyo-integration-v0.14.0.md`, and `docs/release-notes/v0.14.0.md`.

## 0.13.0

### Cross-platform common engine (`OctetLedger.Core`)

- Add cross-platform contracts (`INetworkInterfaceProvider`, `NetworkInterfaceSample`, `NetworkCounterWidth`, `NetworkCounterReliability`, `NetworkInterfaceClassification`, `MeasurementBoundaryRole`).
- Preserve 100% of v0.12.0 public APIs and SQLite schema v6 (`application_id = OLDG`) with zero breaking changes.
- Add NuGet packaging metadata to `OctetLedger.Core` (`0.13.0`, MIT license, `LICENSE` and `README.md` embedded, sole dependency `Microsoft.Data.Sqlite` 10.0.16) for reproducible consumption by downstream projects such as Octelyo.
- Add `IApplicationTrafficProvider` and related capability/identity contracts (`ProcessIdentity` combining PID + start time, explicit `Unavailable`/`UnsupportedPlatform` states never conflated with zero bytes). No new Windows ETW implementation added.

### Native Linux & macOS network engines

- **Linux** (`Platform/LinuxNetworkInterfaceProvider.cs`): native `rtnetlink` (`NETLINK_ROUTE` / `RTM_GETLINK` / `IFLA_STATS64`, `IFLA_LINKINFO`/`IFLA_INFO_KIND`, `IFLA_OPERSTATE`, `IFLA_LINK`, `IFLA_MASTER`) with lightweight `/sys/class/net` metadata and `/proc/net/dev` fallback. Zero external commands and no root privileges required for global counters.
- **macOS** (`Platform/MacOsNetworkInterfaceProvider.cs`): `getifaddrs` (`AF_LINK`) enumeration and `sysctl` `IFMIB_IFDATA` counters with strict ABI size validation (180 bytes `if_data64`, 148 bytes legacy `if_data`), avoiding `NET_RT_IFLIST2` truncation issues (`rdar://106029568`). Verified against macOS 15.8.3 SDK headers on both Intel (`x64`) and Apple Silicon (`arm64`).
- **Windows** (`Platform/WindowsNetworkInterfaceProvider.cs`): v0.12.0 `GetIPStatistics()` engine, native launcher, `Zone.Identifier` handling, CLI, dashboard, and updater preserved intact.

### Classification, VPN deduplication & accounting

- Centralize interface classification in `NetworkInterfaceClassifier` (Windows driver markers, Linux `IFLA_INFO_KIND`, Unix alphanumeric prefixes such as `tailscale0`, `wg0`, `tun0`, `tap0`, `utun*`, `docker0`, `veth*`, `br-*`, `virbr0`, `bond0`, VLAN `*.N`, `lo*`, `awdl*`, `llw*`, `anpi*`, `ap*`).
- Fix the Unix alphanumeric prefix boundary limitation identified during Octelyo's audit while keeping renamed Windows hardware adapters classified as physical via driver description.
- Add `CounterDeltaCalculator` for 64-bit deltas, conservative resets (never negative deltas), opt-in rate-bounded 32-bit wraparound, ID-reuse detection (`SystemIndex`/`LinkKind`), long-interval gaps without fabricated distribution, and monotonic rate calculation.

### Platform services & cross-platform CLI

- Support XDG paths on Linux (`$XDG_DATA_HOME/OctetLedger` / `~/.local/share/OctetLedger`) and `~/Library/Application Support/OctetLedger` on macOS while keeping `%LOCALAPPDATA%\OctetLedger` unchanged on Windows.
- Replace Windows-only `Local\` mutexes on Unix with exclusive file locks (`FileShare.None` without `DeleteOnClose`).
- Harden SQLite restore locking on Unix (`FileShare.None` and wrapping `SqliteException` during WAL recovery into `IOException`).
- Add user-level `systemd --user` (Linux) and `launchd` LaunchAgent (macOS) collector integration with explicit fallback messages when user service sessions are unavailable.
- Guard `apps monitor` and automatic in-place `update install`/`rollback` on Linux/macOS with explicit refusal messages; keep `update check` supported on all 6 RIDs.
- Package Unix releases as `.tar.gz` preserving `0755` executable bits with `docs/unix-install.md` bundled as `INSTALL.md`.

### Qualification

- Qualified natively on all 6 GitHub Actions runners (`win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`) with SDK `10.0.405`: zero test failures across every executed suite (285/285 Windows x64 & ARM64, 283/283 Linux x64 & macOS Intel/Apple Silicon, 256/256 Linux ARM64 non-browser), 23/23 Windows lifecycle steps on x64 and ARM64, and `OctetLedger.Core.0.13.0.nupkg` isolated consumption verified.

## 0.12.0

### Collector architecture & VBScript removal

- Completely remove the dependency on VBScript and Windows Script Host. Automatic collection now uses a small native Win32 launcher (4,096 bytes x64, 5,120 bytes ARM64) embedded in `octetledger.exe` and a least-privilege per-user Windows scheduled task.
- Start the background collector without any terminal window and without inheriting caller stdio handles.
- Restart the collector automatically after an unexpected termination on the scheduled task's one-minute watchdog check (measured at 59.72 s on x64 and 60.02 s on ARM64). Deliberate `collector stop` requests persist across watchdog checks and logon.
- Wait for Windows file notifications between samples so deliberate stop requests do not require one-second polling.

### Migration & WinGet portability

- Migrate legacy 0.11.1 startup entries and `.vbs` helper files during in-place ZIP upgrades while preserving SQLite history (schema 6), backups, and settings.
- Migrate an existing collector registration on first use of the new binary via the default WinGet portable alias while preserving `Zone.Identifier` and deliberate stops.

### Runtime, packaging & qualification

- Update the bundled self-contained runtime to **.NET 10.0.16** (`Microsoft.NETCore.App` 10.0.16) and `Microsoft.Data.Sqlite` 10.0.16 (SQLite 3.54.0).
- Use standard Deflate at `SmallestSize` compression when supported by the packaging runtime, reducing ZIP sizes compared to v0.11.1 by **3.54%** on x64 (36,858,491 → 35,553,096 bytes) and **3.19%** on ARM64 (36,090,425 → 34,939,867 bytes).
- Qualified natively on Windows x64 and ARM64 with WSH disabled: 246/246 Release tests, 23/23 installation lifecycle steps on both architectures, and 5/5 migration steps on ARM64 (plus ZIP/WinGet migration verified on x64). Known non-blocking limits: full WinGet client flow and standard-account sign-in/relogon remain unverified on ARM64; rollback to 0.11.1 with VBScript enabled remains unverified.

## 0.11.1

### Collector registration for portable package managers

- Preserve the Windows download zone mark during collector registration and startup. When a marked executable fails to launch, report its path and point the user to package verification and Windows approval.
- Resolve portable package alias symlinks when comparing the running worker and its saved identity, so startup, stop, and uninstall can identify the collector through the WinGet alias.
- Test alias resolution against a live Windows process and verify that the startup diagnostic preserves the executable and its alternate streams.

## 0.11.0

### Security

- Render local interface names, interruption reasons, and collector event kinds as text in dashboard timelines instead of interpreting them as HTML.
- Exercise hostile local data in a real Chromium browser regression test.
- Require the advertised loopback authority, restrict the dashboard to GET and HEAD, and reject cross-origin browser requests. Apply a content security policy and serve HTML, CSS, and JavaScript as separate embedded assets.

### Statistics correctness

- Ignore late or repeated pre-captured collection frames without replacing newer counter baselines, changing interface availability, or regressing collection history.
- Acquire SQLite's write lock before reading current Windows counters in both `collect` and `monitor`, serializing competing collectors while preserving clock rollback and counter-reset handling.
- Add regressions for out-of-order and repeated frames, disconnection history, reset baselines, migrated databases, concurrent writers, and failed acquisition. Preserve the existing database schema and stored history; no retroactive correction of previously inflated totals is attempted.
- Attribute application payload bytes to the UTC hour of each ETW event when a capture spans multiple hours.

### Dashboard measurement fidelity

- Split Trend curves and shaded areas at days without measurements instead of substituting zero or joining unmeasured periods; preserve isolated measured points.
- Bound Catmull-Rom Bézier control points to adjacent measured values, preventing negative traffic and overshoot between samples.
- Distinguish measured zero-byte days, including daily archives without raw observations, from missing measurements and baseline-only observations in all three chart modes.

### Dashboard interruption scope

- Distinguish collection-wide interruptions from selected-interface interruptions with filled and hollow markers, separate tooltip labels, and an explicit legend.
- Ignore interruptions of excluded interfaces when marking the chart, while retaining them in the complete interruption timeline; honour explicit virtual-interface preferences.
- Keep unknown coverage separate from interruptions and classify intervals on half-open day boundaries, including instantaneous clock events.

### Dashboard accessibility and report performance

- Expose chart mode selection and day summaries to assistive technology. Support arrow navigation, Home, End, and Escape, with readable chart labels and contained scrolling on narrow screens.
- Aggregate raw and archived all-time totals per interface before joining adapter metadata. Reuse adapter metadata and classifications and parse stored timestamps using their round-trip format with a fallback for older formats.

### Automatic SQLite retention

- Apply configured raw retention after successful `collect` calls and on the first successful `monitor` collection of each local calendar day.
- Skip repeated maintenance within a running monitor and use indexed SQLite checks on restart; reuse the existing transactional coverage boundary without changing the database schema or settings format.
- Preserve archived traffic and observation aggregates atomically; retry interrupted retention and serialize competing maintenance writers.
- Cover configured retention, same-day restarts, rollback after an interrupted archive, old imported rows, concurrent maintenance, long outages, and both daylight-saving transitions.

### Network interface classification

- Prefer the device/driver description over the user-editable interface name, so hardware renamed with `VPN`, `WAN`, `TAP`, `Virtual`, or an asterisk is not hidden solely by its name.
- Match virtual-driver markers on term boundaries, replace the overly broad `WAN`/`Miniport` exclusions with `WAN Miniport`, and retain detection of known virtual/tunnel drivers.
- Preserve explicit preferences and interface selectors, the single-interface fallback, and unfiltered `--all` reports without rewriting stored interface metadata.

### Installation, rollback, and database restore

- Set a configurable deadline for executable calls during installation and rollback, including recovery calls. Package the shared PowerShell process helper for both architectures.
- Remove the Internet-origin mark from the installed executable after validation while preserving the mark on downloaded files and other named streams.
- Refuse SQLite restores while a client holds the destination open or when journal files remain without the original database. Recover journals left by an interrupted process before preserving the previous database and replacing it.
- Exercise timeouts, rejected updates and rollbacks, and preservation of installed files, settings, and statistics in the Windows lifecycle test.
- Bound the update version check even if a child process keeps an output pipe open after the version process exits.
- Restore the retained version’s collector registration after a failed update and remove newer startup entries when rolling back to a legacy collector.
- Retry the atomic restoration of the working executable when a brief Windows file lock interrupts recovery from a failed rollback.
- Run the .NET test suite on native Windows x64 and ARM64 in the release workflow. Use the supported `apps top --count 100` in live IPv6 validation.
- Start the kernel ETW provider before opening the application traffic event source so `apps monitor` can capture TCP and UDP traffic.
- Prefer installed Chrome for dashboard browser tests and use Edge when Chrome is unavailable.

## 0.10.1

### Virtual adapter filtering & documentation

- Exclude Windows WAN miniports (`WAN Miniport (IP)`, `(IPv6)`, `(Network Monitor)`, etc.), Wi-Fi Direct virtual adapters, and synthesized adapters with asterisk in names from default physical selection.
- Prevent inactive zero-byte virtual adapter rows from cluttering dashboard and daily reports.
- Update README dashboard preview screenshot with the modern v0.10.x interactive SVG chart.

## 0.10.0

### Interactive SVG traffic chart

- Replace static HTML bars with a high-performance interactive SVG chart featuring 3 viewing modes:
  - **Stacked**: Combined download (cyan-blue) and upload (purple) with rounded pill tops.
  - **Side-by-side**: Grouped download and upload bars for direct 1-to-1 comparison per day.
  - **Trend**: Smooth Catmull-Rom spline curves with translucent shaded area fill and day vertices.
- Add dynamic Y-axis scale with 5 reference gridlines and formatted byte units.
- Add quick stats summary bar: Total Download (with percentage), Total Upload (with percentage), Download/Upload ratio, and Peak day.
- Add floating glassmorphism tooltip card with exact download/upload metrics, percentages, observation count, and interruption warnings.
- Replace intrusive full-column warning boxes with clean, discrete interruption indicator dots.
- Highlight current day with bold styling and partial measurement indication.

## 0.9.0

### Dashboard redesign

- Redesign the web dashboard with a modern dark theme, gradient accents, and improved visual hierarchy.
- Split chart bars into stacked download (blue) and upload (purple) with hover tooltips showing per-day breakdown.
- Add collapsible sections for collection health, observations, interruptions, and events to reduce page length.
- Add cards with colored accent borders and tinted metric values for total, daily average, and peak day.
- Add status bar with colored health indicator dot reflecting collector state and consecutive errors.
- Add timeline visualization with colored dots for interruptions and collector events.
- Improve table readability with right-aligned numeric columns and hover highlights.
- Improve responsive layout for narrow viewports.

## 0.8.0

### Visibility and collection health

- Add `octetledger history` subcommand displaying next expected collection time, tracking start, raw observation detail boundaries, and interruption records with factual reason codes.
- Distinguish measured zero traffic from unobserved intervals and post-interruption traffic volume across CLI reports and the web dashboard.
- Expose explicit `Precision` (`counter intervals`, `daily archives`, `mixed`) on report rows, JSON, and CSV exports.
- Redesign the web dashboard with collection health indicators, striped bars for unmeasured intervals, and a dedicated interruptions timeline.

### Bounded logging and local diagnostics

- Centralize bounded structured JSON logging (`collector.log` <= 8 KiB active with repeat deduplication, rotating across `.log.1`, `.log.2`, `.log.3`).
- Route launcher errors through native `collector log` command to keep all log writers strictly bounded.
- Add `octetledger diagnostics preview` and `octetledger diagnostics export <path>` for privacy-safe local support reports without network transmission or private identifiers.

### Release gates and transition validation

- Gate releases on real native installation lifecycle validation on GitHub Actions runners before packaging artifacts.
- Add safe Windows transition testing (`scripts/test-windows-transition.ps1`) with two-phase `--prepare` / `--verify` across Wi-Fi/Ethernet, VPN, sleep, and reboot.
- Add local IPv6 ETW monitoring probe (`scripts/test-windows-ipv6.ps1`) and automated deterministic network transition tests.

## 0.7.1

### Collector reliability

- Add an independent per-user scheduled watchdog for missing workers, missing launchers, and workers with no successful collection for more than three minutes.
- Replace the semaphore with a directory-scoped exclusive file lock that Windows releases after a forced process termination.
- Keep deliberate stops persistent across supervision checks; preserve the last successful collection timestamp and require fresh readiness when starting.
- Isolate startup registrations and watchdog tasks by data directory; preserve the installation's `LOCALAPPDATA` in both generated scripts.
- Schedule the watchdog's first timer in the future with an explicit UTC boundary so task replacement does not miss its initial trigger.

### Correctness and recovery

- Reject non-finite live/monitor intervals and invalid or repeated global data-directory options without crashing.
- Serialize settings mutations and preserve unrelated concurrent changes; reject malformed settings without overwriting the original file.
- Preserve committed WAL traffic during database restoration; reject invalid schemas and orphaned traffic without replacing a healthy destination.
- Archive retention by local calendar day, handle daylight-saving boundaries, and exclude daily archives from hourly reports.
- Respect explicit virtual-interface preferences, select active zero-byte adapters, and keep every period when falling back to a historical interface.
- Rebaseline both traffic-rate directions when either interface counter resets.
- Reject overflowing or rounded-to-zero budgets; report undefined comparison changes when previous usage is zero.
- Render dashboard interface names as text, use server-local calendar dates, distinguish missing history from zero traffic, and show API failures and actual interface scope.
- Keep low-traffic physical interfaces visible in diagnostics and report stopped or delayed collectors as unhealthy.
- Handle malformed update metadata and terminate version-probe children on cancellation or timeout.
- Include IPv6 ETW traffic events and surface capture failures without leaving the command waiting for its configured duration.
- Validate rollback candidates before interruption; retain executable recovery backups on restoration failure and clean failed fresh installations.
- Fix executable restoration under Windows PowerShell by using a real backup path instead of a null string argument to `File.Replace`.

## 0.7.0

### Clarity

- Label `summary` and `interfaces` output as live Windows counters that can reset independently of OctetLedger history.
- Describe `live` as measuring rate between Windows counter reads.
- Print the data source, scope, and included interfaces at the top of stored reports (`today`, `daily`, etc.).
- Show interface scope, last collection time, generation time, and partial-day markers in the dashboard.
- Add an explanatory footer to the dashboard distinguishing per-day chart totals from per-interface table rows.

### Diagnostics

- `status` now shows current Windows interfaces alongside OctetLedger stored interface history, making it clear which adapters have recorded data and how the two data sources differ.
- `doctor` lists physical interfaces with their Windows counters and OctetLedger history, reports the last collection time, and suggests diagnostic commands when problems are found.
- Show whether the default interface was selected automatically or saved by user.

### Help and documentation

- Reorganize top-level help around three tasks: see current rate, see past usage, check collection health.
- Add help topics for `status`, `interfaces`, `live`, and `summary` explaining their data source.
- Group README commands by data source (Windows counters vs OctetLedger history).

## 0.6.2

- Show the interface name on every dashboard row so Wi-Fi and Ethernet traffic from the same day are distinguishable.
- Aggregate dashboard charts, daily averages, and peak-day values by calendar day across physical interfaces.

## 0.6.1

- Keep separate rows for every physical Wi-Fi/Ethernet interface in default stored reports, so switching interfaces cannot hide earlier traffic.
- Continue excluding VPN and virtual adapters by default to avoid duplicate transport traffic; `--all` still exposes every adapter.
- Report the exact longest collection interval, interface, and period instead of only emitting a generic gap notice.

## 0.6.0

### Reliability

- Rebaseline an interface without recording traffic when either Windows counter resets or an observation timestamp moves backward.
- Preserve exact totals and real elapsed intervals across multi-day collection and resume-from-sleep gaps.
- Reject healthy but unrelated SQLite files during import instead of accepting any valid SQLite database.
- Tag databases with an OctetLedger `application_id`, reject newer unsupported schemas without modifying them, and dispose failed database connections cleanly.
- Centralize interface and application table creation in one transactional, versioned schema manager.

### Windows and release engineering

- Build and execute the ARM64 binary on a native GitHub-hosted Windows ARM64 runner.
- Execute every release binary on its target architecture before packaging.
- Reject incomplete Authenticode secret configuration, timestamp over HTTPS, check signing command exit codes, and remove temporary certificates even after failure.

### User experience

- Add focused `help <command>` topics and a task-oriented top-level help screen.
- Expand `status` with data mode, database integrity, retention, and automatic-backup state.
- Make portable data-directory collection explicit and prevent it from accidentally controlling the registered per-user collector.
- Label elevated ETW per-application totals as explicit-window estimates, track process lifecycle events, group unresolved identities safely, and support Ctrl+C capture completion.
- Add a clearer project introduction, release/download badges, quick start, synthetic dashboard preview, and a reusable public launch kit.

## 0.5.0

- Added installation diagnostics, safe self-update with rollback, budgets, comparisons, projections, retention, automatic backups, portable data directories, the local dashboard, and opt-in per-application ETW monitoring.
