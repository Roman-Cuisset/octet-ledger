# Installing and Updating OctetLedger on Linux and macOS

OctetLedger is distributed as a self-contained single-file archive (`.tar.gz` + `.sha256`) preserving executable permissions (`0755`). No root or administrator rights are required for ordinary use.

## 1. Verify and extract

Replace `<version>` and `<runtime>` (`linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`):

```bash
# Linux
sha256sum -c OctetLedger-<version>-<runtime>.tar.gz.sha256

# macOS
shasum -a 256 -c OctetLedger-<version>-<runtime>.tar.gz.sha256

tar -xzf OctetLedger-<version>-<runtime>.tar.gz
```

> **Security note**: Release binaries are currently unsigned. A SHA-256 checksum downloaded from the same GitHub Release origin protects against corruption and truncation, but is **not** an independent cryptographic publisher signature. Do not disable Gatekeeper, SIP, or remove macOS quarantine attributes automatically.

## 2. Install for the current user (no root)

Use the bundled installer script (defaults to `$HOME/.local/bin`, supports paths with spaces and upgrades over existing installs while preserving data and a rollback copy):

```bash
cd "OctetLedger-<version>-<runtime>"
bash install-unix.sh
# Or choose a custom directory:
bash install-unix.sh --prefix "$HOME/.local/bin"
```

Ensure `$HOME/.local/bin` is on your `PATH` (for example: `export PATH="$HOME/.local/bin:$PATH"`). The installer never modifies your shell dotfiles automatically and refuses to overwrite directories owned by external package managers (Homebrew, Linuxbrew, Snap, Flatpak, Nix, or system paths like `/usr/bin`).

Verify your installation:

```bash
octetledger doctor
octetledger doctor --json
```

## 3. Background collection (no root)

- **Linux (`systemd --user`)**:
  ```bash
  octetledger collector install
  octetledger collector status
  octetledger collector restart
  ```
  Creates `~/.config/systemd/user/octetledger-collector.service` (respecting `XDG_CONFIG_HOME` and `XDG_DATA_HOME`). Logs are written to journald (`journalctl --user -u octetledger-collector.service`) and the bounded collector journal (`collector.log`).

  - **Headless / no-login operation (`systemd` linger)**: By default, user units run during active user sessions. On a headless server where collection must continue without an interactive login session, OctetLedger reports linger status read-only and **never enables it silently**. To enable it explicitly:
    ```bash
    loginctl enable-linger "$USER"
    ```
  - **Non-systemd distributions / containers**: If `systemd --user` is unavailable, OctetLedger reports an explicit message; run `octetledger monitor` in the foreground or manage it with your distribution's user service manager.

- **macOS (`launchd` user LaunchAgent)**:
  ```bash
  octetledger collector install
  octetledger collector status
  octetledger collector restart
  ```
  Creates `~/Library/LaunchAgents/io.github.romancuisset.octetledger.collector.plist` under `gui/<uid>` with `ProcessType = Background`, `RunAtLoad`, `KeepAlive.SuccessfulExit = false`, `ThrottleInterval = 15`, and `ExitTimeOut = 20`.

  - **Session scope**: A user LaunchAgent runs while you are logged in to your macOS session. Running before user login would require a root-owned `LaunchDaemon`, which is outside the scope of non-root per-user installs.
  - If no user `launchd` session is active, run `octetledger monitor` in the foreground.

## 4. Data directories

- **Linux**: `$XDG_DATA_HOME/OctetLedger` (defaults to `~/.local/share/OctetLedger`)
- **macOS**: `~/Library/Application Support/OctetLedger`
- **Portable mode**: pass `--data-dir <path>` on any command (collector registration is disabled in portable mode).

The profile contains the main `octetledger.db` (OLDG v7) and, after the first application capture write, `octetledger-apps.db` (OLAP v1). Use `octetledger database backup-profile` to take independent snapshots and keep both for a complete restore. Automatic collector backups cover the main database.

Start optional application capture in a terminal with `octetledger apps monitor`. Linux samples observable TCP sockets. macOS samples process traffic through `nettop`. See [provider requirements and coverage](architecture-v0.16.0.md#native-providers).

## 5. Integrated self-updates and rollback

> **Upgrading from `v0.14.0`**: `v0.14.0` predates the built-in Unix self-updater. Linux and macOS users on `v0.14.0` must perform a **one-time manual upgrade** using `install-unix.sh` from the `v0.15.0` archive (section 2 above). Your SQLite v7 history, backups, and settings are preserved automatically. Starting from `v0.15.0`, integrated updates are available natively.

For user-installed copies (not managed by Homebrew or a system package manager), OctetLedger supports atomic, rollback-capable in-place updates:

```bash
octetledger update check
octetledger update status
octetledger update install
octetledger update rollback
octetledger update recover   # reconcile an interrupted update if needed
```

During `update install`:
1. Downloads the platform-specific `.tar.gz` and `.sha256` from approved GitHub HTTPS hosts (128 MiB cap, timeout).
2. Verifies SHA-256 checksum and extracts safely (rejecting path traversal, symlinks, hardlinks, devices, and oversized archives).
3. Validates the ELF64 (Linux) or Mach-O 64-bit (macOS) architecture header and checks available disk space.
4. Stages the new binary on the same filesystem, verifies `<staged> version`, stops the collector cleanly, preserves the previous binary as `octetledger.rollback`, and performs an atomic `rename()`.
5. Verifies the installed binary, restores the previous collector state, and cleans up temporary files. Automatic rollback occurs on post-replacement failure.

Externally managed installations (Homebrew, Linuxbrew, Snap, Flatpak, Nix, `/usr/bin`, etc.) are detected and protected from self-update overwrites.

`update rollback` verifies SQLite schema compatibility before downgrading and refuses to overwrite a binary if the current database uses a newer incompatible schema. Stored SQLite statistics, backups, and settings are always preserved.

## 6. Uninstall

Using the bundled script:

```bash
bash uninstall-unix.sh                 # preserves SQLite history and settings
bash uninstall-unix.sh --purge-data    # asks for confirmation before deleting data
```

Or manually:

```bash
octetledger collector uninstall
rm -f "$HOME/.local/bin/octetledger" "$HOME/.local/bin/octetledger.rollback"
```

To remove stored data manually, delete the data directory listed in section 4.
