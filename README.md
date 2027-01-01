# OctetLedger

[![Build](https://github.com/Roman-Cuisset/octet-ledger/actions/workflows/build.yml/badge.svg)](https://github.com/Roman-Cuisset/octet-ledger/actions/workflows/build.yml)
[![Latest release](https://img.shields.io/github/v/release/Roman-Cuisset/octet-ledger)](https://github.com/Roman-Cuisset/octet-ledger/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/Roman-Cuisset/octet-ledger/total?style=flat)](https://github.com/Roman-Cuisset/octet-ledger/releases)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

**A privacy-first, cross-platform vnStat-style bandwidth monitor for Windows, Linux, and macOS.**

OctetLedger keeps a local history of upload and download usage without capturing packets. It reads
native OS interface counters, stores only counter differences in SQLite, and turns them into useful
hourly, daily, monthly, budget, comparison, and dashboard views. Its shared, versioned engine
(`OctetLedger.Core`, MIT license) supports x64 and ARM64 across all three operating systems.

OctetLedger 0.17.0 adds advanced statistics, period comparisons, rankings, an activity calendar,
multiple budgets, on-demand local alerts, and forecasts for network and interface usage. The
redesigned dashboard and CLI use the same Core analytics and support text, JSON, CSV, and HTML
reports. See the [analytics CLI guide](docs/analytics-cli-v0.17.0.md) and
[release notes](docs/release-notes/v0.17.0.md).

## Why OctetLedger?

| | OctetLedger |
|---|---|
| Privacy | No sites, IP addresses, or packet contents recorded |
| Setup | Per-user installation; no service account and no Administrator rights |
| Overhead | One counter sample per minute; no continuous packet capture |
| Ownership | Offline-first SQLite database under your user profile (Windows, Linux XDG, macOS Application Support) |
| Engines | Native Windows IP Helper (`GetIPStatistics`), Linux `rtnetlink` (`IFLA_STATS64`), macOS `getifaddrs` + `sysctl` `IFMIB_IFDATA` |
| Reporting | CLI, JSON, CSV, budgets, comparisons, and a local dashboard |
| Recovery | Integrity checks, automatic backups, safe updates, and rollback |

The interface collector reads interface counters. Per-application monitoring is opt-in and runs
in the foreground. Windows uses ETW, Linux samples observable TCP sockets, and macOS samples
process traffic with nettop. Coverage and permissions vary by platform.

## Quick start

1. Download the correct ZIP from the [latest release](https://github.com/Roman-Cuisset/octet-ledger/releases/latest).
2. Extract it and run `install.cmd`.
3. Open a new terminal:

```powershell
octetledger doctor
octetledger today
octetledger dashboard
```

The first sample establishes a baseline; recorded traffic appears after the next one-minute sample.

![OctetLedger local 30-day interactive dashboard](docs/images/dashboard.png)

## Install

Download the x64 or ARM64 ZIP from GitHub Releases, extract it, and run `install.cmd`. The installer
needs no administrator privileges, adds `octetledger` to the user PATH, and starts an invisible
collector every 60 seconds. A per-user Windows scheduled task starts collection at logon, checks
the collector every minute, and restarts it automatically after an unexpected exit. It runs with
the signed-in user's privileges and starts the collector without a terminal window or any VBScript /
Windows Script Host dependency. The ZIP installer migrates existing collector registrations while
preserving SQLite history and settings.
Each ZIP is self-contained (including .NET 10.0.16) and has a matching `.sha256` file. Compare its
first field with the output of `Get-FileHash -Algorithm SHA256 <zip-path>` before extracting.

Windows may show a security warning when you first run `install.cmd` from a downloaded ZIP.
After validating the executable, installation and rollback remove the Internet-origin mark from
the installed `octetledger.exe`. The downloaded files keep their marks, and Windows security
policies still apply.

WinGet is updated separately from GitHub Releases. The WinGet package is available with:

```powershell
winget install --id RomanCuisset.OctetLedger --exact
winget install octetledger
```

For a WinGet portable installation, start background collection once with:

```powershell
octetledger collector install
```

A WinGet portable upgrade replaces the executable. With the default WinGet alias, the first CLI
command that uses OctetLedger data, or `octetledger collector status`, migrates an existing 0.11.1
collector registration and preserves a deliberate stop. Use `octetledger collector install` to
start collection explicitly after the upgrade or when using a custom WinGet link location.
Run `octetledger collector uninstall` before removing the portable package with WinGet.

Collector registration preserves the Windows download zone mark. If Windows blocks the background
launch, compare the reported executable with the one in the official ZIP after checking the ZIP’s
published SHA-256. Use Windows’ approval for that file if offered, or contact your administrator.

### Linux and macOS (`.tar.gz`)

Self-contained single-file archives (including .NET 10.0.16) are published for `linux-x64`,
`linux-arm64`, `osx-x64`, and `osx-arm64` with matching `.sha256` files. Executable permissions
(`0755`) are preserved on extraction. No root/sudo privileges are required for ordinary collection.

- **Linux**: `systemd --user` unit (`~/.config/systemd/user/octetledger-collector.service`) via `octetledger collector install`, data under `$XDG_DATA_HOME/OctetLedger` (default `~/.local/share/OctetLedger`).
- **macOS**: `launchd` user LaunchAgent (`~/Library/LaunchAgents/io.github.romancuisset.octetledger.collector.plist`) via `octetledger collector install`, data under `~/Library/Application Support/OctetLedger`.
- **Installer & uninstaller**: bundled `install-unix.sh` and `uninstall-unix.sh` scripts support per-user installs, paths with spaces, upgrades with rollback copies, and optional `--purge-data`.
- **Updates**: `octetledger update check|status|install|rollback|recover` works on Windows, Linux, and macOS (with SHA-256 verification, safe extraction, atomic replacement, and package-manager ownership protection). Linux and macOS users on `v0.14.0` must perform a one-time manual upgrade using `install-unix.sh` from the `v0.15.0` archive; integrated updates become available starting from `v0.15.0`.

See [docs/unix-install.md](docs/unix-install.md) for complete verification, installation, upgrade, and uninstall steps, and [docs/FUNCTIONAL_PARITY.md](docs/FUNCTIONAL_PARITY.md) for the permanent cross-platform parity matrix.

### Shared Engine (`OctetLedger.Core`)

`OctetLedger.Core` is available as a .NET 10 package from GitHub Releases. Version 0.16.0 depends
on `Microsoft.Data.Sqlite` 10.0.16 and `Microsoft.Diagnostics.Tracing.TraceEvent` 3.2.6. The shared
engine uses separate SQLite databases for interface history (OLDG v7) and new application history
(OLAP v1). Downstream applications can pin the source revision or consume the versioned local
`.nupkg`. Keep the MIT license and copyright notice. See the
[architecture reference](docs/architecture-v0.16.0.md) and
[Octelyo integration guide](docs/octelyo-integration-v0.16.0.md).

## How to read the numbers

OctetLedger exposes two different kinds of network data:

| Commands | Source | Lifetime |
|---|---|---|
| `octetledger`, `summary`, `interfaces`, `live` | Current counters reported directly by Windows | Usually since each network adapter was initialized; counters can reset after a reboot, driver restart, or adapter disable/enable |
| `today`, `hourly`, `daily`, `weekly`, `monthly`, `total`, `dashboard` | Counter differences periodically recorded by OctetLedger | Persistent across reboots and adapter resets in `%LOCALAPPDATA%\OctetLedger` |

The Windows counters are the raw source, not historical reports. The first OctetLedger collection
establishes a baseline; later collections store the differences. Use `interfaces` to inspect what
Windows sees now, `live` for current transfer rates, and the stored-report commands for usage history.

Stored reports keep physical Wi-Fi and Ethernet rows separate. By default they exclude VPN and
virtual adapters because those can represent the same traffic a second time; use `--all` when those
interfaces are intentionally needed.

## Commands

```powershell
# Live Windows counters (can reset after reboot, driver restart, or adapter change)
octetledger                              # Primary interface counters
octetledger summary --all                # All active interfaces
octetledger interfaces                   # List interfaces and counters
octetledger interface set "Wi-Fi"        # Save the default interface
octetledger live                         # Real-time rate between counter reads

# Recorded OctetLedger history (persistent across reboots)
octetledger total                        # All recorded traffic since the beginning
octetledger today                        # Today's stored traffic
octetledger hourly --hours 24
octetledger daily --days 30
octetledger weekly --weeks 12
octetledger monthly --months 12
octetledger top --days 10

octetledger daily --json
octetledger monthly --csv report.csv
octetledger daily --all                  # Explicitly include every interface
octetledger history                      # Collector-wide observations, interruptions, known events
octetledger history --days 14
octetledger diagnostics preview          # Privacy-safe local diagnostic report
octetledger diagnostics export diag.json # Export report without sending data over network

octetledger collector status
octetledger collector install
octetledger collector stop
octetledger collector start
octetledger collector restart
octetledger collector uninstall

octetledger database check
octetledger database export D:\Backups\octetledger.db
octetledger database import D:\Backups\octetledger.db
octetledger database retention 90
octetledger database vacuum
octetledger database auto-backup enable

octetledger budget set 500GB
octetledger budget status
octetledger compare today yesterday
octetledger compare this-month last-month
octetledger dashboard
octetledger apps top --days 30
octetledger apps capabilities --json
octetledger apps monitor --seconds 60
octetledger apps status --json
octetledger apps stop
octetledger apps top --days 7 --format csv

octetledger version --verbose
octetledger doctor [--json]              # Full non-destructive diagnostics
octetledger status                       # Live OS vs OctetLedger data, collector health
octetledger update check
octetledger update install
octetledger update rollback
octetledger update recover
octetledger update status
octetledger update disable
octetledger daily --data-dir .\portable-data
```

Stored reports include every physical Wi-Fi/Ethernet interface by default, so switching from Wi-Fi
to Ethernet does not hide earlier traffic. VPN and virtual adapters are excluded to avoid duplicate
transport traffic. Use `--interface` to pin one adapter or `--all` to inspect every stored adapter;
rows remain separate and are never merged into a misleading grand total.

Automatic physical/virtual classification uses the adapter type and device/driver description.
A renamed friendly name does not override an available description; known virtual-driver markers
are matched as delimited terms rather than arbitrary substrings. The name is a fallback only when
the description is missing. This remains a heuristic: use an explicit preference or `--interface`
for an unrecognized driver. Filtering never deletes stored adapter history.

The first collection creates a baseline. Traffic is recorded from the next sample onward. Data and
settings live in `%LOCALAPPDATA%\OctetLedger`. Uninstalling the program preserves these files.
If a stored report detects that automatic collection is stopped, it prints a warning and the repair
command. Background collection retries transient errors and records them in `collector.log` instead
of silently exiting.

Concurrent `collect`/`monitor` commands serialize counter acquisition and storage with SQLite's writer
lock. Late or repeated pre-captured frames cannot replace newer baselines or alter collection history.
Current acquisitions still rebaseline after a clock rollback or counter reset. These corrections
apply to future collections. Previously recorded totals retain their original values.

Collector health is based on the latest successful collection, not only on the presence of a
process. `Running, collection delayed` means that the process exists but no collection has
succeeded for more than three minutes. `Running, retrying after errors` exposes repeated failures
while the last success is still recent. The status includes consecutive errors and points to the
log. Process control records the PID, process start time, and executable path, so another
`octetledger` command cannot be stopped as if it were the collector.

The watchdog restarts a missing collector at its next minute check and replaces a worker that
has not completed a successful collection for more than three minutes. A newly started worker gets
the same three-minute startup grace period. The exclusive collector lock is released by Windows even
after a forced process termination and is scoped to the data directory. `collector stop` persists
across watchdog checks and logon; only `collector start` or `collector install` clears that deliberate
stop. The last successful collection timestamp remains visible after stopping.

### Observation coverage and interruptions

OctetLedger explicitly records each collector observation frame, measured intervals, and valid zero-byte
intervals. An interruption is detected when no collection occurs for more than 90 seconds. OctetLedger
reports factual interruption periods with reason codes (`unknown_collection_gap`, `no_active_interfaces`,
`interface_not_up`, `counter_reset`, etc.). Unobserved time is never reported as zero traffic.
Each report row exposes its measurement precision (`counter intervals`, `daily archives`, or `mixed`).
`octetledger history` shows the collector-wide observation timeline, while the web dashboard displays
a collection health summary, interruptions timeline, and striped bars for unmeasured intervals.

All three dashboard chart modes distinguish a measured zero from a day without measurements in the
selected interface scope. A baseline observation alone is not a measured interval; retained zero-byte
daily archives remain measurements even when raw observation counts are unavailable. Trend curves
and shaded areas stop at missing days, retain isolated measured points, and stay between adjacent
measured values instead of overshooting below zero.

Use Tab to reach the chart and the arrow keys to move between days. Home and End jump to the
first and last days. Each day exposes its values and coverage, and Escape dismisses the tooltip.
On narrow screens the chart and tables scroll within their own sections.

Filled yellow markers indicate collection-wide interruptions; hollow yellow markers indicate an
interruption affecting an interface in the displayed scope. Excluded virtual adapters do not raise
chart warnings. Unknown coverage is labelled separately rather than blamed on the collector.
Observation counts remain collector-wide, and the detailed interruption timeline retains all interfaces.

Stored traffic is attributed to the time at which the counter difference is observed. OctetLedger
also stores the real elapsed time since the preceding observation. `Peak avg` is therefore the
highest average over an observed interval, not an instantaneous packet-level peak. Reports warn
when an interval exceeds 90 seconds. OctetLedger does not invent a minute-by-minute distribution
for traffic that occurred while the computer was asleep or collection was interrupted, so that
traffic may appear in the hour or day in which collection resumes.

Report interface selection uses physical interfaces that actually contain data in the requested
period. An explicit `--interface` filter is applied before `top` ranks days. Unknown options,
missing option values, and extraneous arguments return exit code 2.

Monthly budgets report current usage, remaining capacity, 75/90/100-percent warnings, and a
projection based on elapsed days. `compare` reports period-over-period change and a month-end
projection. `database retention` preserves older totals in local-calendar daily aggregates before
removing raw minute rows; `database vacuum` reclaims SQLite space. Hourly reports use only retained
raw minutes: a daily archive cannot recover individual hours. Archives made by older versions used
UTC dates and cannot be split back into exact local days after their raw minutes have been removed.

After a successful collection, `collect` checks the configured raw retention (90 days by default).
`monitor` checks on its first successful collection and when the local calendar date changes, not
on every sample. Indexed checks against existing SQLite state avoid redundant archiving after a
restart or a concurrent collector. Archiving, raw-row removal, and observation aggregation commit
together; an interrupted operation is retried without adding the same traffic twice. Historical
daily totals remain available. Vacuuming is still an explicit command, not an automatic daily task.

`dashboard` serves the local dashboard at the exact loopback URL it prints, including any
custom port. The 0.17.0 dashboard separates Overview, History, Interfaces,
Applications, Budgets and Reports. Budget management requires same-origin JSON requests.
The dashboard serves embedded assets and `--data-dir` selects isolated histories and settings.
Portable data directories deliberately do not control the registered per-user collector: use
explicit `collect` calls or keep `monitor` running with the same `--data-dir`.
On Windows, the default data root honors a nonempty `LOCALAPPDATA` environment variable; registered
collector task retains the root used at installation. Settings updates are serialized
and written atomically so concurrent commands do not overwrite unrelated preferences.
An existing malformed settings file is reported as an error and is never silently replaced with
default preferences by a settings mutation.

Per-application tracking is opt-in. `apps capabilities` reports the local provider, permissions,
and measurement limits. `apps monitor` uses Windows kernel ETW, Linux TCP socket diagnostics,
or macOS `nettop`. Windows usually needs an elevated terminal. On Linux, TCP counters are
available for visible sockets and process ownership is limited to readable procfs file descriptors.
macOS uses the system command with the current user's access. Sampled providers can miss very
short connections and processes.

`apps top` reads hourly volumes. Use `--format json` to obtain a stable ID and pass it to
`apps history --id ID` for recorded hours. `apps live` shows observed recent rates, and
`apps status` reports capture state and coverage. The local dashboard's Applications section
offers search, ranking, capture status and hourly detail. Recorded application quantities and
interface counters have different measurement scopes. See [the v0.16.0 architecture](docs/architecture-v0.16.0.md).

## Machine-readable output

`--json` writes a JSON array to standard output. Each row contains stable camel-case fields:
`period`, `interfaceId`, `interfaceName`, `bytesReceived`, `bytesSent`, `totalBytes`,
`averageBytesPerSecond`, `peakBytesPerSecond`, and `longestIntervalSeconds`. Byte values are integer
counts; rates and intervals are numeric bytes-per-second and seconds. New fields may be added in
future minor releases, but existing field names and units will not change without a major release.

`--csv` writes the same data with invariant-culture numbers and a UTF-8 byte-order mark. Text cells
that could be interpreted as spreadsheet formulas are prefixed with an apostrophe.

## Updates

To upgrade an existing ZIP installation manually, extract the new ZIP and run `install.cmd` in
the same Windows user profile. The installer keeps the database and settings in
`%LOCALAPPDATA%\OctetLedger`. OctetLedger 0.14.0 migrates supported databases (v1–v6) automatically
and transactionally to SQLite schema 7, creating a verified pre-migration backup
(`<db>.pre-v<X>-to-v7.bak`). Older binaries cannot open a schema 7 database; rolling back to an
earlier version requires restoring the compatible backup.

After migration, the physical database file size may not decrease immediately because SQLite keeps
freed pages for reuse. To reclaim unused disk space immediately, close any other processes using
the database, ensure sufficient free disk space, keep the pre-migration backup, and run:

```text
octetledger collector stop
octetledger db vacuum
octetledger db check
octetledger collector start
```

(`database` is also accepted in place of `db`.) Both 0.3.0 and 0.10.1+ support
`octetledger database backup <backup-path>` / `database export <backup-path>`.

Run `octetledger update check` to query the latest stable GitHub release. `octetledger update
install` downloads the package for the current x64 or ARM64 architecture, applies a body timeout
and size limit, verifies its published SHA-256 checksum, rejects unsafe archive paths, validates
the downloaded executable version, and then delegates replacement to the rollback-capable
installer. The previous executable is retained for `octetledger update rollback`.
Rollback checks that the retained executable can read the current database. If it reports an
incompatible database, restore a backup that the retained version can read before downgrading.

The PowerShell installation and rollback scripts allow 60 seconds for each executable call.
When running `install.ps1` or the installed `rollback.ps1` directly, use
`-ExecutableTimeoutSeconds` to set a limit between 1 and 300 seconds.

Interactive `summary` and `status` commands check at most once every 24 hours and print a short
notice when a newer version exists. Failed offline attempts are throttled too. Automatic checks
use a two-second timeout, never make the local command fail, and never download or install
anything. Use `octetledger update disable` or `octetledger update enable` to control these checks.
Installation always requires the explicit `update install` command.

## Backup and restore

`database export` and automatic backups cover the interface database, including any legacy ETW
rows stored there. Use `database backup-profile` to save both databases to a new directory.
It creates independently consistent SQLite snapshots and includes the v0.17.0 budget file when
present. Use `budget backup` for a separate budget and alert-state snapshot.

```powershell
octetledger database export D:\Backups\octetledger.db
octetledger database check D:\Backups\octetledger.db
octetledger database import D:\Backups\octetledger.db
octetledger database backup-profile D:\Backups\OctetLedger-profile
octetledger apps database check
octetledger apps database restore D:\Backups\OctetLedger-profile\octetledger-apps.db
```

`database auto-backup enable` creates at most one backup per day in the data directory and keeps
the seven newest backups. Import checks the source database, stops the installed collector when
necessary, replaces the active database atomically, preserves the previous database beside it as
`octetledger.before-restore-YYYYMMDD-HHMMSS-ID.db`, and restarts the collector. Close any dashboard
or portable monitor that still holds the destination open before retrying a refused import. A
journal left by an interrupted process is recovered before the previous database is saved.
If only journal files remain, import refuses to overwrite them or create a new database beside
them. Do not copy the live database manually. Schema changes are transactional, versioned with SQLite
`user_version`, and identified as OctetLedger data with SQLite `application_id`. The test suite
covers migrations.

`apps database backup` and `apps database restore` operate on application history alone.
Restoration preserves the previous file and requires an inactive application capture in that
profile. The app and interface databases keep independent schemas and can be restored separately.

## Build from source

The project targets .NET 10. Use the SDK in `global.json`. Publishing the self-contained Windows CLI
also builds a small native launcher with the Visual C++ build tools and Windows SDK for the target
architecture. On a cross-build machine, `OCTETLEDGER_CLANG` can point to `clang.exe` from LLVM-MinGW.

```powershell
dotnet restore
dotnet build --configuration Release --no-restore
dotnet test --configuration Release --no-build
dotnet publish src/OctetLedger.Cli --configuration Release --runtime win-x64 `
  --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:DebugType=None --output artifacts/win-x64
```

Dashboard security and chart tests run in a headless browser. They look for Google Chrome and then
Microsoft Edge in the standard Windows installation directories. Set `OCTETLEDGER_TEST_BROWSER`
to select another Chromium-based executable.

Releases contain self-contained single-file packages for Windows (`win-x64`, `win-arm64` `.zip`),
Linux (`linux-x64`, `linux-arm64` `.tar.gz`), and macOS (`osx-x64`, `osx-arm64` `.tar.gz`), plus the
`OctetLedger.Core` NuGet package. CI runs the test suite on native GitHub-hosted runners for all six
architectures (macOS verified on macOS 15.8.3 Intel and Apple Silicon; Linux verified on Ubuntu x64
and ARM64 runners and WSL2 Linux 6.6; Windows verified across full 23-step installation lifecycles on
both x64 and ARM64).

Release signing is enabled automatically when the repository secrets
`WINDOWS_SIGNING_CERTIFICATE_BASE64` and `WINDOWS_SIGNING_CERTIFICATE_PASSWORD` contain a real
code-signing certificate and password. Configuration is rejected when only one secret exists. The
workflow signs, timestamps over HTTPS, and verifies the embedded launcher and each executable before packaging, and always
removes the temporary certificate. Without those secrets, releases remain explicitly unsigned.

## Code signing policy

OctetLedger releases are currently **unsigned**. The application for free code signing through
[SignPath Foundation](https://signpath.org) was not accepted because the project is not yet
sufficiently well known. No code-signing certificate has been obtained through that program.

Windows may display SmartScreen warnings when downloading or running unsigned executables, and
macOS Gatekeeper may warn on unsigned binaries downloaded from a browser. Verify the published
SHA-256 checksum before running any release archive; do not disable system security protections.

This program will not transfer information to other networked systems unless specifically requested
by the user or the person installing or operating it.

## Privacy

OctetLedger normally stores interface identifiers, interface names, byte counters, and timestamps.
It does not record visited sites, IP addresses, or packet contents. Per-application process names
and byte totals are recorded only during explicit application capture. New application history
is stored in the local `octetledger-apps.db` alongside the interface history.
See the full [Privacy Policy](PRIVACY.md).

## Roadmap

See the [roadmap](docs/ROADMAP.md) for release status, planned milestones, and versioning policy.
The [functional parity matrix](docs/FUNCTIONAL_PARITY.md) tracks platform coverage and qualification.

## License

OctetLedger is released under the [MIT License](LICENSE).
