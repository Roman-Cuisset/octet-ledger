# OctetLedger Functional Parity Matrix

## Purpose and Permanent Rule

This document is the permanent reference for **OctetLedger** functional parity across all six officially supported native targets:

- **Windows x64** (`win-x64`) and **Windows ARM64** (`win-arm64`) — reference baseline.
- **Linux x64** (`linux-x64`) and **Linux ARM64** (`linux-arm64`).
- **macOS Intel** (`osx-x64`) and **macOS Apple Silicon** (`osx-arm64`).

> **Permanent project rule**: Every new feature must be designed for Windows, Linux, and macOS from inception. Windows features are never removed to simulate parity. Any platform restriction must be technically demonstrated, documented explicitly, and handled safely without fabricating results.

### Status Legend

| Code | Meaning |
|---|---|
| **Q** | Available and natively qualified (v0.14.0 run `52512997092` or earlier verified native evidence) |
| **M1** | Implemented in v0.15.0 M1; pending native qualification in v0.15.0 M2 |
| **P** | Partially available (see notes column for exact limitation) |
| **M** | Missing (no implementation yet; target version noted if planned) |
| **N/A** | Not applicable for a demonstrated technical/OS reason |

---

## Executive Summary (v0.14.0 Baseline vs v0.15.0 M1 Target)

| Area | v0.14.0 Baseline Gaps (Linux / macOS) | v0.15.0 M1 Resolution |
|---|---|---|
| Integrated self-update & rollback | Missing (`PlatformNotSupportedException`) | Implemented (`UnixUpdateManager` + `GZipStream`/`TarReader` + ELF/Mach-O validation + atomic swap + tx journal + rollback + package-manager guard) |
| Service manager lifecycle | Partial (no real state query, no `restart`, no linger read-only check, no `SuccessExitStatus=3`, no `ProcessType=Background`/`ThrottleInterval`, `TMPDIR` lock risk) | Hardened `systemd --user` & `launchd` integration, real status inspection, `collector restart`, data-directory-scoped lock, explicit startup failure reporting |
| Install & uninstall scripts | Manual `tar`/`cp`/`rm` only | Added `scripts/install-unix.sh` and `scripts/uninstall-unix.sh` bundled in `.tar.gz` archives |
| Unified diagnostics | `doctor` lacked `--json`, OS/arch/provider/schema/updater/linger/limitations, and created missing data dir | Upgraded `doctor [--json]`, non-destructive by default, full cross-platform report |
| CLI help & dashboard polish | Help text hardcoded `"Windows"`; `xdg-open` attempted on headless Linux; missing v0.14.0 gap labels in `dashboard.js` | Platform-accurate help text, headless display guard, aligned gap labels, `db` usage text updated |
| Per-application traffic (`apps monitor`) | Windows ETW only (planned v0.16.0) | Explicitly guarded on Unix (`UnsupportedPlatform`), documented as v0.16.0 scope |
| Code signing / WinGet / Zone.Identifier | OS-specific Windows mechanisms | Preserved on Windows; N/A on Linux/macOS (Gatekeeper/SIP/xattrs strictly respected) |

---

## Detailed Feature Matrix

### A. Network Collection

| # | Feature | win-x64 | win-arm64 | linux-x64 | linux-arm64 | osx-x64 | osx-arm64 | Notes / v0.15.0 Status |
|---|---|---|---|---|---|---|---|---|
| A.1 | Continuous background collection (60s) | Q | Q | Q | Q | Q | Q | Native providers; Unix service integration hardened in M1 |
| A.2 | Manual one-shot collection (`collect`) | Q | Q | Q | Q | Q | Q | Cross-platform SQLite writer-lock serialization |
| A.3 | Foreground continuous collection (`monitor`) | Q | Q | Q | Q | Q | Q | Works on headless servers and without service manager |
| A.4 | Interface detection & selection (`interfaces`, `interface`) | Q | Q | Q | Q | Q | Q | Automatic physical default + user preference (`--interface` / saved ID) |
| A.5 | Physical vs virtual classification | Q | Q | Q | Q | Q | Q | Driver markers (Windows), `IFLA_INFO_KIND` + prefixes (Linux), `ifType` + prefixes (macOS) |
| A.6 | Ethernet & Wi-Fi detection | Q | Q | Q | Q | Q | Q | `sysfs` `wireless`/`phy80211` on Linux; `IFT_IEEE80211`/`IFT_ETHER` on macOS |
| A.7 | VPN / tunnel exclusion from default totals | Q | Q | Q | Q | Q | Q | WireGuard, Tailscale, OpenVPN, TUN/TAP, `utun*`; simultaneous VPN overlap remains documented |
| A.8 | Filter / SR-IOV deduplication | Q | Q | Q | Q | P | P | Windows filter suffixes; Linux `IFF_SLAVE`+`IFLA_MASTER` SR-IOV in `ApplyBoundaryPolicy`/`SelectPrimary`; macOS has no SR-IOV netlink equivalent |
| A.9 | 64-bit RX/TX counters | Q | Q | Q | Q | P | P | Exact on Windows/Linux (`IFLA_STATS64`); macOS `IFMIB_IFDATA` 180-byte `if_data64` ABI verified natively, live >4 GiB rollover unverified in CI, OS 1 KiB quantization possible |
| A.10 | Counter reset detection & safe rebaseline | Q | Q | Q | Q | Q | Q | Never emits negative deltas; records `counter_reset` gap |
| A.11 | Interface hotplug (appear/disappear) | Q | Q | Q | Q | Q | Q | Handled gracefully per frame; `interface_not_observed` gap |
| A.12 | Network switching (e.g., Wi-Fi ↔ Ethernet) | Q | Q | Q | Q | Q | Q | Separate rows per physical interface preserved |
| A.13 | Sleep/resume & long interval handling | Q | Q | Q | Q | Q | Q | `>90s` intervals flagged; no fabricated minute distribution |
| A.14 | Unmeasured period & interruption tracking | Q | Q | Q | Q | Q | Q | Explicit `collection_gap` and `collection_sample` rows |
| A.15 | Identity change & unavailable counter rebaseline | Q | Q | Q | Q | Q | Q | v0.14.0 `interface_identity_changed` and `counter_unavailable` gaps |
| A.16 | Per-application monitoring (`apps monitor` / `apps top`) | Q | Q | M | M | M | M | `apps monitor` uses Windows kernel ETW (elevated). Explicitly refused on Linux/macOS (`UnsupportedPlatform`). Cross-platform attribution is **v0.16.0** scope; `apps top` reads stored DB rows on all platforms |

### B. Collector & Lifecycle

| # | Feature | win-x64 | win-arm64 | linux-x64 | linux-arm64 | osx-x64 | osx-arm64 | Notes / v0.15.0 Status |
|---|---|---|---|---|---|---|---|---|
| B.1 | Install background collector (`collector install`) | Q | Q | M1 | M1 | M1 | M1 | Task Scheduler + native Win32 launcher (Windows); `systemd --user` (Linux); `launchd` LaunchAgent (macOS). M1 checks startup failure and refreshes unit/plist |
| B.2 | Start collector (`collector start`) | Q | Q | M1 | M1 | M1 | M1 | Clears deliberate `collector.stop` flag; reports startup failure explicitly on Unix |
| B.3 | Stop collector (`collector stop`) | Q | Q | M1 | M1 | M1 | M1 | Persists `collector.stop`; Linux also invokes `systemctl --user stop` to avoid spurious failed state |
| B.4 | Restart collector (`collector restart`) | M1 | M1 | M1 | M1 | M1 | M1 | New cross-platform command added in v0.15.0 M1 |
| B.5 | Collector status (`collector status`) | Q | Q | M1 | M1 | M1 | M1 | M1 adds real service manager state (`is-enabled`/`is-active`, `launchctl print`), stale exec detection, read-only Linux linger reporting |
| B.6 | Autostart at user logon & restart on failure | Q | Q | M1 | M1 | M1 | M1 | Windows LogonTrigger + 1-min watchdog; Linux `WantedBy=default.target` + `Restart=on-failure` + `SuccessExitStatus=3`; macOS `RunAtLoad` + `KeepAlive.SuccessfulExit=false` + `ThrottleInterval=15`. Real reboot/re-login verification scheduled for M2 |
| B.7 | Disable autostart (`collector stop` / `uninstall`) | Q | Q | M1 | M1 | M1 | M1 | Deliberate stop persists across watchdog checks & logon |
| B.8 | Headless/no-GUI operation | Q | Q | M1 | M1 | M1 | M1 | Linux `systemd --user` works headless; non-systemd distros get explicit manual/cron guidance; linger never enabled silently |
| B.9 | Pre-login / no-session background operation | N/A | N/A | M1 (opt-in doc) | M1 (opt-in doc) | N/A (user agent) | N/A (user agent) | Linux supports `loginctl enable-linger "$USER"` (explicit user action only; never enabled silently). macOS LaunchAgent runs in `gui/<uid>` login session; LaunchDaemon requires root and is out of scope for non-root per-user installs |
| B.10 | Recovery after unexpected exit | Q | Q | M1 | M1 | M1 | M1 | Windows watchdog (1 min); Linux `RestartSec=15`; macOS `ThrottleInterval=15` |
| B.11 | Duplicate instance prevention | Q | Q | M1 | M1 | M1 | M1 | Windows `Local\` lock; Unix `flock` moved into `DataDirectory/collector.lock` in M1 (immune to `TMPDIR` mismatch between shell and daemon) |
| B.12 | Bounded collector journal (`collector.log`) | Q | Q | M1 | M1 | M1 | M1 | 3×256 KiB bounded rotation; Unix lock colocated beside log |
| B.13 | Clean process identity verification | Q | Q | Q | Q | Q | Q | PID + start time + resolved executable path |
| B.14 | Uninstall collector preserving data (`collector uninstall`) | Q | Q | M1 | M1 | M1 | M1 | Removes task/unit/plist; preserves SQLite DB and settings |
| B.15 | Portable Windows alias migration (`MigratePortableRegistration`) | Q | Q | N/A | N/A | N/A | N/A | Windows-only WinGet 0.11.1 VBScript migration |
| B.16 | `Zone.Identifier` startup diagnostic | Q | Q | N/A | N/A | N/A | N/A | Windows NTFS Alternate Data Stream mechanism |

### C. Installation & Distribution

| # | Feature | win-x64 | win-arm64 | linux-x64 | linux-arm64 | osx-x64 | osx-arm64 | Notes / v0.15.0 Status |
|---|---|---|---|---|---|---|---|---|
| C.1 | Self-contained single-file release archive | Q | Q | Q | Q | Q | Q | `.zip` (Windows), `.tar.gz` (Linux/macOS), .NET 10.0.16, SHA-256 |
| C.2 | Per-user installer script (no root/admin) | Q | Q | M1 | M1 | M1 | M1 | `install.cmd`/`install.ps1` (Windows); `install-unix.sh` bundled in `.tar.gz` (Linux/macOS) |
| C.3 | Portable mode (`--data-dir`) | Q | Q | Q | Q | Q | Q | Isolated DB & settings; refuses `collector install` cleanly |
| C.4 | OS & architecture detection | Q | Q | M1 | M1 | M1 | M1 | `UpdateChecker`, `install-unix.sh`, ELF/Mach-O header validation |
| C.5 | Native OS directory conventions | Q | Q | Q | Q | Q | Q | Windows `%LOCALAPPDATA%\OctetLedger`; Linux `$XDG_DATA_HOME/OctetLedger` (fallback `~/.local/share/OctetLedger`); macOS `~/Library/Application Support/OctetLedger` |
| C.6 | Executable & data permissions | Q | Q | M1 | M1 | M1 | M1 | `0755` executable, `0700` temp staging, private `0600` transaction state |
| C.7 | PATH integration / hint | Q | Q | M1 | M1 | M1 | M1 | Windows installer updates User PATH; `install-unix.sh` prints explicit shell PATH hint without silently editing dotfiles |
| C.8 | In-place upgrade over existing install | Q | Q | M1 | M1 | M1 | M1 | Stops collector, preserves rollback binary, verifies new binary, restores collector & data |
| C.9 | Clean uninstaller script | Q | Q | M1 | M1 | M1 | M1 | `uninstall.cmd`/`uninstall.ps1` (Windows); `uninstall-unix.sh` (Linux/macOS) |
| C.10 | Optional data removal on uninstall | P | P | M1 | M1 | M1 | M1 | Windows preserves data (manual deletion); `uninstall-unix.sh` preserves data by default and supports explicit `--purge-data` |
| C.11 | WinGet distribution | Q | Q | N/A | N/A | N/A | N/A | Windows package manager (`RomanCuisset.OctetLedger`); Homebrew/DEB/RPM planned for **v0.18.0** |
| C.12 | Respects OS security protections (no disabling) | Q | Q | Q | Q | M1 | M1 | Never disables Gatekeeper/SIP or strips macOS `com.apple.quarantine` xattrs; unsigned binaries documented |
| C.13 | `OctetLedger.Core` NuGet package (MIT) | Q | Q | Q | Q | Q | Q | Platform-agnostic net10.0 package; sole dependency `Microsoft.Data.Sqlite` |

### D. Integrated Updates

| # | Feature | win-x64 | win-arm64 | linux-x64 | linux-arm64 | osx-x64 | osx-arm64 | Notes / v0.15.0 Status |
|---|---|---|---|---|---|---|---|---|
| D.1 | Check latest stable release (`update check`) | Q | Q | Q | Q | Q | Q | GitHub Releases API, approved HTTPS hosts only |
| D.2 | Daily throttled update notice (`summary`/`status`) | Q | Q | Q | Q | Q | Q | 2s timeout, offline-safe, `update enable`/`disable` |
| D.3 | Update status (`update status`) | Q | Q | M1 | M1 | M1 | M1 | M1 adds updater availability, managed-install detection, rollback availability, interrupted tx status |
| D.4 | Correct package & architecture selection | Q | Q | Q | Q | Q | Q | `win/linux/osx` × `x64/arm64`; ELF/Mach-O header check added on Unix |
| D.5 | Bounded HTTPS download (128 MiB limit, timeout) | Q | Q | M1 | M1 | M1 | M1 | Shared `UpdateInstaller.DownloadAsync` |
| D.6 | SHA-256 verification | Q | Q | M1 | M1 | M1 | M1 | Explicitly notes same-origin SHA-256 is NOT an independent cryptographic publisher signature |
| D.7 | Safe archive extraction | Q | Q | M1 | M1 | M1 | M1 | Windows ZIP traversal guard; Unix `GZipStream`+`TarReader` rejects traversal, symlinks, hardlinks, devices, bombs, duplicates |
| D.8 | Pre-swap binary version probe | Q | Q | M1 | M1 | M1 | M1 | Runs `<staged> version` with timeout; kills hung process |
| D.9 | Disk space preflight check | P | P | M1 | M1 | M1 | M1 | Unix verifies ≥2× binary + 16 MiB headroom on install filesystem |
| D.10 | Atomic same-filesystem replacement | Q | Q | M1 | M1 | M1 | M1 | Windows `File.Replace`; Unix sibling staging + atomic POSIX `rename()` |
| D.11 | Automatic collector stop/restore during update | Q | Q | M1 | M1 | M1 | M1 | Restores previous running vs stopped state; never installs collector if it wasn't installed |
| D.12 | Exclusive update lock & crash-recoverable transaction | P | P | M1 | M1 | M1 | M1 | Windows installer uses GUID temp files + `WaitForProcessId`; Unix adds `.octetledger-update.lock` + atomic JSON transaction journal + recovery |
| D.13 | Automatic rollback on post-swap failure | Q | Q | M1 | M1 | M1 | M1 | Restores previous executable and collector state |
| D.14 | Explicit user rollback (`update rollback`) | Q | Q | M1 | M1 | M1 | M1 | Checks `<rollback> db check <db>` before downgrade; refuses incompatible schema without touching DB |
| D.15 | External package manager protection | Q (WinGet doc) | Q (WinGet doc) | M1 | M1 | M1 | M1 | Unix refuses in-place overwrite under Homebrew, Linuxbrew, `/usr/bin`, `/usr/lib`, `/snap`, `/var/lib/flatpak`, `/nix/store`, or non-writable directories |
| D.16 | Data/settings/history preservation across updates | Q | Q | M1 | M1 | M1 | M1 | Never touches SQLite DBs, backups, archives, settings, or logs |

### E. CLI Commands & Arguments

| # | Command / Feature | win-x64 | win-arm64 | linux-x64 | linux-arm64 | osx-x64 | osx-arm64 | Notes / v0.15.0 Status |
|---|---|---|---|---|---|---|---|---|
| E.1 | `--version` (exit 0, offline, no DB/settings) | Q | Q | Q | Q | Q | Q | WinGet & automation contract preserved |
| E.2 | `version [--verbose]` | Q | Q | M1 | M1 | M1 | M1 | M1 adds OS, runtime ID, and service manager |
| E.3 | `help [command]` | Q | Q | M1 | M1 | M1 | M1 | M1 removes stale Windows-only wording |
| E.4 | `summary [--all] [--interface\|-i]` | Q | Q | Q | Q | Q | Q | Live OS counters |
| E.5 | `interfaces\|iflist [--all]` | Q | Q | Q | Q | Q | Q | Live OS counters |
| E.6 | `interface [show\|set\|clear]` | Q | Q | Q | Q | Q | Q | Preferred interface management |
| E.7 | `live [--interval] [--interface\|-i]` | Q | Q | Q | Q | Q | Q | Live transfer rates |
| E.8 | `collect` | Q | Q | Q | Q | Q | Q | Single collection pass |
| E.9 | `monitor [--interval] [--quiet] [--background]` | Q | Q | Q | Q | Q | Q | Continuous collection loop |
| E.10 | `total\|today\|hourly\|daily\|weekly\|monthly\|top` | Q | Q | Q | Q | Q | Q | `--json`, `--csv`, `--interface`, `--all`, period counts |
| E.11 | `history [--days] [--json]` | Q | Q | Q | Q | Q | Q | Collector-wide timeline & events |
| E.12 | `budget [status\|set\|remove]` | Q | Q | Q | Q | Q | Q | Monthly budget + warnings + projection |
| E.13 | `compare <today\|this-month> <yesterday\|last-month>` | Q | Q | Q | Q | Q | Q | Period comparison + projection |
| E.14 | `status` | Q | Q | Q | Q | Q | Q | Live vs stored status + collector health |
| E.15 | `collector [install\|status\|start\|stop\|restart\|uninstall]` | M1 | M1 | M1 | M1 | M1 | M1 | `restart` added in M1; internal `log`/`ensure` preserved |
| E.16 | `database\|db [check\|backup\|export\|restore\|import\|retention\|vacuum\|auto-backup]` | Q | Q | Q | Q | Q | Q | Usage string updated in M1 |
| E.17 | `update [check\|install\|rollback\|status\|enable\|disable]` | Q | Q | M1 | M1 | M1 | M1 | Full Unix parity in M1 |
| E.18 | `dashboard [--port] [--no-open]` | Q | Q | M1 | M1 | Q | Q | Headless Linux display check added in M1 |
| E.19 | `diagnostics [preview\|export <path>]` | Q | Q | M1 | M1 | M1 | M1 | Unix `IsLocalExportPath` hardened in M1 |
| E.20 | `doctor [--json]` | M1 | M1 | M1 | M1 | M1 | M1 | Unified non-destructive diagnostics + `--json` added in M1 |
| E.21 | `apps top [--days] [--count]` | Q | Q | Q | Q | Q | Q | Reads DB table (empty unless captured) |
| E.22 | `apps monitor [--seconds]` | Q | Q | N/A (v0.16.0) | N/A (v0.16.0) | N/A (v0.16.0) | N/A (v0.16.0) | Windows ETW only; guarded cleanly on Unix |
| E.23 | `--data-dir <path>` portable override | Q | Q | Q | Q | Q | Q | Global option across commands |

### F. Local Web Dashboard

| # | Feature | win-x64 | win-arm64 | linux-x64 | linux-arm64 | osx-x64 | osx-arm64 | Notes / v0.15.0 Status |
|---|---|---|---|---|---|---|---|---|
| F.1 | Read-only loopback HTTP server (`127.0.0.1`) | Q | Q | Q | Q | Q | Q | `GET`/`HEAD` only |
| F.2 | Security headers (CSP, Host, Origin, Sec-Fetch-Site, X-Frame-Options, nosniff) | Q | Q | Q | Q | Q | Q | Verified in `DashboardSecurityTests` |
| F.3 | Summary cards, 30-day chart (stacked/grouped/trend) | Q | Q | Q | Q | Q | Q | Browser tests run on Windows + Linux/macOS when Chromium present |
| F.4 | Zero vs missing vs interruption distinction | Q | Q | Q | Q | Q | Q | M1 adds `interface_identity_changed` & `counter_unavailable` labels in `dashboard.js` |
| F.5 | Keyboard navigation & ARIA accessibility | Q | Q | Q | Q | Q | Q | Arrow/Home/End/Escape support |
| F.6 | Daily breakdown, health, observations, gaps, events | Q | Q | Q | Q | Q | Q | Embedded assets, zero external CDNs |
| F.7 | Automatic browser launch | Q | Q | M1 | M1 | Q | Q | `UseShellExecute` (Windows), `open` (macOS), `xdg-open` only when `DISPLAY`/`WAYLAND_DISPLAY` present (Linux) |

### G. SQLite & Data

| # | Feature | win-x64 | win-arm64 | linux-x64 | linux-arm64 | osx-x64 | osx-arm64 | Notes / v0.15.0 Status |
|---|---|---|---|---|---|---|---|---|
| G.1 | SQLite schema v7 (`OLDG`, `user_version = 7`, `WITHOUT ROWID`) | Q | Q | Q | Q | Q | Q | Preserved unchanged in v0.15.0 |
| G.2 | Contiguous measured zero-byte span compression | Q | Q | Q | Q | Q | Q | `traffic_zero_span`, never merges gaps |
| G.3 | Transactional backed-up migration (v1–v6 → v7) | Q | Q | Q | Q | Q | Q | `.pre-v<X>-to-v7.bak` + exact aggregate check |
| G.4 | Integrity check (`db check`) | Q | Q | Q | Q | Q | Q | Schema + `PRAGMA integrity_check` |
| G.5 | Consistent online backup (`db backup`/`export`) | Q | Q | Q | Q | Q | Q | WAL-safe SQLite backup |
| G.6 | Atomic validated restore (`db restore`/`import`) | Q | Q | Q | Q | Q | Q | Saves previous DB; POSIX `flock` + `BEGIN EXCLUSIVE; ROLLBACK;` probe |
| G.7 | Automatic daily backups (7 retained) | Q | Q | Q | Q | Q | Q | `db auto-backup [status\|enable\|disable]` |
| G.8 | Raw retention & daily archiving (`db retention`) | Q | Q | Q | Q | Q | Q | Local-calendar daily rows; zero-span splitting |
| G.9 | Explicit compaction (`db vacuum`) | Q | Q | Q | Q | Q | Q | Never executed automatically |
| G.10 | Concurrent reads & writes (WAL) | Q | Q | Q | Q | Q | Q | Cross-process write serialization |

### H. Configuration & Diagnostics

| # | Feature | win-x64 | win-arm64 | linux-x64 | linux-arm64 | osx-x64 | osx-arm64 | Notes / v0.15.0 Status |
|---|---|---|---|---|---|---|---|---|
| H.1 | Atomic, serialized `settings.json` updates | Q | Q | M1 | M1 | M1 | M1 | Unix lock moved beside `settings.json` in M1 (immune to `TMPDIR` mismatch) |
| H.2 | Malformed settings error protection | Q | Q | Q | Q | Q | Q | Never silently overwrites invalid JSON |
| H.3 | Privacy-safe diagnostic export (`diagnostics preview\|export`) | Q | Q | M1 | M1 | M1 | M1 | No raw traffic, IDs, paths, or exception text; Unix `IsLocalExportPath` hardened |
| H.4 | Unified installation diagnostics (`doctor [--json]`) | M1 | M1 | M1 | M1 | M1 | M1 | Non-destructive, offline, covers version/OS/arch/provider/service/autostart/linger/config/paths/perms/schema/storage/updater/limitations |

### I. `OctetLedger.Core` Public APIs & Octelyo Compatibility

| # | Feature | win-x64 | win-arm64 | linux-x64 | linux-arm64 | osx-x64 | osx-arm64 | Notes / v0.15.0 Status |
|---|---|---|---|---|---|---|---|---|
| I.1 | All v0.14.0 `TrafficStore` & `TrafficStoreQueries` APIs | Q | Q | Q | Q | Q | Q | 100% preserved; zero breaking changes |
| I.2 | Cross-platform provider & classification contracts | Q | Q | Q | Q | Q | Q | `INetworkInterfaceProvider`, `NetworkInterfaceClassifier`, `CounterDeltaCalculator` |
| I.3 | Additive `CollectorServiceManagerInfo` inspection API | M1 | M1 | M1 | M1 | M1 | M1 | Non-breaking addition on `CollectorTaskManager` |
| I.4 | Self-updater isolated in `OctetLedger.Cli` | Q | Q | M1 | M1 | M1 | M1 | Does not impose distribution assumptions on Octelyo |
| I.5 | MIT license & GPL-3.0 downstream compatibility | Q | Q | Q | Q | Q | Q | Copyright 2026–2027 Roman Cuisset; zero GPL code in Core |

---

## Remaining Documented Differences (Non-Blocking)

1. **Per-application traffic capture (`apps monitor`)**: Windows ETW only until **v0.16.0**. Linux (eBPF/netfilter) and macOS (Network Extension/nettop) require dedicated design, permissions, and entitlements.
2. **Pre-login collection**: Windows Task Scheduler uses `LogonTrigger` (`InteractiveToken`). Linux supports optional `loginctl enable-linger "$USER"` (documented, never enabled silently). macOS `LaunchAgent` operates within the user's `gui/<uid>` session.
3. **macOS live >4 GiB counter rollover & 1 KiB quantization**: ABI (`if_data64`, 180 bytes) verified natively on Intel and Apple Silicon, and 64-bit parsing >1 TiB verified in unit tests; live >4 GiB transfer remains unverified in CI runners.
4. **POSIX SQLite restore locking**: Rejects active SQLite transactions and `flock` locks, but POSIX cannot block `rename()` against an idle third-party connection without an active transaction.
5. **External package managers**: WinGet on Windows; Homebrew/DEB/RPM evaluation planned for **v0.18.0**. Self-updater explicitly protects externally managed installs from being overwritten.
6. **Code signing**: Release binaries are currently unsigned. SHA-256 checksums fetched from the same GitHub Release protect against corruption/truncation, not independent publisher signing.

---

## Maintenance Process

When proposing or implementing any future feature:

1. Add or update its row in this matrix before closing the PR/mission.
2. Verify behavior on Windows, Linux, and macOS (both x64 and ARM64) or document a concrete technical reason for `N/A` / `P`.
3. Update status from `M1` → `Q` only with recorded native qualification evidence (never from simulation or cross-compilation alone).
