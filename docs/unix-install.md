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
mkdir -p "$HOME/.local/bin"
cp "OctetLedger-<version>-<runtime>/octetledger" "$HOME/.local/bin/octetledger"
chmod 0755 "$HOME/.local/bin/octetledger"
```

Ensure `$HOME/.local/bin` is on your `PATH`.

## 2. Background collection (no root)

- **Linux (`systemd --user`)**:
  ```bash
  octetledger collector install
  octetledger collector status
  ```
  Creates `~/.config/systemd/user/octetledger-collector.service`. If `systemd --user` is unavailable in your session (e.g., containers or minimal shells), OctetLedger reports an explicit message; run `octetledger monitor` in the foreground or manage it with your preferred user service manager.

- **macOS (`launchd` user LaunchAgent)**:
  ```bash
  octetledger collector install
  octetledger collector status
  ```
  Creates `~/Library/LaunchAgents/io.github.romancuisset.octetledger.collector.plist` under `gui/<uid>`. If no user `launchd` session is active, run `octetledger monitor` in the foreground.

## 3. Data directories

- **Linux**: `$XDG_DATA_HOME/OctetLedger` (defaults to `~/.local/share/OctetLedger`)
- **macOS**: `~/Library/Application Support/OctetLedger`
- **Portable mode**: pass `--data-dir <path>` on any command.

## 4. Manual upgrade

Automatic in-place update (`octetledger update install` / `rollback`) is currently supported only on Windows. On Linux and macOS:

1. Check for a new release: `octetledger update check`
2. Download the `.tar.gz` and `.sha256` from the GitHub Releases page.
3. Verify the checksum and stop the collector (`octetledger collector stop`).
4. Replace `~/.local/bin/octetledger` and restart (`octetledger collector start`).

Stored SQLite statistics are preserved across upgrades and uninstalls.

## 5. Uninstall

```bash
octetledger collector uninstall
rm -f "$HOME/.local/bin/octetledger"
```

To also remove stored data, delete the data directory listed above.
