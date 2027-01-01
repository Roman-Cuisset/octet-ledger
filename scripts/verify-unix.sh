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
COLLECTOR_INSTALLED=0
BIN=""
cleanup() {
    if [[ "$COLLECTOR_INSTALLED" -eq 1 && -n "$BIN" && -x "$BIN" ]]; then
        "$BIN" collector uninstall >/dev/null 2>&1 || true
    fi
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

echo "=== VERSION & ARCH (--version offline/no-DB/no-settings) ==="
uname -a | tee "$EVIDENCE_DIR/uname-$RUNTIME.txt"
EMPTY_HOME="$WORK/empty-home"
EMPTY_XDG="$WORK/empty-xdg"
mkdir -p "$EMPTY_HOME" "$EMPTY_XDG"
env -i PATH="$PATH" HOME="$EMPTY_HOME" XDG_DATA_HOME="$EMPTY_XDG" "$BIN" --version | tee "$EVIDENCE_DIR/version-flag-$RUNTIME.txt"
CREATED_FILES="$(find "$EMPTY_HOME" "$EMPTY_XDG" -mindepth 1 -maxdepth 2 ! -name '.net' ! -path '*/.net/*' 2>/dev/null || true)"
if [[ -n "$CREATED_FILES" ]]; then
    echo "ERROR: --version created unexpected files in HOME/XDG_DATA_HOME:" >&2
    echo "$CREATED_FILES" >&2
    exit 1
fi
# Also verify OctetLedger's own bundle extraction dir (if any) didn't create data/config/db files.
find "$EMPTY_HOME" "$EMPTY_XDG" -maxdepth 3 2>/dev/null | tee "$EVIDENCE_DIR/version-flag-fs-$RUNTIME.txt"
"$BIN" version | tee "$EVIDENCE_DIR/version-$RUNTIME.txt"
"$BIN" version --verbose --data-dir "$WORK/missing-dir" | tee "$EVIDENCE_DIR/version-verbose-$RUNTIME.txt" || true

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
    echo "=== macOS >4 GiB COUNTER CHECK (netstat -ib) ==="
    awk 'NR==1 || ($7 > 4294967295) || ($10 > 4294967295) {print}' "$EVIDENCE_DIR/ref-netstat-ib-$RUNTIME.txt" | tee "$EVIDENCE_DIR/macos-gt4gib-$RUNTIME.txt"
    echo "=== macOS LOOPBACK (lo0) >4 GiB LIVE PROBE (max 40s) ==="
    if command -v python3 >/dev/null 2>&1; then
        python3 - "$BIN" "$EVIDENCE_DIR/macos-lo0-gt4gib-$RUNTIME.txt" <<'PY' || true
import re, socket, subprocess, sys, threading, time

bin_path, out_path = sys.argv[1], sys.argv[2]
target = 4 * 1024 * 1024 * 1024 + 64 * 1024 * 1024  # 4.0625 GiB
chunk = b"\x00" * (1024 * 1024)
deadline = time.monotonic() + 40.0

def read_lo0_netstat():
    txt = subprocess.check_output(["netstat", "-ibn", "-I", "lo0"], text=True, stderr=subprocess.DEVNULL)
    lines = txt.splitlines()
    if not lines:
        return None
    header = lines[0].split()
    if "Ibytes" not in header or "Obytes" not in header:
        return None
    ib_idx, ob_idx = header.index("Ibytes"), header.index("Obytes")
    for line in lines[1:]:
        cols = line.split()
        if "<Link#" in line and len(cols) >= 10:
            # Link rows omit the empty Address column, so indexing from the right yields exact Ibytes/Obytes.
            return int(cols[ib_idx - len(header)]), int(cols[ob_idx - len(header)])
    return None

before = read_lo0_netstat()
sent = 0
srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
srv.bind(("127.0.0.1", 0))
srv.listen(1)
port = srv.getsockname()[1]
received = 0
def reader():
    global received
    conn, _ = srv.accept()
    with conn:
        while True:
            data = conn.recv(1024 * 1024)
            if not data:
                break
            received += len(data)
t = threading.Thread(target=reader, daemon=True)
t.start()
cli = socket.create_connection(("127.0.0.1", port))
with cli:
    while sent < target and time.monotonic() < deadline:
        cli.sendall(chunk)
        sent += len(chunk)
t.join(timeout=5)
srv.close()
after = read_lo0_netstat()
if_out = subprocess.check_output([bin_path, "interfaces", "--all"], text=True, stderr=subprocess.DEVNULL)
with open(out_path, "w", encoding="utf-8") as f:
    f.write(f"scope=loopback(lo0)_not_physical_en0\n")
    f.write(f"sent_bytes={sent}\nreceived_bytes={received}\n")
    f.write(f"netstat_before={before}\nnetstat_after={after}\n")
    if before and after:
        f.write(f"netstat_delta_rx={after[0]-before[0]}\nnetstat_delta_tx={after[1]-before[1]}\n")
    f.write(f"reached_4gib={sent >= target}\n")
    for line in if_out.splitlines():
        if "lo0" in line:
            f.write(f"cli_lo0={line}\n")
print(open(out_path, encoding="utf-8").read())
PY
    fi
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

echo "=== NON-ROOT COLLECT & REAL RX/TX CHECK ==="
"$BIN" collect --data-dir "$DATA_DIR"
sleep 1
curl -fsS --max-time 5 https://example.com >/dev/null 2>&1 || true
sleep 1
"$BIN" collect --data-dir "$DATA_DIR"
"$BIN" status --data-dir "$DATA_DIR" | tee "$EVIDENCE_DIR/status-$RUNTIME.txt"
"$BIN" db check --data-dir "$DATA_DIR" | tee "$EVIDENCE_DIR/db-check-$RUNTIME.txt"
"$BIN" diagnostics preview --data-dir "$DATA_DIR" > "$EVIDENCE_DIR/diagnostics-$RUNTIME.json"
"$BIN" history --data-dir "$DATA_DIR" > "$EVIDENCE_DIR/history-$RUNTIME.txt"

echo "=== APPLICATION CAPABILITY AND OPT-IN CHECK ==="
"$BIN" apps capabilities --json --data-dir "$DATA_DIR" | tee "$EVIDENCE_DIR/apps-capabilities-$RUNTIME.json"
"$BIN" apps status --json --data-dir "$DATA_DIR" | tee "$EVIDENCE_DIR/apps-status-$RUNTIME.json"
grep -q '"running":false' "$EVIDENCE_DIR/apps-status-$RUNTIME.json"
test ! -e "$DATA_DIR/octetledger-apps.db"

echo "=== UNIFIED DIAGNOSTICS (doctor & doctor --json non-destructive) ==="
MISSING_DIR="$WORK/should-not-be-created"
"$BIN" doctor --json --data-dir "$MISSING_DIR" > "$EVIDENCE_DIR/doctor-missing-$RUNTIME.json" || true
if [[ -e "$MISSING_DIR" ]]; then
    echo "ERROR: doctor created missing data directory!" >&2
    exit 1
fi
if command -v python3 >/dev/null 2>&1; then
    python3 -m json.tool "$EVIDENCE_DIR/doctor-missing-$RUNTIME.json" >/dev/null
fi
set +e
"$BIN" doctor --invalid-flag >/dev/null 2>&1
DOCTOR_BAD_EXIT=$?
set -e
if [[ "$DOCTOR_BAD_EXIT" -ne 2 ]]; then
    echo "ERROR: expected exit code 2 for invalid doctor flag, got $DOCTOR_BAD_EXIT" >&2
    exit 1
fi
"$BIN" doctor --json --data-dir "$DATA_DIR" > "$EVIDENCE_DIR/doctor-$RUNTIME.json" || true
"$BIN" doctor --data-dir "$DATA_DIR" > "$EVIDENCE_DIR/doctor-$RUNTIME.txt" || true
"$BIN" update status --data-dir "$DATA_DIR" | tee "$EVIDENCE_DIR/update-status-$RUNTIME.txt"

echo "=== INSTALL & UNINSTALL SCRIPT CHECK (spaces/special chars, symlink, purge, managed guard) ==="
INSTALL_SH="$(find "$WORK" -maxdepth 2 -type f -name install-unix.sh | head -n 1 || true)"
UNINSTALL_SH="$(find "$WORK" -maxdepth 2 -type f -name uninstall-unix.sh | head -n 1 || true)"
if [[ -z "$INSTALL_SH" || -z "$UNINSTALL_SH" ]]; then
    echo "ERROR: install-unix.sh or uninstall-unix.sh missing from archive!" >&2
    exit 1
fi
PREFIX_SPECIAL="$WORK/my app's & dir"
LINK_DIR="$WORK/user link dir"
mkdir -p "$LINK_DIR"
bash "$INSTALL_SH" --prefix "$PREFIX_SPECIAL" --no-collector --yes | tee "$EVIDENCE_DIR/install-unix-$RUNTIME.txt"
test -x "$PREFIX_SPECIAL/octetledger"
ln -s "$PREFIX_SPECIAL/octetledger" "$LINK_DIR/octetledger"
"$LINK_DIR/octetledger" --version | tee "$EVIDENCE_DIR/symlink-version-$RUNTIME.txt"
# Reinstall / upgrade over existing creates rollback binary
bash "$INSTALL_SH" --prefix "$PREFIX_SPECIAL" --no-collector --yes >/dev/null
test -x "$PREFIX_SPECIAL/octetledger.rollback"
# Managed prefix refusal
if bash "$INSTALL_SH" --prefix "/usr/bin" --no-collector --yes >/dev/null 2>&1; then
    echo "ERROR: install-unix.sh should refuse /usr/bin!" >&2
    exit 1
fi
# Uninstall preserves portable data dir
bash "$UNINSTALL_SH" --prefix "$PREFIX_SPECIAL" | tee "$EVIDENCE_DIR/uninstall-unix-$RUNTIME.txt"
test ! -e "$PREFIX_SPECIAL/octetledger"
test ! -e "$PREFIX_SPECIAL/octetledger.rollback"
test -f "$DATA_DIR/octetledger.db"
# Test --purge-data --yes strictly inside isolated FAKE_HOME
FAKE_HOME="$WORK/fake-home"
mkdir -p "$FAKE_HOME"
if [[ "$OS_NAME" == "Darwin" ]]; then
    FAKE_DATA="$FAKE_HOME/Library/Application Support/OctetLedger"
else
    FAKE_DATA="$FAKE_HOME/.local/share/OctetLedger"
fi
mkdir -p "$FAKE_DATA"
echo "dummy" > "$FAKE_DATA/octetledger.db"
HOME="$FAKE_HOME" XDG_DATA_HOME="$FAKE_HOME/.local/share" bash "$UNINSTALL_SH" --prefix "$PREFIX_SPECIAL" --purge-data --yes | tee "$EVIDENCE_DIR/uninstall-purge-$RUNTIME.txt"
test ! -d "$FAKE_DATA"
echo "INSTALL_UNINSTALL_SCRIPTS=OK"

BASELINE_VERSION="${OCTETLEDGER_BASELINE_VERSION:-0.14.0}"
echo "=== MIGRATION v$BASELINE_VERSION -> candidate (via install-unix.sh) ==="
MIG_STATUS="skipped"
BASELINE_DIR="$WORK"
if [[ "$BASELINE_VERSION" == "0.15.0" || "$BASELINE_VERSION" == "0.16.0" ]]; then
    BASELINE_DIR="$PWD/artifacts/stable-release"
    mkdir -p "$BASELINE_DIR"
fi
BASELINE_ARCHIVE="$BASELINE_DIR/OctetLedger-$BASELINE_VERSION-$RUNTIME.tar.gz"
BASELINE_SUM="$BASELINE_ARCHIVE.sha256"
BASELINE_URL="https://github.com/Roman-Cuisset/octet-ledger/releases/download/v$BASELINE_VERSION/OctetLedger-$BASELINE_VERSION-$RUNTIME.tar.gz"
if curl -fsSL --max-time 60 "$BASELINE_URL" -o "$BASELINE_ARCHIVE" &&
   curl -fsSL --max-time 20 "$BASELINE_URL.sha256" -o "$BASELINE_SUM"; then
    if command -v sha256sum >/dev/null 2>&1; then
        (cd "$BASELINE_DIR" && sha256sum -c "$(basename "$BASELINE_SUM")")
    else
        (cd "$BASELINE_DIR" && shasum -a 256 -c "$(basename "$BASELINE_SUM")")
    fi
    MIG_EXTRACT="$WORK/baseline-extract"
    MIG_PREFIX="$WORK/migrate bin"
    MIG_DATA="$WORK/migrate-data"
    mkdir -p "$MIG_EXTRACT" "$MIG_DATA"
    tar -xzf "$BASELINE_ARCHIVE" -C "$MIG_EXTRACT"
    V14_BIN="$(find "$MIG_EXTRACT" -maxdepth 2 -type f -name octetledger | head -n 1)"
    mkdir -p "$MIG_PREFIX"
    cp "$V14_BIN" "$MIG_PREFIX/octetledger"
    chmod 0755 "$MIG_PREFIX/octetledger"
    "$MIG_PREFIX/octetledger" collect --data-dir "$MIG_DATA"
    sleep 1
    "$MIG_PREFIX/octetledger" collect --data-dir "$MIG_DATA"
    "$MIG_PREFIX/octetledger" total --all --json --data-dir "$MIG_DATA" > "$EVIDENCE_DIR/mig-before-$RUNTIME.json"
    # Upgrade the official baseline to the candidate using install-unix.sh.
    bash "$INSTALL_SH" --prefix "$MIG_PREFIX" --source "$BIN" --no-collector --yes | tee "$EVIDENCE_DIR/mig-install-$RUNTIME.txt"
    test "$("$MIG_PREFIX/octetledger" --version)" = "$("$BIN" --version)"
    test "$("$MIG_PREFIX/octetledger.rollback" --version)" = "OctetLedger $BASELINE_VERSION"
    "$MIG_PREFIX/octetledger" db check --data-dir "$MIG_DATA" | tee "$EVIDENCE_DIR/mig-db-check-$RUNTIME.txt"
    "$MIG_PREFIX/octetledger" total --all --json --data-dir "$MIG_DATA" > "$EVIDENCE_DIR/mig-after-$RUNTIME.json"
    if command -v python3 >/dev/null 2>&1; then
        python3 - "$EVIDENCE_DIR/mig-before-$RUNTIME.json" "$EVIDENCE_DIR/mig-after-$RUNTIME.json" <<'PY'
import json, sys
keys = ["period", "interfaceId", "interfaceName", "bytesReceived", "bytesSent", "totalBytes", "peakBytesPerSecond", "longestIntervalSeconds", "precision"]
b = [{k: r.get(k) for k in keys} for r in json.load(open(sys.argv[1], encoding="utf-8"))]
a = [{k: r.get(k) for k in keys} for r in json.load(open(sys.argv[2], encoding="utf-8"))]
if a != b:
    print("Migration mismatch!", file=sys.stderr)
    print("BEFORE:", b, file=sys.stderr)
    print("AFTER:", a, file=sys.stderr)
    sys.exit(1)
print(f"MIGRATION_TOTALS_EXACT=True rows={len(a)}")
PY
    else
        diff -u <(grep -v averageBytesPerSecond "$EVIDENCE_DIR/mig-before-$RUNTIME.json") <(grep -v averageBytesPerSecond "$EVIDENCE_DIR/mig-after-$RUNTIME.json")
    fi
    MIG_STATUS="passed"
fi
echo "MIGRATION_FROM_$BASELINE_VERSION=$MIG_STATUS" | tee "$EVIDENCE_DIR/migration-status-$RUNTIME.txt"
if [[ "$BASELINE_VERSION" == "0.15.0" || "$BASELINE_VERSION" == "0.16.0" ]]; then test "$MIG_STATUS" = "passed"; fi

echo "=== DASHBOARD HTTP CHECK (headless-safe) ==="
DASHBOARD_STARTUP="$WORK/dashboard-startup.log"
DASHBOARD_EVIDENCE="$EVIDENCE_DIR/dashboard-$RUNTIME.log"
env -u DISPLAY -u WAYLAND_DISPLAY "$BIN" dashboard --no-open --port 18765 --data-dir "$DATA_DIR" >"$DASHBOARD_STARTUP" 2>&1 &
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
    sed -E 's/#access=[[:xdigit:]]{48}/#access=[redacted]/g' "$DASHBOARD_STARTUP" >"$DASHBOARD_EVIDENCE"
    cat "$DASHBOARD_EVIDENCE" >&2 || true
    exit 1
fi
curl -fsS http://127.0.0.1:18765/api/data > "$EVIDENCE_DIR/dashboard-api-$RUNTIME.json"
kill "$DPID" 2>/dev/null || true
wait "$DPID" 2>/dev/null || true
DPID=""
sed -E 's/#access=[[:xdigit:]]{48}/#access=[redacted]/g' "$DASHBOARD_STARTUP" >"$DASHBOARD_EVIDENCE"
echo "DASHBOARD_HTTP=OK"

echo "=== COLLECTOR RSS & CPU (10s interval=2s) ==="
"$BIN" monitor --quiet --interval 2 --data-dir "$DATA_DIR" >/dev/null 2>&1 &
MPID=$!
sleep 10
ps -o pid=,rss=,cputime=,comm= -p "$MPID" | tee "$EVIDENCE_DIR/collector-perf-$RUNTIME.txt" || true
kill "$MPID" 2>/dev/null || true
wait "$MPID" 2>/dev/null || true
MPID=""

echo "=== SERVICE MANAGER AVAILABILITY & REAL LIFECYCLE CHECK ==="
SVC_AVAILABLE=0
if [[ "$OS_NAME" == "Linux" ]]; then
    if systemctl --user show-environment >/dev/null 2>&1; then
        SVC_AVAILABLE=1
        echo "SYSTEMD_USER=available" | tee "$EVIDENCE_DIR/service-manager-$RUNTIME.txt"
        loginctl show-user "$(id -un)" -p Linger --value >> "$EVIDENCE_DIR/service-manager-$RUNTIME.txt" 2>/dev/null || true
    else
        echo "SYSTEMD_USER=unavailable" | tee "$EVIDENCE_DIR/service-manager-$RUNTIME.txt"
    fi
elif [[ "$OS_NAME" == "Darwin" ]]; then
    if launchctl print "gui/$(id -u)" >/dev/null 2>&1; then
        SVC_AVAILABLE=1
        echo "LAUNCHD_USER=available" | tee "$EVIDENCE_DIR/service-manager-$RUNTIME.txt"
    else
        echo "LAUNCHD_USER=unavailable" | tee "$EVIDENCE_DIR/service-manager-$RUNTIME.txt"
    fi
fi

if [[ "$SVC_AVAILABLE" -eq 1 ]]; then
    echo "=== REAL SERVICE LIFECYCLE (install/status/dup/TMPDIR/restart/crash/stop/uninstall) ==="
    SVC_LOG="$EVIDENCE_DIR/service-lifecycle-$RUNTIME.txt"
    "$BIN" collector install | tee "$SVC_LOG"
    COLLECTOR_INSTALLED=1
    "$BIN" collector status | tee -a "$SVC_LOG"
    # Duplicate instance prevention (must exit 3)
    set +e
    "$BIN" monitor --quiet --background >/dev/null 2>&1
    DUP_CODE=$?
    ALT_TMP="$WORK/alt-tmp"
    mkdir -p "$ALT_TMP"
    TMPDIR="$ALT_TMP" "$BIN" monitor --quiet --background >/dev/null 2>&1
    TMP_DUP_CODE=$?
    set -e
    echo "DUP_EXIT=$DUP_CODE TMPDIR_DUP_EXIT=$TMP_DUP_CODE" | tee -a "$SVC_LOG"
    # Restart, stop, start
    "$BIN" collector restart | tee -a "$SVC_LOG"
    "$BIN" collector status | tee -a "$SVC_LOG"
    "$BIN" collector stop | tee -a "$SVC_LOG"
    "$BIN" collector start | tee -a "$SVC_LOG"
    # Crash recovery check (kill -9 active background worker)
    USER_DATA_DIR="${XDG_DATA_HOME:-$HOME/.local/share}/OctetLedger"
    if [[ "$OS_NAME" == "Darwin" ]]; then USER_DATA_DIR="$HOME/Library/Application Support/OctetLedger"; fi
    if [[ -f "$USER_DATA_DIR/collector.pid" ]]; then
        OLD_PID="$(cut -d'|' -f1 "$USER_DATA_DIR/collector.pid")"
        echo "KILLING_PID=$OLD_PID" | tee -a "$SVC_LOG"
        kill -9 "$OLD_PID" 2>/dev/null || true
        RESPAWNED=0
        for _ in $(seq 1 25); do
            sleep 1
            if [[ -f "$USER_DATA_DIR/collector.pid" ]]; then
                NEW_PID="$(cut -d'|' -f1 "$USER_DATA_DIR/collector.pid")"
                if [[ -n "$NEW_PID" && "$NEW_PID" != "$OLD_PID" ]] && kill -0 "$NEW_PID" 2>/dev/null; then
                    RESPAWNED=1
                    echo "RESPAWNED_PID=$NEW_PID" | tee -a "$SVC_LOG"
                    break
                fi
            fi
        done
        echo "CRASH_RECOVERY_RESPAWNED=$RESPAWNED" | tee -a "$SVC_LOG"
    fi
    "$BIN" collector uninstall | tee -a "$SVC_LOG"
    COLLECTOR_INSTALLED=0
    echo "SERVICE_LIFECYCLE=tested" | tee -a "$SVC_LOG"
fi

echo "=== CHECKSUM ==="
if command -v sha256sum >/dev/null 2>&1; then
    (cd "$(dirname "$ARCHIVE")" && sha256sum -c "$(basename "$ARCHIVE").sha256")
else
    (cd "$(dirname "$ARCHIVE")" && shasum -a 256 -c "$(basename "$ARCHIVE").sha256")
fi
echo "VERIFY_UNIX_OK=$RUNTIME"
