#!/usr/bin/env bash
set -euo pipefail

PREFIX="${HOME}/.local/bin"
SOURCE=""
NO_COLLECTOR=0
YES=0

usage() {
    cat <<'EOF'
Usage: install-unix.sh [options]

Installs OctetLedger for the current user without root/sudo privileges.

Options:
  --prefix <dir>    Installation directory (default: $HOME/.local/bin)
  --source <file>   Path to the octetledger executable (default: alongside this script)
  --no-collector    Do not install or start the background collector
  --yes             Non-interactive mode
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
        --source)
            [[ $# -ge 2 ]] || { echo "Error: --source requires an executable path." >&2; exit 2; }
            SOURCE="$2"
            shift 2
            ;;
        --no-collector)
            NO_COLLECTOR=1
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

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
if [[ -z "$SOURCE" ]]; then
    SOURCE="$SCRIPT_DIR/octetledger"
fi

if [[ ! -f "$SOURCE" ]]; then
    echo "Error: OctetLedger binary not found at '$SOURCE'." >&2
    exit 1
fi

OS_NAME="$(uname -s)"
ARCH_NAME="$(uname -m)"
case "$OS_NAME" in
    Linux)  EXPECTED_OS="linux" ;;
    Darwin) EXPECTED_OS="darwin" ;;
    *)
        echo "Error: unsupported operating system '$OS_NAME'." >&2
        exit 1
        ;;
esac
case "$ARCH_NAME" in
    x86_64|amd64)   EXPECTED_ARCH="x64" ;;
    aarch64|arm64)  EXPECTED_ARCH="arm64" ;;
    *)
        echo "Error: unsupported architecture '$ARCH_NAME'." >&2
        exit 1
        ;;
esac

# Refuse to overwrite directories owned by external package managers.
NORMALIZED_PREFIX="${PREFIX%/}"
for MANAGED in "/opt/homebrew" "/usr/local/Cellar" "/usr/local/Caskroom" "/home/linuxbrew/.linuxbrew" "/opt/linuxbrew" "/snap" "/var/lib/flatpak" "/nix/store" "/usr/bin" "/usr/sbin" "/bin" "/sbin" "/usr/lib" "/lib"; do
    if [[ "$NORMALIZED_PREFIX" == "$MANAGED" || "$NORMALIZED_PREFIX" == "$MANAGED/"* ]]; then
        echo "Error: refusing to install into externally managed directory '$PREFIX'." >&2
        echo "Choose a user-writable directory such as '\$HOME/.local/bin'." >&2
        exit 1
    fi
done

TARGET="$PREFIX/octetledger"
ROLLBACK="$PREFIX/octetledger.rollback"
STAGED="$PREFIX/.octetledger.install.$$"
BACKUP="$PREFIX/.octetledger.backup.$$"

# Pre-flight validation before interrupting any existing installation.
mkdir -p "$PREFIX"
if [[ ! -w "$PREFIX" ]]; then
    echo "Error: installation directory '$PREFIX' is not writable by the current user." >&2
    exit 1
fi

cp "$SOURCE" "$STAGED"
chmod 0755 "$STAGED"
STAGED_VERSION="$("$STAGED" version 2>/dev/null || true)"
if [[ "$STAGED_VERSION" != OctetLedger\ * ]]; then
    rm -f "$STAGED"
    echo "Error: staged executable failed version verification." >&2
    exit 1
fi

HAD_EXISTING=0
COLLECTOR_WAS_INSTALLED=0
COLLECTOR_WAS_RUNNING=0
if [[ -f "$TARGET" ]]; then
    HAD_EXISTING=1
    if STATUS_OUT="$("$TARGET" collector status 2>/dev/null)"; then
        COLLECTOR_WAS_INSTALLED=1
        if [[ "$STATUS_OUT" == *"Running"* || "$STATUS_OUT" == *"Starting, first collection pending"* ]]; then
            COLLECTOR_WAS_RUNNING=1
        fi
    fi
    if [[ "$COLLECTOR_WAS_RUNNING" -eq 1 ]]; then
        "$TARGET" collector stop >/dev/null 2>&1 || true
    fi
    cp "$TARGET" "$BACKUP"
    chmod 0755 "$BACKUP"
fi

# Atomic same-filesystem replacement.
if ! mv -f "$STAGED" "$TARGET"; then
    rm -f "$STAGED" "$BACKUP"
    if [[ "$COLLECTOR_WAS_RUNNING" -eq 1 && -f "$TARGET" ]]; then
        "$TARGET" collector start >/dev/null 2>&1 || true
    fi
    echo "Error: failed to replace '$TARGET'." >&2
    exit 1
fi
chmod 0755 "$TARGET"

# Post-install verification with automatic rollback on failure.
INSTALLED_VERSION="$("$TARGET" version 2>/dev/null || true)"
if [[ "$INSTALLED_VERSION" != OctetLedger\ * ]]; then
    echo "Error: installed binary failed verification; rolling back." >&2
    if [[ "$HAD_EXISTING" -eq 1 && -f "$BACKUP" ]]; then
        mv -f "$BACKUP" "$TARGET"
        chmod 0755 "$TARGET"
        if [[ "$COLLECTOR_WAS_RUNNING" -eq 1 ]]; then
            "$TARGET" collector start >/dev/null 2>&1 || true
        fi
    else
        rm -f "$TARGET"
    fi
    exit 1
fi

if [[ "$HAD_EXISTING" -eq 1 && -f "$BACKUP" ]]; then
    mv -f "$BACKUP" "$ROLLBACK"
    chmod 0755 "$ROLLBACK"
fi

echo "Installed $INSTALLED_VERSION ($EXPECTED_OS-$EXPECTED_ARCH) to: $TARGET"
if [[ "$HAD_EXISTING" -eq 1 ]]; then
    echo "Previous binary preserved at: $ROLLBACK"
fi

if [[ "$NO_COLLECTOR" -eq 0 ]]; then
    if [[ "$COLLECTOR_WAS_RUNNING" -eq 1 ]]; then
        if "$TARGET" collector install; then
            echo "Background collector updated and restarted."
        else
            echo "Warning: could not automatically restart the collector. Run: \"$TARGET\" collector install" >&2
        fi
    elif [[ "$COLLECTOR_WAS_INSTALLED" -eq 1 ]]; then
        echo "Collector was previously stopped; preserving stopped state. Run '\"$TARGET\" collector start' to resume."
    elif [[ "$YES" -eq 1 ]]; then
        "$TARGET" collector install || echo "Note: automatic collector registration was not activated in this session. You can run '\"$TARGET\" monitor' instead."
    else
        echo "To enable automatic background collection, run:"
        echo "  \"$TARGET\" collector install"
    fi
fi

case ":${PATH}:" in
    *":${PREFIX}:"*) ;;
    *)
        echo ""
        echo "Note: '$PREFIX' is not currently on your PATH."
        echo "Add it to your shell profile, for example:"
        echo "  export PATH=\"$PREFIX:\$PATH\""
        ;;
esac
echo "Run '\"$TARGET\" doctor' to verify your installation."
