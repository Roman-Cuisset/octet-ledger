# OctetLedger Functional Parity Matrix

## Purpose and Permanent Rule

This document is the permanent reference for **OctetLedger** functional parity across all six officially supported native targets:

- **Windows x64** (`win-x64`) and **Windows ARM64** (`win-arm64`) — reference baseline.
- **Linux x64** (`linux-x64`) and **Linux ARM64** (`linux-arm64`).
- **macOS Intel** (`osx-x64`) and **macOS Apple Silicon** (`osx-arm64`).

> **Permanent project rule**: Every new feature must be designed for Windows, Linux, and macOS from inception. Windows features are never removed to simulate parity. Any platform restriction must be technically demonstrated, documented explicitly, and handled safely without fabricating results.

### Qualification Baseline

- **Release**: [v0.15.0](https://github.com/Roman-Cuisset/octet-ledger/releases/tag/v0.15.0) (released December 30, 2026).
- **Qualified commit**: `ffbc56e` (GitHub Actions run [`52791246890`](https://github.com/Roman-Cuisset/octet-ledger/actions/runs/52791246890) — **6 / 6 native platforms green**).
- **Tests**: **2,031 passing tests, 0 failures, 8 Windows-only skips on Unix** (`CollectorIdentityMatchesALiveProcessThroughAPortableAlias` and `StartupDiagnosticPreservesTheDownloadMarkOnTheAliasTarget` × 4 Unix targets; 27 Chromium browser tests omitted on `linux-arm64` due to no preinstalled browser).

### Status Legend

| Code | Meaning |
|---|---|
| **Q** | Available and natively qualified with archived evidence |
| **P** | Partially available or partially qualified (see notes column for exact limitation) |
| **D** | Deferred to a planned future release (not missing permanently; see roadmap version) |
| **N/A** | Not applicable for a demonstrated technical/OS reason |

### v0.17.0 native analytics qualification

Qualified source `2793c0105e79ceaa70db960543f24ca60a73bfdc` passed the pinned
.NET 10.0.405 build, formatting, native tests and packaged profile checks across Windows,
Linux and macOS on x64 and ARM64. The Linux ARM64 Chromium tests ran separately on
Ubuntu 22.04 ARM64 with the browser sandbox enabled. The application providers retain the
platform coverage and permission limits in the v0.16.0 table. The base suites recorded
2,326 passing tests, eight Windows-only skips on Unix, and no failures. The packaged updater
and collector lock checks contributed eight additional native passes. Both Windows targets
completed the 23-step installation lifecycle. The total was 2,334 passes, eight skips and
zero failures. Low disk space was simulated. Physical disk exhaustion and power loss were
outside the test scope. [Native run](https://github.com/Roman-Cuisset/octet-ledger/actions/runs/53064779242) · [Analytics architecture](architecture-v0.17.0.md).

### v0.16.0 application traffic and upgrade qualification

Qualified source `1fda60fda7a07863fea7602f1d41346dfc5787aa`. The detailed tables below describe the v0.15.0 baseline. Native qualification used the exact self-contained v0.16.0 archives, ten concurrent IPv4 TCP workloads and separate IPv6 and UDP probes as applicable. [Main run](https://github.com/Roman-Cuisset/octet-ledger/actions/runs/52965129831) · [Linux ARM64](https://github.com/Roman-Cuisset/octet-ledger/actions/runs/52965760536) · [Linux ARM64 browser tests](https://github.com/Roman-Cuisset/octet-ledger/actions/runs/52967976839) · [Apple Silicon](https://github.com/Roman-Cuisset/octet-ledger/actions/runs/53001149212/job/164107408275).

| Capability | win-x64 | win-arm64 | linux-x64 | linux-arm64 | osx-x64 | osx-arm64 |
|---|---|---|---|---|---|---|
| Application RX/TX | Q · kernel ETW, TCP/UDP v4/v6 | Q · kernel ETW, TCP/UDP v4/v6 | P · sampled TCP v4/v6 | P · sampled TCP v4/v6 | P · nettop TCP/UDP v4/v6 | P · nettop TCP/UDP v4/v6 |
| UDP | Q · controlled v4/v6 probes | Q · controlled v4/v6 probes | N/A · outside TCP scope | N/A · outside TCP scope | P · sampled v4/v6 probes | P · sampled v4/v6 probes |
| Capture permissions | P · authorized system logger; standard-token denial verified | P · authorized system logger; delegated rights unverified | P · readable procfs ownership in the collector's namespace | P · same constraints | P · nettop access and available process metadata | P · nettop access and available process metadata |
| Capture lifecycle | Q · explicit capture, duplicate refusal and verified stale ETW session recovery | Q · same native checks | Q · explicit capture and stop | Q · explicit capture and stop | P · explicit capture and stop; abrupt child cleanup unverified | P · explicit capture and stop; abrupt child cleanup unverified |
| Dashboard Applications | Q · Chromium and HTTP | Q · Chromium and HTTP | Q · Chromium and HTTP | Q · HTTP on Ubuntu 24.04; Chromium sandboxed on Ubuntu 22.04 | Q · Chromium and HTTP | Q · Chromium and HTTP |
| Interface collection, v7 and OLAP backup and reopen | Q | Q | Q | Q | Q | Q |

Windows reports observed payload and the provider's event-loss count. Automatic recovery requires a receipt that still matches the native logger and a verified exited owner. Linux reports received and acknowledged TCP payload deltas for sockets visible on two samples. UDP and connections that close between samples are outside that scope. macOS reports nettop process deltas from bounded runs and discards the cumulative baseline. Short processes and gaps between runs reduce coverage. Both sampled providers leave native event-loss counts unavailable.

Application capture is a separate foreground session. Recent rates require a measured interval. Observed traffic with uncertain ownership is reported as unattributed. Application bytes and interface bytes have independent accounting scopes. See [provider architecture and future approaches](architecture-v0.16.0.md) and the [native ETW ownership probes](https://github.com/Roman-Cuisset/octet-ledger/actions/runs/52928825256).

The Ubuntu 24.04 ARM64 runner refused to start Chromium with its sandbox. The targeted Ubuntu 22.04 ARM64 run passed all 32 filtered dashboard test cases on the exact same candidate source, including the 12 that launch Chromium, with the sandbox enabled. [Linux ARM64 browser evidence](https://github.com/Roman-Cuisset/octet-ledger/actions/runs/52967976839).

The targeted Apple Silicon run used macOS 15.8.3 with an ARM64 OS and process. Release and native updater tests passed with 361 successes and two Windows-only skips. The verified archive passed native installation, launchd lifecycle, migration from v0.15.0, independent SQLite backup and reopen, and TCP/UDP nettop probes.

---

## Executive Summary (v0.14.0 Baseline → v0.15.0 M2 Qualified)

| Area | v0.14.0 Baseline | v0.15.0 M2 Qualified Result |
|---|---|---|
| Integrated self-update & rollback | Missing on Linux/macOS | **Q** on all 6 platforms (`UnixUpdateManager` + `GZipStream`/`TarReader` + ELF64/Mach-O 64 validation + `fsync` + atomic swap + tx journal + rollback + DB schema compatibility check + package-manager guard) |
| Service manager lifecycle | Partial on Linux/macOS | **Q** for install/start/stop/restart/status/dup/TMPDIR/crash recovery/uninstall on real `systemd --user` & `launchd`; **P** for real reboot/re-login (inaccessible on ephemeral CI runners) |
| Install & uninstall scripts | Manual on Linux/macOS | **Q** on all 6 platforms (`install.ps1`/`uninstall.ps1` + `install-unix.sh`/`uninstall-unix.sh` tested with spaces/`'`/`&`, symlinks, upgrades, rollback copy, `/usr/bin` refusal, `--purge-data`) |
| Migration v0.14.0 → v0.15.0 | N/A | **Q** natively on `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64` (exact RX/TX/peak/interval preservation via `install-unix.sh`) |
| Unified diagnostics (`doctor [--json]`) | Basic text only | **Q** on all 6 platforms (non-destructive, offline, valid JSON, exit codes 0/1/2) |
| macOS >4 GiB counter continuity | ABI verified; live unverified | **Q** on **`lo0` loopback** (4,362,076,160 B transferred; `netstat` delta 4,377,175,736 B Intel / 4,377,211,148 B Apple Silicon; CLI `4.08 GiB` RX & TX); **P** on physical `en0` |
| Per-application traffic (`apps monitor`) | Windows ETW only | **D** — existing Windows feature; Unix parity explicitly deferred to **v0.16.0** |
| Code signing / WinGet / `Zone.Identifier` | Windows-specific | Preserved on Windows; N/A on Linux/macOS (Gatekeeper/SIP/xattrs strictly respected) |

---

## Detailed Feature Matrix (110 Features)

### A. Network Collection (16)

| # | Feature | win-x64 | win-arm64 | linux-x64 | linux-arm64 | osx-x64 | osx-arm64 | Notes |
|---|---|---|---|---|---|---|---|---|
| A.1 | Continuous background collection (60s) | Q | Q | Q | Q | Q | Q | Real service lifecycle qualified on all 6 targets |
| A.2 | Manual one-shot collection (`collect`) | Q | Q | Q | Q | Q | Q | Cross-platform SQLite writer-lock serialization |
| A.3 | Foreground continuous collection (`monitor`) | Q | Q | Q | Q | Q | Q | Headless & non-service-manager compatible |
| A.4 | Interface detection & selection (`interfaces`, `interface`) | Q | Q | Q | Q | Q | Q | Automatic physical default + user preference |
| A.5 | Physical vs virtual classification | Q | Q | Q | Q | Q | Q | Driver markers (Windows), `IFLA_INFO_KIND` + prefixes (Linux), `ifType` + prefixes (macOS) |
| A.6 | Ethernet & Wi-Fi detection | Q | Q | Q | Q | Q | Q | `sysfs` `wireless`/`phy80211` (Linux); `IFT_IEEE80211`/`IFT_ETHER` (macOS) |
| A.7 | VPN / tunnel exclusion from default totals | Q | Q | Q | Q | Q | Q | WireGuard, Tailscale, OpenVPN, TUN/TAP, `utun*`; simultaneous VPN overlap documented |
| A.8 | Filter / SR-IOV deduplication | Q | Q | Q | Q | P | P | Windows filter suffixes; Linux `IFF_SLAVE`+`IFLA_MASTER` SR-IOV; macOS has no SR-IOV netlink equivalent |
| A.9 | 64-bit RX/TX counters | Q | Q | Q | Q | Q (lo0) / P (en0) | Q (lo0) / P (en0) | macOS `IFMIB_IFDATA` 180B `if_data64`: **4.08 GiB verified live on `lo0`** on both Intel & Apple Silicon; physical `en0` >4 GiB rollover unverified in CI; 1 KiB quantization possible |
| A.10 | Counter reset detection & safe rebaseline | Q | Q | Q | Q | Q | Q | Never emits negative deltas; `counter_reset` gap |
| A.11 | Interface hotplug (appear/disappear) | Q | Q | Q | Q | Q | Q | Graceful per-frame handling; `interface_not_observed` |
| A.12 | Network switching (e.g., Wi-Fi ↔ Ethernet) | Q | Q | Q | Q | Q | Q | Separate rows per physical interface preserved |
| A.13 | Sleep/resume & long interval handling | Q | Q | Q | Q | Q | Q | `>90s` intervals flagged; no fabricated minute distribution |
| A.14 | Unmeasured period & interruption tracking | Q | Q | Q | Q | Q | Q | Explicit `collection_gap` & `collection_sample` rows |
| A.15 | Identity change & unavailable counter rebaseline | Q | Q | Q | Q | Q | Q | `interface_identity_changed` & `counter_unavailable` gaps |
| A.16 | Per-application monitoring (`apps monitor`) | Q | Q | D (v0.16.0) | D (v0.16.0) | D (v0.16.0) | D (v0.16.0) | Existing Windows ETW feature (elevated). Unix parity deferred to **v0.16.0** (not claimed impossible). Explicitly refused on Unix (`UnsupportedPlatform`). `apps top` reads stored DB rows on all platforms |

### B. Collector & Lifecycle (16)

| # | Feature | win-x64 | win-arm64 | linux-x64 | linux-arm64 | osx-x64 | osx-arm64 | Notes |
|---|---|---|---|---|---|---|---|---|
| B.1 | Install background collector (`collector install`) | Q | Q | Q | Q | Q | Q | Task Scheduler (Windows), `systemd --user` (Linux), `launchd` LaunchAgent (macOS) |
| B.2 | Start collector (`collector start`) | Q | Q | Q | Q | Q | Q | macOS re-bootstraps to avoid `ThrottleInterval=15` stall (fixed in `6777127`) |
| B.3 | Stop collector (`collector stop`) | Q | Q | Q | Q | Q | Q | Persists `collector.stop`; Linux invokes `systemctl --user stop` |
| B.4 | Restart collector (`collector restart`) | Q | Q | Q | Q | Q | Q | Qualified natively on all 6 targets (`52791246890`) |
| B.5 | Collector status (`collector status`) | Q | Q | Q | Q | Q | Q | Real service manager state, autostart, stale exec detection, read-only Linux linger |
| B.6 | Autostart at user logon & restart on failure | Q (task) | Q (task) | P (`systemd`) | P (`systemd`) | P (`launchd`) | P (`launchd`) | Config & crash respawn qualified natively; **real OS reboot / user re-login pending** (ephemeral CI runners cannot reboot) |
| B.7 | Disable autostart (`collector stop` / `uninstall`) | Q | Q | Q | Q | Q | Q | Deliberate stop persists across watchdog checks |
| B.8 | Headless/no-GUI operation | Q | Q | Q | Q | Q | Q | Qualified on headless Linux/macOS CI runners |
| B.9 | Pre-login / no-session background operation | N/A | N/A | Q (opt-in doc) | Q (opt-in doc) | N/A (user agent) | N/A (user agent) | Linux CI runner confirmed `linger: enabled`; product never enables linger silently. macOS `LaunchAgent` is `gui/<uid>` session-scoped |
| B.10 | Recovery after unexpected exit (`kill -9`) | Q | Q | Q | Q | Q | Q | Qualified natively: `linux-x64` `5800→5860`, `linux-arm64` `3835→3895`, `osx-x64` `7243→7496`, `osx-arm64` `3465→3726` |
| B.11 | Duplicate instance prevention (`exit 3`) & `TMPDIR` isolation | Q | Q | Q | Q | Q | Q | Qualified natively: `DUP_EXIT=3 TMPDIR_DUP_EXIT=3` on all 4 Unix targets; Windows 23-step lifecycle |
| B.12 | Bounded collector journal (`collector.log`) | Q | Q | Q | Q | Q | Q | 3×256 KiB rotation; Unix lock colocated beside log |
| B.13 | Clean process identity verification | Q | Q | Q | Q | Q | Q | PID + start time + resolved executable path |
| B.14 | Uninstall collector preserving data (`collector uninstall`) | Q | Q | Q | Q | Q | Q | Removes task/unit/plist; preserves SQLite DB & settings |
| B.15 | Portable Windows alias migration (`MigratePortableRegistration`) | Q | Q | N/A | N/A | N/A | N/A | Windows-only WinGet 0.11.1 VBScript migration |
| B.16 | `Zone.Identifier` startup diagnostic | Q | Q | N/A | N/A | N/A | N/A | Windows NTFS Alternate Data Stream mechanism |

### C. Installation & Distribution (13)

| # | Feature | win-x64 | win-arm64 | linux-x64 | linux-arm64 | osx-x64 | osx-arm64 | Notes |
|---|---|---|---|---|---|---|---|---|
| C.1 | Self-contained single-file release archive | Q | Q | Q | Q | Q | Q | `.zip` (Windows), `.tar.gz` (Unix), .NET 10.0.16, SHA-256 |
| C.2 | Per-user installer script (no root/admin) | Q | Q | Q | Q | Q | Q | `install.cmd`/`install.ps1` (Windows); `install-unix.sh` (Unix) |
| C.3 | Portable mode (`--data-dir`) | Q | Q | Q | Q | Q | Q | Isolated DB & settings; refuses `collector install` |
| C.4 | OS & architecture detection | Q | Q | Q | Q | Q | Q | `UpdateChecker`, `install-unix.sh`, ELF64/Mach-O 64 validation |
| C.5 | Native OS directory conventions | Q | Q | Q | Q | Q | Q | `%LOCALAPPDATA%\OctetLedger`, `$XDG_DATA_HOME/OctetLedger`, `~/Library/Application Support/OctetLedger` |
| C.6 | Executable & data permissions | Q | Q | Q | Q | Q | Q | `0755` binary, `0700` staging, `0600` transaction state |
| C.7 | PATH integration / hint | Q | Q | Q | Q | Q | Q | Windows updates User PATH; Unix prints explicit hint without mutating dotfiles |
| C.8 | In-place upgrade over existing install | Q | Q | Q | Q | Q | Q | Includes real `v0.14.0 → v0.15.0` migration on all 4 Unix targets |
| C.9 | Clean uninstaller script | Q | Q | Q | Q | Q | Q | `uninstall.ps1` (Windows); `uninstall-unix.sh` (Unix) |
| C.10 | Optional data removal on uninstall | P | P | Q | Q | Q | Q | Windows preserves data (manual deletion); Unix supports explicit `--purge-data --yes` (tested in isolated `FAKE_HOME`) |
| C.11 | WinGet distribution | Q | Q | N/A | N/A | N/A | N/A | Draft `0.15.0` manifests validated locally (`winget validate`); Homebrew/DEB/RPM planned for **v0.18.0** |
| C.12 | Respects OS security protections | Q | Q | Q | Q | Q | Q | Gatekeeper/SIP/xattrs never disabled or stripped |
| C.13 | `OctetLedger.Core` NuGet package (MIT) | Q | Q | Q | Q | Q | Q | `138,464 bytes`, isolated consumer verified (`schema=7`) |

### D. Integrated Updates (16)

| # | Feature | win-x64 | win-arm64 | linux-x64 | linux-arm64 | osx-x64 | osx-arm64 | Notes |
|---|---|---|---|---|---|---|---|---|
| D.1 | Check latest stable release (`update check`) | Q | Q | Q | Q | Q | Q | GitHub Releases API, approved HTTPS hosts only |
| D.2 | Daily throttled update notice (`summary`/`status`) | Q | Q | Q | Q | Q | Q | 2s timeout, offline-safe |
| D.3 | Update status (`update status`) | Q | Q | Q | Q | Q | Q | Reports updater availability, managed install, rollback, pending/corrupt tx |
| D.4 | Correct package & architecture selection | Q | Q | Q | Q | Q | Q | `win/linux/osx` × `x64/arm64` + ELF64/Mach-O 64 header check |
| D.5 | Bounded HTTPS download (128 MiB cap, timeout) | Q | Q | Q | Q | Q | Q | Shared `UpdateInstaller.DownloadAsync` |
| D.6 | SHA-256 verification | Q | Q | Q | Q | Q | Q | Explicitly notes same-origin SHA-256 is NOT an independent publisher signature |
| D.7 | Safe archive extraction | Q | Q | Q | Q | Q | Q | ZIP guard (Windows); `GZipStream`+`TarReader` (Unix) blocks traversal, symlinks, hardlinks, devices, bombs, duplicates |
| D.8 | Pre-swap binary version probe | Q | Q | Q | Q | Q | Q | Timeout-bounded `<staged> version` probe |
| D.9 | Disk space preflight check | P | P | Q | Q | Q | Q | Unix verifies ≥2× binary + 16 MiB headroom |
| D.10 | Atomic same-filesystem replacement + `fsync` | Q | Q | Q | Q | Q | Q | Windows `File.Replace`; Unix `Flush(true)` + atomic `rename()` + `fsync(dirfd)` (`O_RDONLY=0` arch-neutral) |
| D.11 | Automatic collector stop/restore during update | Q | Q | Q | Q | Q | Q | Restores exact running vs stopped state |
| D.12 | Exclusive update lock & recoverable transaction | P | P | Q | Q | Q | Q | Unix `.octetledger-update.lock` + `.octetledger-update-state.json` + corrupt tx detection + idempotent recovery |
| D.13 | Automatic rollback on post-swap/restart failure | Q | Q | Q | Q | Q | Q | Covered by unit & native integration tests |
| D.14 | Explicit user rollback (`update rollback`) | Q | Q | Q | Q | Q | Q | Qualified natively: real `0.15.99 → 0.15.0` rollback + refusal on `user_version=99` DB (fixed `ArgumentList` bug in `0528b34`) |
| D.15 | External package manager protection | Q (WinGet doc) | Q (WinGet doc) | Q | Q | Q | Q | Refuses Homebrew, Linuxbrew, `/usr/bin`, `/usr/lib`, `/snap`, `/var/lib/flatpak`, `/nix/store`, and read-only dirs |
| D.16 | Data/settings/history preservation across updates | Q | Q | Q | Q | Q | Q | Exact RX/TX verified natively before & after |

### E. CLI Commands & Arguments (23)

| # | Command / Feature | win-x64 | win-arm64 | linux-x64 | linux-arm64 | osx-x64 | osx-arm64 | Notes |
|---|---|---|---|---|---|---|---|---|
| E.1 | `--version` (exit 0, offline, empty `HOME`/`XDG_DATA_HOME`) | Q | Q | Q | Q | Q | Q | Verified via `env -i` on all 4 Unix targets & locally on Windows |
| E.2 | `version [--verbose]` | Q | Q | Q | Q | Q | Q | Includes OS, runtime ID, schema, service manager |
| E.3 | `help [command]` | Q | Q | Q | Q | Q | Q | Platform-accurate wording |
| E.4 | `summary [--all] [--interface\|-i]` | Q | Q | Q | Q | Q | Q | Live OS counters |
| E.5 | `interfaces\|iflist [--all]` | Q | Q | Q | Q | Q | Q | Live OS counters |
| E.6 | `interface [show\|set\|clear]` | Q | Q | Q | Q | Q | Q | Preferred interface management |
| E.7 | `live [--interval] [--interface\|-i]` | Q | Q | Q | Q | Q | Q | Live transfer rates |
| E.8 | `collect` | Q | Q | Q | Q | Q | Q | Single collection pass |
| E.9 | `monitor [--interval] [--quiet] [--background]` | Q | Q | Q | Q | Q | Q | Continuous collection loop |
| E.10 | `total\|today\|hourly\|daily\|weekly\|monthly\|top` | Q | Q | Q | Q | Q | Q | `--json`, `--csv`, `--interface`, `--all` |
| E.11 | `history [--days] [--json]` | Q | Q | Q | Q | Q | Q | Collector-wide timeline & events |
| E.12 | `budget [status\|set\|remove]` | Q | Q | Q | Q | Q | Q | Monthly budget + warnings + projection |
| E.13 | `compare <today\|this-month> <yesterday\|last-month>` | Q | Q | Q | Q | Q | Q | Period comparison + projection |
| E.14 | `status` | Q | Q | Q | Q | Q | Q | Live vs stored status + collector health |
| E.15 | `collector [install\|status\|start\|stop\|restart\|uninstall]` | Q | Q | Q | Q | Q | Q | Full real lifecycle qualified on all 6 targets |
| E.16 | `database\|db [check\|backup\|export\|restore\|import\|retention\|vacuum\|auto-backup]` | Q | Q | Q | Q | Q | Q | Complete usage & implementation |
| E.17 | `update [check\|install\|rollback\|recover\|status\|enable\|disable]` | Q | Q | Q | Q | Q | Q | Full Unix parity qualified natively |
| E.18 | `dashboard [--port] [--no-open]` | Q | Q | Q | Q | Q | Q | Headless Linux guard verified |
| E.19 | `diagnostics [preview\|export <path>]` | Q | Q | Q | Q | Q | Q | Privacy-safe JSON export |
| E.20 | `doctor [--json]` | Q | Q | Q | Q | Q | Q | Non-destructive, offline, exit 0/1/2 |
| E.21 | `apps top [--days] [--count]` | Q | Q | Q | Q | Q | Q | Reads DB table |
| E.22 | `apps monitor [--seconds]` | Q | Q | D (v0.16.0) | D (v0.16.0) | D (v0.16.0) | D (v0.16.0) | Existing Windows ETW feature; Unix parity deferred to v0.16.0 |
| E.23 | `--data-dir <path>` portable override | Q | Q | Q | Q | Q | Q | Global option |

### F. Local Web Dashboard (7)

| # | Feature | win-x64 | win-arm64 | linux-x64 | linux-arm64 | osx-x64 | osx-arm64 | Notes |
|---|---|---|---|---|---|---|---|---|
| F.1 | Read-only loopback HTTP server (`127.0.0.1`) | Q | Q | Q | Q | Q | Q | `GET`/`HEAD` only |
| F.2 | Security headers (CSP, Host, Origin, Sec-Fetch-Site) | Q | Q | Q | Q | Q | Q | Verified in `DashboardSecurityTests` |
| F.3 | Summary cards, 30-day chart (stacked/grouped/trend) | Q | Q | Q | P | Q | Q | Browser tests run on Windows, `linux-x64`, `osx-x64`, `osx-arm64`; `linux-arm64` runner lacked Chromium |
| F.4 | Zero vs missing vs interruption distinction | Q | Q | Q | Q | Q | Q | Includes `interface_identity_changed` & `counter_unavailable` |
| F.5 | Keyboard navigation & ARIA accessibility | Q | Q | Q | P | Q | Q | Same Chromium note on `linux-arm64` |
| F.6 | Daily breakdown, health, observations, gaps, events | Q | Q | Q | Q | Q | Q | Embedded assets, zero external CDNs |
| F.7 | Automatic browser launch | Q | Q | Q | Q | Q | Q | `DISPLAY`/`WAYLAND_DISPLAY` guard on headless Linux |

### G. SQLite & Data (10)

| # | Feature | win-x64 | win-arm64 | linux-x64 | linux-arm64 | osx-x64 | osx-arm64 | Notes |
|---|---|---|---|---|---|---|---|---|
| G.1 | SQLite schema v7 (`OLDG`, `user_version = 7`, `WITHOUT ROWID`) | Q | Q | Q | Q | Q | Q | Preserved unchanged |
| G.2 | Contiguous measured zero-byte span compression | Q | Q | Q | Q | Q | Q | Never merges gaps |
| G.3 | Transactional backed-up migration (v1–v6 → v7) | Q | Q | Q | Q | Q | Q | `.pre-v<X>-to-v7.bak` + exact aggregate check |
| G.4 | Integrity check (`db check`) | Q | Q | Q | Q | Q | Q | Schema + `PRAGMA integrity_check` |
| G.5 | Consistent online backup (`db backup`/`export`) | Q | Q | Q | Q | Q | Q | WAL-safe SQLite backup |
| G.6 | Atomic validated restore (`db restore`/`import`) | Q | Q | Q | Q | Q | Q | Saves previous DB; POSIX `flock` + `BEGIN EXCLUSIVE; ROLLBACK;` probe |
| G.7 | Automatic daily backups (7 retained) | Q | Q | Q | Q | Q | Q | `db auto-backup` |
| G.8 | Raw retention & daily archiving (`db retention`) | Q | Q | Q | Q | Q | Q | Local-calendar daily rows |
| G.9 | Explicit compaction (`db vacuum`) | Q | Q | Q | Q | Q | Q | Never executed automatically |
| G.10 | Concurrent reads & writes (WAL) | Q | Q | Q | Q | Q | Q | Cross-process write serialization |

### H. Configuration & Diagnostics (4)

| # | Feature | win-x64 | win-arm64 | linux-x64 | linux-arm64 | osx-x64 | osx-arm64 | Notes |
|---|---|---|---|---|---|---|---|---|
| H.1 | Atomic, serialized `settings.json` updates | Q | Q | Q | Q | Q | Q | Unix lock colocated beside `settings.json` |
| H.2 | Malformed settings error protection | Q | Q | Q | Q | Q | Q | Never silently overwrites invalid JSON |
| H.3 | Privacy-safe diagnostic export (`diagnostics preview\|export`) | Q | Q | Q | Q | Q | Q | No raw traffic, IDs, paths, or exception text |
| H.4 | Unified installation diagnostics (`doctor [--json]`) | Q | Q | Q | Q | Q | Q | Non-destructive, offline, exit 0/1/2 |

### I. `OctetLedger.Core` Public APIs & Octelyo Compatibility (5)

| # | Feature | win-x64 | win-arm64 | linux-x64 | linux-arm64 | osx-x64 | osx-arm64 | Notes |
|---|---|---|---|---|---|---|---|---|
| I.1 | All v0.14.0 `TrafficStore` & `TrafficStoreQueries` APIs | Q | Q | Q | Q | Q | Q | 100% preserved |
| I.2 | Cross-platform provider & classification contracts | Q | Q | Q | Q | Q | Q | `INetworkInterfaceProvider`, `NetworkInterfaceClassifier`, `CounterDeltaCalculator` |
| I.3 | Additive `CollectorServiceManagerInfo` inspection API | Q | Q | Q | Q | Q | Q | Non-breaking addition on `CollectorTaskManager` |
| I.4 | Self-updater isolated in `OctetLedger.Cli` | Q | Q | Q | Q | Q | Q | Zero distribution bloat in Core/Octelyo |
| I.5 | MIT license & GPL-3.0 downstream compatibility | Q | Q | Q | Q | Q | Q | Copyright `2026–2027 Roman Cuisset` |

---

## Remaining Exceptions and Documented Limitations

1. **Per-application traffic capture (`apps monitor`)**: See the v0.16.0 matrix above for observed protocol coverage, permissions, and limitations. The v0.15.0 baseline supports ETW capture on Windows.
2. **Real OS reboot and user re-login (Linux `systemd --user` & macOS `launchd`)**: Ephemeral GitHub-hosted runners cannot execute real reboots or interactive logout/login cycles. Unit/plist registration, autostart enablement, `restart`, `stop`, `start`, duplicate exit `3`, `TMPDIR` isolation, and `kill -9` crash recovery **were** qualified natively.
3. **macOS physical `en0` >4 GiB rollover**: **4.08 GiB live continuity was qualified on `lo0` loopback** on both macOS 15 Intel and Apple Silicon (`netstat -ibn -I lo0` exact delta match). Physical `en0` rollover remains unverified in CI (~111 MiB transferred); 1 KiB quantization may apply depending on OS policy.
4. **Power-loss durability vs atomic rename**: `Flush(flushToDisk: true)` and POSIX `fsync(dirfd)` harden transaction journals and replacements, but true power-cut testing on physical hardware was not performed.
5. **POSIX SQLite restore locking**: Rejects active SQLite transactions and `flock` locks, but POSIX cannot block `rename()` against an idle third-party connection without an active transaction.
6. **Unsigned binaries & same-origin SHA-256**: Release binaries are currently unsigned. SHA-256 checksums fetched from the same GitHub Release origin protect against corruption/truncation, not independent publisher signing.
7. **External package managers**: WinGet on Windows (`0.15.0` draft manifests validated locally); Homebrew/DEB/RPM planned for **v0.18.0**.

---

## Maintenance Process

When proposing or implementing any future feature:

1. Add or update its row in this matrix before closing the PR/mission.
2. Verify behavior on Windows, Linux, and macOS (both x64 and ARM64) or document a concrete technical reason for `P` / `D` / `N/A`.
3. Update status to `Q` only with recorded native qualification evidence (never from simulation or cross-compilation alone).
