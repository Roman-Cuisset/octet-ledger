#!/usr/bin/env bash
set -euo pipefail

if [[ $# -lt 2 || $# -gt 4 ]]; then
    echo "Usage: $0 <version> <runtime> [binary-path] [output-dir]" >&2
    exit 2
fi

VERSION="$1"
RUNTIME="$2"
REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BINARY="${3:-$REPO_ROOT/artifacts/$RUNTIME/octetledger}"
OUT_DIR="${4:-$REPO_ROOT/artifacts/packages}"

if [[ ! -f "$BINARY" ]]; then
    echo "Binary not found: $BINARY" >&2
    exit 1
fi

PACKAGE_NAME="OctetLedger-${VERSION}-${RUNTIME}"
STAGING_ROOT="$(mktemp -d)"
trap 'rm -rf "$STAGING_ROOT"' EXIT

PACKAGE_DIR="$STAGING_ROOT/$PACKAGE_NAME"
mkdir -p "$PACKAGE_DIR" "$OUT_DIR"

cp "$BINARY" "$PACKAGE_DIR/octetledger"
chmod 0755 "$PACKAGE_DIR/octetledger"
if [[ -f "$REPO_ROOT/scripts/install-unix.sh" ]]; then
    cp "$REPO_ROOT/scripts/install-unix.sh" "$PACKAGE_DIR/install-unix.sh"
    chmod 0755 "$PACKAGE_DIR/install-unix.sh"
fi
if [[ -f "$REPO_ROOT/scripts/uninstall-unix.sh" ]]; then
    cp "$REPO_ROOT/scripts/uninstall-unix.sh" "$PACKAGE_DIR/uninstall-unix.sh"
    chmod 0755 "$PACKAGE_DIR/uninstall-unix.sh"
fi
cp "$REPO_ROOT/README.md" "$PACKAGE_DIR/"
cp "$REPO_ROOT/LICENSE" "$PACKAGE_DIR/"
if [[ -f "$REPO_ROOT/docs/unix-install.md" ]]; then
    cp "$REPO_ROOT/docs/unix-install.md" "$PACKAGE_DIR/INSTALL.md"
fi

ARCHIVE="$OUT_DIR/${PACKAGE_NAME}.tar.gz"
CHECKSUM="${ARCHIVE}.sha256"
rm -f "$ARCHIVE" "$CHECKSUM"

tar -C "$STAGING_ROOT" -czf "$ARCHIVE" "$PACKAGE_NAME"

if command -v sha256sum >/dev/null 2>&1; then
    HASH="$(sha256sum "$ARCHIVE" | awk '{print $1}')"
else
    HASH="$(shasum -a 256 "$ARCHIVE" | awk '{print $1}')"
fi

printf '%s  %s.tar.gz\n' "$HASH" "$PACKAGE_NAME" > "$CHECKSUM"
echo "Package: $ARCHIVE"
echo "SHA-256: $HASH"
