# OctetLedger Roadmap (v0.13.0 to v1.0.0)

## 1. Introduction

This document defines the official roadmap for **OctetLedger** from **v0.13.0** through the first major stable release (**v1.0.0**).

It serves as the single reference for planned scope, versioning policy, permanent priorities, architectural constraints, and development organization. Planned features described here are **not yet available** unless explicitly marked as released.

- **Official repository**: <https://github.com/Roman-Cuisset/octet-ledger>
- **Current stable release**: [v0.16.0](https://github.com/Roman-Cuisset/octet-ledger/releases/tag/v0.16.0) (qualified commit `1fda60f`, released December 31, 2026)

## 2. Project Vision

OctetLedger is a free, open-source, cross-platform network bandwidth monitor written in C#/.NET 10 under the **MIT License**.

It maintains a distinct, focused identity:

- Command-line interface (CLI).
- Local read-only web dashboard.
- Independent background collector.
- Local SQLite storage.
- Privacy by design (no packet capture, no telemetry, offline-first).
- Low resource overhead and simplicity.
- Autonomous operation without cloud dependencies.

**Target platforms (six native architectures):**

- Windows x64 and ARM64.
- Linux x64 and ARM64.
- macOS Intel (`osx-x64`) and Apple Silicon (`osx-arm64`).

## 3. Relationship with Octelyo

`OctetLedger.Core` is the shared, cross-platform, versioned network engine used by both **OctetLedger** and **Octelyo**.

**Octelyo** is an independent graphical application built with Avalonia UI under the **GPL-3.0** license.

- OctetLedger and Octelyo keep completely separate installations, background collectors, SQLite databases, settings, user interfaces, and release cycles.
- Fundamental engine improvements are implemented in `OctetLedger.Core` and delivered to Octelyo through versioned upgrades, avoiding unnecessary duplication of core functionality.
- OctetLedger follows its own roadmap. Additional requirements from Octelyo are folded into the most appropriate planned OctetLedger version without duplicating engines or routinely disrupting the roadmap.
- No GPL-licensed code may be transferred into the MIT-licensed `OctetLedger.Core` engine without appropriate rights and licensing review.
- Roadmap updates in OctetLedger do not modify the Octelyo repository.

## 4. Version Summary

| Version | Theme | Status |
|---|---|---|
| [v0.13.0](#v0130--cross-platform-foundation) | Cross-platform foundation | Released (December 24, 2026) |
| [v0.14.0](#v0140--network-engine-reliability-storage-efficiency-and-query-apis) | Network engine reliability, storage efficiency, and query APIs | Released (December 29, 2026) |
| [v0.15.0](#v0150--native-platform-integration-and-full-functional-parity) | Native platform integration and full functional parity | Released (December 30, 2026) |
| [v0.16.0](#v0160--per-application-network-monitoring) | Per-application network monitoring | Released (December 31, 2026) |
| [v0.17.0](#v0170--advanced-statistics-and-analytics) | Advanced statistics and analytics | Released |
| [v0.18.0](#v0180--performance-and-distribution) | Performance and distribution | Planned |
| [v0.19.0](#v0190--stability-and-10-readiness) | Stability and 1.0 readiness | Planned |
| [v1.0.0](#v100--first-major-stable-release) | First major stable release | Planned |

## 5. Detailed Roadmap

### v0.13.0 — Cross-platform foundation

**Status**: Released on December 24, 2026.  
**Release**: <https://github.com/Roman-Cuisset/octet-ledger/releases/tag/v0.13.0>  
**Commit**: `0670772ed9b70cbbe076fef65366a7efd21f3bc3`

**Delivered:**

- Windows, Linux, and macOS support.
- Six architectures executed and tested natively (`win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`).
- Native OS network counter engines.
- Cross-platform abstractions.
- Network interface classification.
- VPN double-counting prevention with documented limitations.
- Shared `OctetLedger.Core` engine.
- Versioned NuGet package under the MIT license.
- Compatibility with v0.12.0 public APIs.
- SQLite schema v6 compatibility.
- 1,675 cumulative passing tests across all six targets.
- Six standalone self-contained distributions.
- Published on GitHub Releases.

For technical details and documented platform limitations, see [docs/architecture-v0.13.0.md](architecture-v0.13.0.md) and [docs/unix-install.md](unix-install.md).

### v0.14.0 — Network Engine Reliability, Storage Efficiency and Query APIs

**Status**: Released on December 29, 2026.  
**Release**: <https://github.com/Roman-Cuisset/octet-ledger/releases/tag/v0.14.0>  
**Qualified commit**: `0c85472` (GitHub Actions run [`52512997092`](https://github.com/Roman-Cuisset/octet-ledger/actions/runs/52512997092))

For technical details, reproducible synthetic benchmarks, migration/compaction procedures, and residual limitations, see [docs/architecture-v0.14.0.md](architecture-v0.14.0.md), [docs/octelyo-integration-v0.14.0.md](octelyo-integration-v0.14.0.md), and [docs/release-notes/v0.14.0.md](release-notes/v0.14.0.md).

**Context — reported observations from Octelyo endurance qualification:**

Octelyo consumes `OctetLedger.Core` v0.13.0 (commit `0670772ed9b70cbbe076fef65366a7efd21f3bc3`). The following metrics are **reported observations** from the Octelyo `1.0.0-rc.1` endurance run (not independently reproduced benchmarks):

- 104.95 hours of continuous collection.
- 6,288 one-minute samples.
- Zero collector crashes or restarts.
- No significant interruptions.
- Correct exclusion of Tailscale and Hyper-V/WSL interfaces from the default physical total.
- SQLite database size of 15.58 MiB.
- 62,860 rows in `traffic_minute`.
- 10 recorded interfaces.
- 37,716 rows belonging to six consistently idle (zero-traffic) interfaces (~60% of rows).
- Observed growth of approximately 3.6 MiB/day.
- Default raw retention of 90 days.

These observations support engine stability over that endurance run while highlighting a meaningful opportunity for storage optimization.

Reported optimizations in Octelyo `1.0.0-rc.2`'s own data adapter achieved:

- First-date lookup: 0.98 ms.
- Today's statistics: 1.94 ms.
- Reading and aggregating 4.3 days: 38 ms.
- UI startup: approximately 3 seconds (down from 20.44 seconds previously).

Earlier performance bottlenecks should not be automatically attributed to the shared engine; they primarily concerned how Octelyo queried and consumed it.

**High priorities (network reliability):**

- Automatic SR-IOV deduplication.
- Use of Linux interface master/slave relationships, including `IFLA_MASTER`.
- Validation of macOS counters beyond 4 GiB.
- Verification of potential truncation and precision limits in native counters.
- Advanced handling of simultaneous VPNs.
- Double-counting prevention with WireGuard, Tailscale, OpenVPN, and virtual interfaces.
- Hardened protection for concurrent SQLite restores on POSIX systems.
- Handling of connection and interface changes.
- Handling of interface identifier resets and reuse.
- Recovery after sleep and collection interruptions.

**Medium priorities (diagnostics and uncertainty):**

- Network classification diagnostics.
- Improved reporting for uncertain measurements.
- Documentation of measurement boundaries.
- Clear distinction between measured, estimated, and unavailable data.

**A. Storage efficiency:**

- Analysis of real SQLite storage growth.
- Study of sparse measurement storage.
- Study of separating collection coverage from traffic volumes.
- Evaluation of compressing consecutive idle periods.
- Optimization of interface registration.
- Analysis of SQLite indexes and query execution plans.
- Optimization of retention, aggregations, and compaction.
- Analysis of long-term database growth.
- Reduction of disk writes and memory allocations where relevant.
- Preservation of concurrent read/write performance.

No specific storage architecture is prescribed prematurely. Design choices must be justified by code analysis, measurements, and benchmarks.

**B. Measurement semantics and data integrity:**

Preserving the explicit distinction between the following states is mandatory:

- A real measurement of zero bytes.
- A disconnected interface.
- An unavailable interface.
- An unmeasured period.
- A collector interruption.

A missing row must never be treated as proof of zero traffic, and zero-byte rows must not be deleted blindly.

Any schema evolution must provide:

- A consistent pre-migration backup.
- A safe, transactional migration path.
- Reliable recovery after an interruption.
- Preservation of existing histories.
- Exact preservation of measured traffic volumes.
- Before/after verification of statistics.
- Compatibility with concurrent reads and writes.
- Explicit handling of incompatible schema versions.

Absent information from older databases must never be fabricated retroactively.

**C. Shared query APIs:**

Evaluate and propose efficient APIs in `OctetLedger.Core` for:

- First and last available date lookup.
- Time-bounded range reads.
- Interface filtering.
- Direct SQLite statistical aggregations where appropriate.
- Progressive reading of histories.
- Pagination.
- Fast inspection of collection status.
- Cancellation of long-running queries.

Existing API compatibility should be preserved wherever possible. Consumers of the shared engine—including Octelyo—should not need to depend directly on the internal SQLite schema or reimplement the same query optimizations.

**D. Reproducible qualification:**

Plan before/after comparative benchmarks covering:

- 1, 5, 10, and 20 interfaces.
- Active and inactive interfaces.
- Extended idle periods with no traffic.
- Real or simulated collection interruptions.
- VPN and virtual interfaces.
- Histories spanning 30 days, 90 days, 1 year, and 5 years.

Deterministic synthetic data may be used for long-duration histories where appropriate.

Measure:

- Physical database size (including WAL files when relevant).
- Row counts.
- Growth of raw and aggregated data.
- CPU usage.
- Memory usage.
- Disk I/O activity.
- Query response times.
- Migration time and temporary disk space required.
- Accuracy of results.

No artificial target for size or resource reduction may compromise accuracy, safety, or reliability.

**Planned execution structure (maximum three missions):**

- **M1**: analysis, architecture, implementation, and targeted tests.
- **M2**: native qualification, benchmarks, migrations, and regression testing.
- **M3**: release publication after explicit authorization.

Existing data compatibility and Windows stability must be preserved.

### v0.15.0 — Native Platform Integration and Full Functional Parity

**Status**: Released on December 30, 2026.  
**Release**: <https://github.com/Roman-Cuisset/octet-ledger/releases/tag/v0.15.0>  
**Qualified commit**: `ffbc56e` (GitHub Actions run [`52791246890`](https://github.com/Roman-Cuisset/octet-ledger/actions/runs/52791246890))

**Objective**: Achieve full functional parity across Windows, Linux, and macOS (all six native architectures: `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`), making Linux and macOS first-class platforms while preserving all v0.14.0 features, SQLite schema v7, Windows reliability, and `OctetLedger.Core` compatibility.

See [docs/FUNCTIONAL_PARITY.md](FUNCTIONAL_PARITY.md) for the permanent cross-platform functional parity matrix and [docs/architecture-v0.15.0.md](architecture-v0.15.0.md) for the M1 design.

**Delivered scope:**

- Exhaustive cross-platform functional parity matrix (`docs/FUNCTIONAL_PARITY.md`) as a permanent project standard.
- Integrated, atomic, rollback-capable self-updates on Linux and macOS (`.tar.gz`, SHA-256 verification, safe extraction with traversal/symlink/link protection, architecture header validation, disk-space checks, exclusive locking, recoverable transaction state, package-manager ownership protection).
- Safe rollback with SQLite schema compatibility checks (never silently restores older backups over newer data).
- Hardened user-level `systemd --user` integration on Linux (escaping, duplicate-exit handling, journald logging, real service state inspection, read-only linger detection, non-systemd guidance).
- Hardened user-level `launchd` LaunchAgent integration on macOS (throttling, background process type, exit timeout, real service state inspection, Gatekeeper/SIP/xattr compliance).
- Data-directory-scoped Unix process locks (immune to `TMPDIR` differences between interactive shells and background service sessions).
- Cross-platform `collector restart` and enhanced `collector status`.
- User installer and uninstaller scripts (`scripts/install-unix.sh`, `scripts/uninstall-unix.sh`) bundled in Unix release archives.
- Unified, non-destructive, offline-capable `octetledger doctor [--json]` diagnostics across all platforms.
- Platform-accurate CLI help text and dashboard gap labels.
- Native verification script enhancements (`scripts/verify-unix.sh`) prepared for M2 qualification (including reboot and re-login checklist).

**Explicit boundaries:**

- Preserve SQLite schema v7 without speculative schema changes.
- Do not start v0.16.0+ features (per-application attribution, advanced analytics, new package repositories, or native GUI).
- Keep per-application ETW monitoring clearly scoped as Windows-only until v0.16.0.

### v0.16.0 — Per-application network monitoring

**Status**: [Released on December 31, 2026](https://github.com/Roman-Cuisset/octet-ledger/releases/tag/v0.16.0). The seven distribution packages have verified SHA-256 checksums. See the [functional parity matrix](FUNCTIONAL_PARITY.md) for native evidence and platform limits.

**Objective**: Provide opt-in application traffic attribution in the shared engine.

- Common Core API for capture, identities, directional volume, coverage, recent rates and history.
- Windows ETW, Linux TCP socket counters, and macOS nettop with platform-specific privileges and coverage.
- Separate persisted identities for executable paths, unresolved process instances, system, and unattributed traffic.
- Hourly application history, explicit archival and retention, and read-only access to legacy name-based history.
- CLI ranking, history and export, plus an Applications section in the local web dashboard.
- Keep application capture opt-in and independent of the per-user interface service. Persistent application capture requires a separate design for Windows ETW permissions and provider health.
- [Architecture](architecture-v0.16.0.md) and [Core integration guide](octelyo-integration-v0.16.0.md).

**Explicit boundaries:**

- Do not promise cross-platform parity where OS APIs or permissions do not support it.
- Never represent an unavailable feature as zero usage.
- Do not delay an entire release solely because a specific platform attribution engine requires further research.

### v0.17.0 — Advanced statistics and analytics

**Status**: [Released as v0.17.0](https://github.com/Roman-Cuisset/octet-ledger/releases/tag/v0.17.0). Qualified on six native targets.

**Objective**: Enrich OctetLedger's own analysis and reporting capabilities.

**Scope:**

- Period comparisons: day, week, month, and year.
- Network and interface forecasts labeled as estimates, with history and coverage requirements.
- Multiple local budgets with on-demand alerts.
- Customizable thresholds and billing/tracking periods.
- Detailed history per interface.
- Per-application history where available.
- Activity calendar and interface and application rankings.
- Configurable text, JSON, CSV and HTML reports.
- Improved CLI statistics.
- Improved usability and readability of the local web dashboard.
- Accessibility improvements, keyboard navigation, and contrast.

OctetLedger retains its local web dashboard and will not develop a native desktop GUI competing with Octelyo.

### v0.18.0 — Performance and distribution

**Status**: Planned.

**Objective**: Optimize resource consumption and improve software availability.

**Planned features:**

- Measured CPU usage optimization.
- Memory usage optimization.
- General performance refinement (priority SQLite storage and query optimizations are moved forward to `v0.14.0` to avoid duplicating work).
- Reasonable reduction in release archive size.
- Preservation of standalone self-contained distributions.
- Evaluation and possible integration of Homebrew.
- Evaluation and possible distribution of DEB packages.
- Evaluation and possible distribution of RPM packages.
- Continued WinGet maintenance.
- Possible publication of `OctetLedger.Core` on NuGet.org, strictly subject to explicit authorization.
- Expanded Linux compatibility based on real user needs.

New distribution channels should only be introduced if their ongoing maintenance remains reasonable.

### v0.19.0 — Stability and 1.0 readiness

**Status**: Planned.

**Objective**: Prepare a durable, maintainable major release.

**Planned work:**

- Stabilization of `OctetLedger.Core` public APIs.
- Stabilization of CLI commands.
- SQLite compatibility and migration hardening.
- Targeted security checks.
- Complete user documentation.
- Developer documentation.
- Shared engine integration documentation.
- Full native qualification of all supported architectures.
- Endurance and extended-collection testing.
- Verification of privacy guarantees and fully local operation.
- Reproducible release procedures.
- Documented handling of known limitations.

### v1.0.0 — First major stable release

**Status**: Planned.

**Objective**: Deliver mature, reliable, and durable cross-platform bandwidth monitoring software.

**Release criteria:**

- Stabilized shared architecture.
- Sufficiently stable public APIs.
- Reliable network data collection.
- Proven data integrity and compatibility.
- Documented installation and maintenance workflows.
- Controlled resource usage and performance.
- Preserved privacy guarantees.
- Native qualification of all officially supported architectures.
- Clearly documented known limitations.
- Shared engine ready for long-term use by Octelyo.

Version `1.0.0` must reflect genuine maturity, not merely a version number bump.

## 6. Versioning Policy

- `0.x.0` releases introduce new features and functional evolutions.
- `0.x.1`, `0.x.2`, and subsequent patch releases fix concrete defects.
- Critical fixes may be published independently of the roadmap.
- Additional requirements from Octelyo are folded into the most appropriate planned release.
- Features may be moved or regrouped when doing so offers a clear practical benefit.
- No artificial release deadlines are imposed.
- Planned features must not be presented as already available.
- No release may be published without explicit authorization from the project maintainer.

## 7. Permanent Priorities

In strict order of importance:

1. Data reliability and integrity.
2. Network measurement accuracy.
3. Security and privacy.
4. Low overhead and performance.
5. Cross-platform compatibility.
6. Maintainability and architectural simplicity.
7. New features.
8. Reasonable expansion of distribution channels.

Feature growth must never compromise these fundamental priorities.

## 8. Permanent Architectural Constraints

- MIT license for both OctetLedger and `OctetLedger.Core`.
- Compatibility with Octelyo under GPL-3.0.
- No custom kernel drivers.
- No mandatory paid code-signing certificates.
- No paid commercial components.
- No telemetry.
- No cloud dependency required for operation.
- No disabling of OS security protections.
- Native OS APIs preferred.
- Minimal dependencies.
- Never fabricate or invent network measurements.
- Preserve existing user data.
- Prevent network double counting.
- Clearly distinguish cross-compilation from native qualification.
- Full independence of OctetLedger and Octelyo installations.
- No transfer of GPL code into the MIT engine without appropriate rights.

## 9. Development Organization

The following operating rules apply across all planned versions:

- Target two or three focused missions per release when reasonable.
- Group compatible work items together.
- Use the least costly model and effort level sufficient for the task.
- Prefer Gemini Helium Medium or High in Antigravity.
- Use Codex or a stronger model only when actual task complexity justifies it.
- Avoid unnecessary subagents and orchestrators.
- Run targeted tests during development.
- Perform proportionate full qualification before release.
- Reuse previously verified evidence and results where valid.
- Use targeted CI reruns.
- Use GitHub Actions for native architectures not available locally.
- Avoid redundant broad audits.
- Avoid speculative optimizations.
- Produce one consolidated final report per mission.
- Maximize AI quota efficiency without compromising quality, security, or integrity.
