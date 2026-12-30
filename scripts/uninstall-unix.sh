#!/usr/bin/env bash
set -euo pipefail

PREFIX="${HOME}/.local/bin"
PURGE_DATA=0
YES=0

usage() {
    cat <<'EOF'
Usage: uninstall-unix.sh [options]

Uninstalls OctetLedger for the current user without root/sudo privileges.
Stored SQLite statistics and settings are preserved by default.

Options:
  --prefix <dir>    Installation directory (default: $HOME/.local/bin)
  --purge-data      Also delete stored SQLite history, backups, and settings
  --yes             Skip confirmation prompt when using --purge-data
  -h, --help        Show this help
EOF
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --prefix)
            [[ $# -ge 2 ]] || { echo "Error: --prefix requires a directory path." >&2; exit 2; }
            PREFIX="$2"
            shift 2
            ;;
        --purge-data)
            PURGE_DATA=1
            shift
            ;;
        --yes)
            YES=1
            shift
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            echo "Error: unknown option '$1'." >&2
            usage >&2
            exit 2
            ;;
    esac
done

NORMALIZED_PREFIX="${PREFIX%/}"
for MANAGED in "/opt/homebrew" "/usr/local/Cellar" "/usr/local/Caskroom" "/home/linuxbrew/.linuxbrew" "/opt/linuxbrew" "/snap" "/var/lib/flatpak" "/nix/store" "/usr/bin" "/usr/sbin" "/bin" "/sbin" "/usr/lib" "/lib"; do
    if [[ "$NORMALIZED_PREFIX" == "$MANAGED" || "$NORMALIZED_PREFIX" == "$MANAGED/"* ]]; then
        echo "Error: refusing to uninstall from externally managed directory '$PREFIX'." >&2
        exit 1
    fi
done

TARGET="$PREFIX/octetledger"
if [[ -f "$TARGET" ]]; then
    "$TARGET" collector uninstall >/dev/null 2>&1 || true
fi

rm -f "$TARGET" "$PREFIX/octetledger.rollback" "$PREFIX/.octetledger-update-state.json" "$PREFIX/.octetledger-update.lock"
echo "Removed OctetLedger executable(s) from: $PREFIX"

OS_NAME="$(uname -s)"
if [[ "$OS_NAME" == "Darwin" ]]; then
    DATA_DIR="$HOME/Library/Application Support/OctetLedger"
else
    DATA_DIR="${XDG_DATA_HOME:-$HOME/.local/share}/OctetLedger"
fi

if [[ "$PURGE_DATA" -eq 1 ]]; then
    if [[ "$YES" -ne 1 ]]; then
        printf "Delete all stored OctetLedger data in '%s'? [y/N] " "$DATA_DIR"
        read -r REPLY
        case "$REPLY" in
            [yY]|[yY][eE][sS]) ;;
            *)
                echo "Data preserved at: $DATA_DIR"
                exit 0
                ;;
        esac
    fi
    if [[ -d "$DATA_DIR" ]]; then
        rm -rf "$DATA_DIR"
        echo "Deleted data directory: $DATA_DIR"
    fi
else
    echo "Stored statistics and settings were preserved at: $DATA_DIR"
fi
