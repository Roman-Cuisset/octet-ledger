# OctetLedger v0.15.0 Architecture — Native Platform Integration and Full Functional Parity

> **Status**: Natively qualified on all six targets on branch `qualification/0.15.0` (commit `ffbc56e`, GitHub Actions run [`52791246890`](https://github.com/Roman-Cuisset/octet-ledger/actions/runs/52791246890)). **Not yet tagged or published.**

## 1. Objectives

Version `0.15.0` brings **functional parity** across Windows, Linux, and macOS (all six targets: `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`) while preserving:

- All `v0.14.0` capabilities and **SQLite schema v7** (`application_id = OLDG`, `user_version = 7`).
- All public `OctetLedger.Core` APIs and downstream compatibility with **Octelyo** (GPL-3.0).
- Windows Task Scheduler, native Win32 launcher, WinGet compatibility, `Zone.Identifier` diagnostics, and `update install` / `rollback`.
- MIT license and copyright notices (`2026–2027 Roman Cuisset`).

The permanent feature-by-feature parity reference lives in [docs/FUNCTIONAL_PARITY.md](FUNCTIONAL_PARITY.md).

## 2. Linux Native Integration (`systemd --user`)

Implemented in `src/OctetLedger.Core/CollectorTaskManager.cs`:

- **Unit file**: `$XDG_CONFIG_HOME/systemd/user/octetledger-collector.service` (defaults to `~/.config/systemd/user/octetledger-collector.service`).
- **Argument and specifier escaping**: `QuoteSystemdArgument` escapes `%` as `%%`, backslashes, quotes, and `$`, and quotes paths containing whitespace or special characters.
- **Duplicate-instance exit code**: `SuccessExitStatus=3` prevents `Restart=on-failure` loops when `monitor --background` exits with code `3` because another collector already holds the data-directory lock.
- **Headless observability**: `SyslogIdentifier=octetledger-collector` enables structured inspection via `journalctl --user -u octetledger-collector.service`.
- **Clean stop and update**: `StopCore` persists `collector.stop` and invokes `systemctl --user stop` when available to prevent spurious failed states. `InstallUnix` writes unit files atomically (`tmp` + `rename`), runs `daemon-reload`, `enable --now`, and `restart` when replacing an existing unit.
- **Real state inspection**: `GetServiceManagerInfo()` queries `systemctl --user is-enabled`, `is-active`, parses `ExecStart=` to detect stale/moved executable paths, and performs a **read-only** `loginctl show-user <user> -p Linger --value` check.
- **Linger safety**: OctetLedger **never enables `systemd` linger silently**. When linger is disabled, diagnostics explain that the user may explicitly run `loginctl enable-linger "$USER"` for headless operation outside login sessions.
- **Non-systemd distributions**: Clearly detected and reported with guidance to use `octetledger monitor` or the distro's user service manager.

## 3. macOS Native Integration (`launchd`)

Implemented in `src/OctetLedger.Core/CollectorTaskManager.cs`:

- **LaunchAgent plist**: `~/Library/LaunchAgents/io.github.romancuisset.octetledger.collector.plist` under domain `gui/<uid>`.
- **Scheduling attributes**:
  - `ProcessType = Background` (low-overhead scheduling).
  - `RunAtLoad = true`.
  - `KeepAlive.SuccessfulExit = false`.
  - `ThrottleInterval = 15` (matches Linux `RestartSec=15`).
  - `ExitTimeOut = 20`.
  - XML-escaped executable and error log paths (`SecurityElement.Escape`).
- **Security compliance**: Never disables Gatekeeper or SIP, never strips `com.apple.quarantine` or extended attributes, and requires no paid code-signing certificate.
- **Session scope**: Explicitly distinguishes user-session `LaunchAgent` (`gui/<uid>`) from pre-login root `LaunchDaemon` (out of scope for non-root per-user installs).
- **Real state inspection**: Queries `launchctl print gui/<uid>/<label>` and parses `ProgramArguments[0]` to detect stale executable paths.

## 4. Data-Directory-Scoped Unix Locking

Previously, Unix lock files for the collector instance, control lock, settings updates, and bounded collector journal were placed under `Path.GetTempPath()`. On Linux and macOS, `TMPDIR` can differ between an interactive shell and a `systemd --user` or `launchd` daemon, risking bypassed mutual exclusion.

In `v0.15.0` M1:

- `CollectorTaskManager` uses `<DataDirectory>/collector.lock` and `<DataDirectory>/collector-control.lock` on Unix (via `CollectorProcessLock.TryAcquireFile`).
- `OctetLedgerSettings.Update` uses `<settingsDir>/.<settingsFile>.lock` on Unix.
- `BoundedCollectorLog` uses `<logDir>/.collector-journal-<hash>.lock` on Unix (does not match `collector.log*` rotation globs).
- `IsCollectorLockHeld()` checks `File.Exists(CollectorLockPath)` before opening on Unix so read-only commands like `doctor` never create a missing data directory.

## 5. Integrated Unix Self-Updater (`src/OctetLedger.Cli/UnixUpdateManager.cs`)

Keeping the self-updater inside `OctetLedger.Cli` ensures `OctetLedger.Core` (and downstream consumers such as Octelyo) remain decoupled from OctetLedger's distribution mechanism.

### Workflow

1. **External package-manager guard**: Resolves symlinks and refuses in-place overwrite inside managed prefixes (`/opt/homebrew/`, `/usr/local/Cellar/`, `/usr/local/Caskroom/`, `/home/linuxbrew/.linuxbrew/`, `/opt/linuxbrew/`, `/snap/`, `/var/lib/flatpak/`, `/nix/store/`, `/usr/bin/`, `/usr/sbin/`, `/bin/`, `/sbin/`, `/usr/lib/`, `/lib/`, or read-only `/usr/local/` & `/opt/`).
2. **Lock & prior-transaction recovery**: Acquires exclusive `.octetledger-update.lock` beside the executable and reconciles any stale `.octetledger-update-state.json`.
3. **Bounded HTTPS download & SHA-256**: Reuses `UpdateInstaller.DownloadAsync` (approved GitHub HTTPS hosts only, 128 MiB cap, timeout) and `VerifyChecksum`. Explicitly notes that a SHA-256 checksum from the same GitHub Release origin checks corruption/truncation and is **not** an independent publisher cryptographic signature.
4. **Safe `.tar.gz` extraction**: Uses .NET's built-in `GZipStream` and `TarReader` (zero external `tar` subprocess, zero shell injection). Rejects:
   - Path traversal (`..`), absolute paths, backslashes, drive prefixes, and NUL bytes.
   - Symlinks, hardlinks, FIFOs, block/char devices, and unsupported entry types.
   - Archives exceeding 100 entries or 256 MiB extracted size.
   - Missing or duplicate `octetledger` binaries.
5. **Architecture header verification**: Validates ELF64 (`EM_X86_64=62`, `EM_AARCH64=183`) on Linux and Mach-O 64-bit (`0x01000007`, `0x0100000C`) on macOS before execution.
6. **Disk space check**: Verifies ≥ `2 × binarySize + 16 MiB` free on the target install filesystem.
7. **Same-filesystem atomic staging & preflight**: Stages `.octetledger.new.<txid>` beside the target binary (`0755`, no xattr stripping) and runs `<staged> version` with timeout.
8. **Transaction journal & collector stop**: Writes `.octetledger-update-state.json` (`0600`) atomically through phases `prepared` → `collector_stopped` → `replaced` → `verified` → deleted on commit.
9. **Backup & atomic POSIX rename**: Copies current binary to `.octetledger.backup.<txid>` (exact byte-size check), then atomically replaces target via `File.Move(staged, target, overwrite: true)`.
10. **Post-swap verification & collector restore**: Verifies `<target> version`, restores collector state (reinstalling/restarting only if previously installed/running; never installing if absent or starting if deliberately stopped), promotes backup to `octetledger.rollback`, and cleans up temporary files.
11. **Automatic rollback on failure**: Any failure after replacement atomically restores `.octetledger.backup.<txid>` to the target path and restores the previous collector state.

### Explicit Rollback and Recovery

- `octetledger update rollback` verifies `octetledger.rollback`'s binary header, version, and **SQLite schema compatibility** (`<rollback> database check <db>`) before replacing the installed binary. It refuses downgrade cleanly if the database uses a newer incompatible schema without touching the database.
- `octetledger update recover` reconciles interrupted transactions (e.g., SIGKILL or system reboot mid-update). If the target executable is healthy, temporary artifacts are cleaned up. If missing/corrupt, the backup is restored **only** if compatible with the current SQLite database. Newer databases are always preserved intact.

- **Durability note**: `CopyFileExact` and `WriteTransactionState` flush file contents with `FileStream.Flush(flushToDisk: true)` and call POSIX `fsync(dirfd)` (`open(dir, O_RDONLY)`, arch-neutral `0` across Linux/macOS x64 & ARM64) after atomic `rename()`. Note that atomic `rename()` prevents torn paths on process crash, while real physical power-loss resilience depends on underlying filesystem and storage-controller cache guarantees (not hardware power-cut tested in CI).
- **Explicit macOS restart**: `StartCore` re-bootstraps the `LaunchAgent` (`bootout` + `bootstrap`) on explicit `start`/`restart` so it starts immediately instead of stalling on `ThrottleInterval=15` (fixed during M2 in `6777127`), while preserving `ThrottleInterval=15` for real crash loops.
- **Database compatibility probe**: `CheckDatabaseCompatibilityAsync` builds `ProcessStartInfo.ArgumentList` before `Process.Start` (fixed during M2 in `0528b34`) and refuses downgrade against incompatible newer schemas.

## 6. Unix Installer and Uninstaller Scripts

Bundled with executable permissions (`0755`) in Unix `.tar.gz` archives via `scripts/package-unix.sh`:

- `scripts/install-unix.sh`:
  - Per-user installation (default `$HOME/.local/bin`, override with `--prefix <dir>`), no `sudo`.
  - Refuses externally managed prefixes.
  - Pre-flight version validation, clean collector stop on upgrade, atomic same-filesystem replace, rollback copy (`octetledger.rollback`), automatic rollback on verification failure.
  - Preserves deliberately stopped collector state and prints an explicit `PATH` hint without editing shell dotfiles silently.
- `scripts/uninstall-unix.sh`:
  - Calls `collector uninstall` if present, removes `octetledger`, `octetledger.rollback`, and update state/lock files.
  - Preserves SQLite history, backups, and settings by default.
  - Explicit `--purge-data` flag with confirmation prompt (or `--yes`).

## 7. Unified Diagnostics (`octetledger doctor [--json]`)

Extended in `src/OctetLedger.Cli/DiagnosticsCommand.cs`:

- `octetledger --version` remains completely independent of network, SQLite, and settings (exit `0`).
- `octetledger doctor [--json]` is non-destructive (does not create missing data directories; checks nearest existing ancestor writability instead), offline (zero network transfers), and reports:
  - Version, platform, OS description, OS & process architecture, runtime ID.
  - Network provider (`SourceName`) and active/physical interface counts.
  - Executable, `PATH` entries, data directory, database, settings, collector log, service unit paths.
  - Configuration validity and key settings.
  - Collector state, service manager availability, autostart status, read-only Linux linger state.
  - SQLite supported & actual `user_version`, integrity, DB/WAL sizes.
  - Self-update availability, package-manager protection, rollback availability, pending interrupted transaction.
  - Explicit platform-specific limitations.
- Exit codes: `0` healthy, `1` problem(s) found, `2` invalid arguments.

## 8. Data Integrity & Octelyo Independence

- Zero SQLite schema changes (`v7` preserved).
- No automatic compaction or destructive recovery.
- `OctetLedger.Core` gains only the additive `CollectorServiceManagerInfo` record and `GetServiceManagerInfo()` method (plus `SystemdUnitPath`, `LaunchAgentPath`, `Restart()`). All v0.14.0 APIs remain unchanged.
- `UnixUpdateManager` lives exclusively in `OctetLedger.Cli`.
- Zero GPL code added; MIT license preserved.
