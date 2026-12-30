#!/usr/bin/env bash
set -euo pipefail

if [[ $# -ne 3 ]]; then
    echo "Usage: $0 <runtime> <archive-path> <evidence-dir>" >&2
    exit 2
fi

RUNTIME="$1"
ARCHIVE="$2"
EVIDENCE_DIR="$3"
mkdir -p "$EVIDENCE_DIR"

WORK="$(mktemp -d)"
DATA_DIR="$WORK/data"
DPID=""
MPID=""
cleanup() {
    if [[ -n "$DPID" ]]; then kill "$DPID" 2>/dev/null || true; wait "$DPID" 2>/dev/null || true; fi
    if [[ -n "$MPID" ]]; then kill "$MPID" 2>/dev/null || true; wait "$MPID" 2>/dev/null || true; fi
    rm -rf "$WORK"
}
trap cleanup EXIT

echo "=== EXTRACT & VERIFY EXECUTABLE BIT ==="
tar -xzf "$ARCHIVE" -C "$WORK"
BIN="$(find "$WORK" -maxdepth 2 -type f -name octetledger | head -n 1)"
if [[ -z "$BIN" || ! -x "$BIN" ]]; then
    echo "Extracted binary is missing or not executable!" >&2
    exit 1
fi
ls -lh "$BIN"
if command -v file >/dev/null 2>&1; then
    file "$BIN" | tee "$EVIDENCE_DIR/binary-file-$RUNTIME.txt"
fi

echo "=== VERSION & ARCH ==="
uname -a | tee "$EVIDENCE_DIR/uname-$RUNTIME.txt"
"$BIN" version | tee "$EVIDENCE_DIR/version-$RUNTIME.txt"

echo "=== REFERENCE OS COUNTERS ==="
OS_NAME="$(uname -s)"
if [[ "$OS_NAME" == "Linux" ]]; then
    cat /proc/net/dev > "$EVIDENCE_DIR/ref-proc-net-dev-$RUNTIME.txt"
    ip -d -s link > "$EVIDENCE_DIR/ref-ip-link-$RUNTIME.txt" 2>/dev/null || ip -s link > "$EVIDENCE_DIR/ref-ip-link-$RUNTIME.txt" 2>/dev/null || true
    "$BIN" interfaces > "$EVIDENCE_DIR/interfaces-default-$RUNTIME.txt"
    "$BIN" interfaces --all | tee "$EVIDENCE_DIR/interfaces-$RUNTIME.txt"
elif [[ "$OS_NAME" == "Darwin" ]]; then
    netstat -ib > "$EVIDENCE_DIR/ref-netstat-ib-$RUNTIME.txt"
    ifconfig > "$EVIDENCE_DIR/ref-ifconfig-$RUNTIME.txt"
    "$BIN" interfaces --all | tee "$EVIDENCE_DIR/interfaces-$RUNTIME.txt"
    echo "=== macOS >4 GiB COUNTER CHECK (from netstat -ib) ==="
    awk 'NR==1 || ($7 > 4294967295) || ($10 > 4294967295) {print}' "$EVIDENCE_DIR/ref-netstat-ib-$RUNTIME.txt" | tee "$EVIDENCE_DIR/macos-gt4gib-$RUNTIME.txt"
    echo "=== macOS INTERFACES DIAGNOSTIC (IFMIB_IFDATA) ==="
    "$BIN" diagnostics preview --data-dir "$DATA_DIR" > "$EVIDENCE_DIR/macos-diagnostics-pre-$RUNTIME.json" 2>/dev/null || true
fi

echo "=== DYNAMIC VIRTUAL INTERFACES CHECK (Linux CI only) ==="
DYN_STATUS="skipped"
if [[ "$OS_NAME" == "Linux" ]] && command -v ip >/dev/null 2>&1 && sudo -n true 2>/dev/null; then
    if sudo ip link add ol-dummy0 type dummy 2>/dev/null; then
        sudo ip link set ol-dummy0 up || true
        sudo ip link add ol-br0 type bridge 2>/dev/null || true
        sudo ip link set ol-br0 up || true
        sudo ip link add link ol-dummy0 name ol-dummy0.100 type vlan id 100 2>/dev/null || true
        sudo ip link set ol-dummy0.100 up || true
        sudo ip link add ol-veth0 type veth peer name ol-veth1 2>/dev/null || true
        sudo ip link set ol-veth0 up || true
        "$BIN" interfaces --all > "$EVIDENCE_DIR/dynamic-interfaces-$RUNTIME.txt"
        sudo ip link del ol-veth0 2>/dev/null || true
        sudo ip link del ol-dummy0.100 2>/dev/null || true
        sudo ip link del ol-br0 2>/dev/null || true
        sudo ip link del ol-dummy0 2>/dev/null || true
        if grep -q "ol-dummy0" "$EVIDENCE_DIR/dynamic-interfaces-$RUNTIME.txt" && \
           grep -q "ol-br0" "$EVIDENCE_DIR/dynamic-interfaces-$RUNTIME.txt" && \
           grep -q "ol-dummy0.100" "$EVIDENCE_DIR/dynamic-interfaces-$RUNTIME.txt" && \
           grep -q "ol-veth0" "$EVIDENCE_DIR/dynamic-interfaces-$RUNTIME.txt"; then
            DYN_STATUS="passed"
        else
            DYN_STATUS="failed"
        fi
    fi
fi
echo "DYNAMIC_INTERFACES=$DYN_STATUS" | tee "$EVIDENCE_DIR/dynamic-status-$RUNTIME.txt"

echo "=== NON-ROOT COLLECT & REAL LOOPBACK/RX/TX CHECK ==="
"$BIN" collect --data-dir "$DATA_DIR"
sleep 1
# Generate minimal real HTTP traffic if curl exists
curl -fsS --max-time 5 https://example.com >/dev/null 2>&1 || true
sleep 1
"$BIN" collect --data-dir "$DATA_DIR"
"$BIN" status --data-dir "$DATA_DIR" | tee "$EVIDENCE_DIR/status-$RUNTIME.txt"
"$BIN" db check --data-dir "$DATA_DIR" | tee "$EVIDENCE_DIR/db-check-$RUNTIME.txt"
"$BIN" diagnostics preview --data-dir "$DATA_DIR" > "$EVIDENCE_DIR/diagnostics-$RUNTIME.json"
"$BIN" history --data-dir "$DATA_DIR" > "$EVIDENCE_DIR/history-$RUNTIME.txt"

echo "=== EXPLICIT GUARD CHECK (apps monitor Windows ETW-only) ==="
if "$BIN" apps monitor --data-dir "$DATA_DIR" >/dev/null 2>"$EVIDENCE_DIR/apps-guard-$RUNTIME.txt"; then
    echo "ERROR: apps monitor should fail explicitly on Unix" >&2
    exit 1
fi

echo "=== UNIFIED DIAGNOSTICS (doctor & update status) ==="
"$BIN" doctor --json --data-dir "$DATA_DIR" > "$EVIDENCE_DIR/doctor-$RUNTIME.json" || true
"$BIN" doctor --data-dir "$DATA_DIR" > "$EVIDENCE_DIR/doctor-$RUNTIME.txt" || true
"$BIN" update status --data-dir "$DATA_DIR" | tee "$EVIDENCE_DIR/update-status-$RUNTIME.txt"

echo "=== INSTALL & UNINSTALL SCRIPT CHECK (path with spaces, isolated prefix) ==="
INSTALL_SH="$(find "$WORK" -maxdepth 2 -type f -name install-unix.sh | head -n 1 || true)"
UNINSTALL_SH="$(find "$WORK" -maxdepth 2 -type f -name uninstall-unix.sh | head -n 1 || true)"
if [[ -n "$INSTALL_SH" && -n "$UNINSTALL_SH" ]]; then
    PREFIX_SPACE="$WORK/my bin dir"
    bash "$INSTALL_SH" --prefix "$PREFIX_SPACE" --no-collector --yes | tee "$EVIDENCE_DIR/install-unix-$RUNTIME.txt"
    "$PREFIX_SPACE/octetledger" --version | tee "$EVIDENCE_DIR/installed-version-$RUNTIME.txt"
    "$PREFIX_SPACE/octetledger" update status --data-dir "$DATA_DIR" > "$EVIDENCE_DIR/installed-update-status-$RUNTIME.txt"
    # Upgrade in place over existing install and verify rollback copy is created
    bash "$INSTALL_SH" --prefix "$PREFIX_SPACE" --no-collector --yes >/dev/null
    test -x "$PREFIX_SPACE/octetledger.rollback"
    # Uninstall preserving data
    bash "$UNINSTALL_SH" --prefix "$PREFIX_SPACE" | tee "$EVIDENCE_DIR/uninstall-unix-$RUNTIME.txt"
    test ! -e "$PREFIX_SPACE/octetledger"
    test -f "$DATA_DIR/octetledger.db"
    echo "INSTALL_UNINSTALL_SCRIPTS=OK"
else
    echo "INSTALL_UNINSTALL_SCRIPTS=MISSING"
fi

echo "=== DASHBOARD HTTP CHECK ==="
"$BIN" dashboard --no-open --port 18765 --data-dir "$DATA_DIR" >"$EVIDENCE_DIR/dashboard-$RUNTIME.log" 2>&1 &
DPID=$!
READY=0
for _ in $(seq 1 20); do
    if curl -fsS http://127.0.0.1:18765/ >/dev/null 2>&1; then
        READY=1
        break
    fi
    sleep 1
done
if [[ "$READY" -ne 1 ]]; then
    echo "Dashboard failed to respond within 20s" >&2
    cat "$EVIDENCE_DIR/dashboard-$RUNTIME.log" >&2 || true
    exit 1
fi
curl -fsS http://127.0.0.1:18765/api/data > "$EVIDENCE_DIR/dashboard-api-$RUNTIME.json"
kill "$DPID" 2>/dev/null || true
wait "$DPID" 2>/dev/null || true
DPID=""
echo "DASHBOARD_HTTP=OK"

echo "=== COLLECTOR RSS & CPU (10s interval=2s) ==="
"$BIN" monitor --quiet --interval 2 --data-dir "$DATA_DIR" >/dev/null 2>&1 &
MPID=$!
sleep 10
ps -o pid=,rss=,cputime=,comm= -p "$MPID" | tee "$EVIDENCE_DIR/collector-perf-$RUNTIME.txt" || true
kill "$MPID" 2>/dev/null || true
wait "$MPID" 2>/dev/null || true
MPID=""

echo "=== SERVICE MANAGER AVAILABILITY & LIFECYCLE CHECK ==="
if [[ "$OS_NAME" == "Linux" ]]; then
    if systemctl --user show-environment >/dev/null 2>&1; then
        echo "SYSTEMD_USER=available" | tee "$EVIDENCE_DIR/service-manager-$RUNTIME.txt"
        loginctl show-user "$(id -un)" -p Linger --value >> "$EVIDENCE_DIR/service-manager-$RUNTIME.txt" 2>/dev/null || true
    else
        echo "SYSTEMD_USER=unavailable" | tee "$EVIDENCE_DIR/service-manager-$RUNTIME.txt"
    fi
elif [[ "$OS_NAME" == "Darwin" ]]; then
    if launchctl print "gui/$(id -u)" >/dev/null 2>&1; then
        echo "LAUNCHD_USER=available" | tee "$EVIDENCE_DIR/service-manager-$RUNTIME.txt"
    else
        echo "LAUNCHD_USER=unavailable" | tee "$EVIDENCE_DIR/service-manager-$RUNTIME.txt"
    fi
fi

echo "=== CHECKSUM ==="
if command -v sha256sum >/dev/null 2>&1; then
    (cd "$(dirname "$ARCHIVE")" && sha256sum -c "$(basename "$ARCHIVE").sha256")
else
    (cd "$(dirname "$ARCHIVE")" && shasum -a 256 -c "$(basename "$ARCHIVE").sha256")
fi
echo "VERIFY_UNIX_OK=$RUNTIME"
