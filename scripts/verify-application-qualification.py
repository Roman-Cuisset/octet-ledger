"""Verify a packaged candidate on its native platform with disposable SQLite profiles."""

import argparse
import csv
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import platform
import runpy
import socket
import sqlite3
import statistics
import subprocess
import sys
import tarfile
import tempfile
import time
import urllib.request
import zipfile
from datetime import datetime, timezone
from contextlib import closing


SPEC = importlib.util.spec_from_file_location("traffic_probe", Path(__file__).with_name("probe-app-traffic.py"))
TRAFFIC = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(TRAFFIC)


def sha256(file):
    with file.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def extract_executable(archive, runtime, destination):
    leaf = "octetledger.exe" if runtime.startswith("win-") else "octetledger"
    if archive.suffix == ".zip":
        with zipfile.ZipFile(archive) as package:
            (entry,) = [name for name in package.namelist() if Path(name).name == leaf and not name.endswith("/")]
            destination.write_bytes(package.read(entry))
    else:
        with tarfile.open(archive) as package:
            (entry,) = [member for member in package if Path(member.name).name == leaf and member.isfile()]
            with package.extractfile(entry) as stream:
                destination.write_bytes(stream.read())
    if os.name != "nt":
        destination.chmod(0o700)


def read_native_architecture(file, runtime):
    with file.open("rb") as stream:
        header = stream.read(64)
        if runtime.startswith("win-") and header[:2] == b"MZ":
            stream.seek(int.from_bytes(header[60:64], "little"))
            pe = stream.read(6)
            assert pe[:4] == b"PE\0\0", "Expected a PE executable."
            return {0x8664: "x64", 0xAA64: "arm64"}[int.from_bytes(pe[4:6], "little")]
        if runtime.startswith("linux-") and header[:6] == b"\x7fELF\x02\x01":
            return {62: "x64", 183: "arm64"}[int.from_bytes(header[18:20], "little")]
        if runtime.startswith("osx-") and header[:4] == b"\xcf\xfa\xed\xfe":
            return {0x01000007: "x64", 0x0100000C: "arm64"}[int.from_bytes(header[4:8], "little")]
        raise RuntimeError("The executable did not have the expected native file format.")


def run(executable, profile, *arguments, expected=0):
    command = [str(executable), "--data-dir", str(profile), *arguments]
    result = subprocess.run(command, capture_output=True, timeout=35, encoding="utf-8", errors="replace")
    if result.returncode != expected:
        raise RuntimeError(f"{' '.join(arguments)} exited with {result.returncode}: {result.stdout} {result.stderr}")
    return result.stdout.strip()


def capture_workload(candidate, profile, script, workers=10):
    def child_cpu():
        if os.name == "nt":
            return None
        import resource
        measured = resource.getrusage(resource.RUSAGE_CHILDREN)
        return measured.ru_utime + measured.ru_stime

    capture = subprocess.Popen(
        [str(candidate), "--data-dir", str(profile), "apps", "monitor", "--seconds", "30"],
        stdout=subprocess.PIPE, stderr=subprocess.PIPE,
    )
    start = time.monotonic()
    children = []
    resident_kib = None
    before_cpu = child_cpu()
    try:
        for _ in range(workers):
            children.append(subprocess.Popen([
                sys.executable, "-c",
                "import runpy,socket,sys; runpy.run_path(sys.argv[1])['exercise_tcp'](socket.AF_INET,'127.0.0.1')",
                str(script),
            ], stdout=subprocess.DEVNULL, stderr=subprocess.PIPE))
        time.sleep(3)
        if os.name != "nt":
            sample = subprocess.run(["ps", "-o", "rss=", "-p", str(capture.pid)], capture_output=True, text=True, timeout=8)
            if sample.returncode == 0 and sample.stdout.strip().isdigit():
                resident_kib = int(sample.stdout.strip())
        for child in children:
            _, error = child.communicate(timeout=20)
            if child.returncode:
                raise RuntimeError(f"Traffic child failed: {error}")
        if capture.poll() is None:
            run(candidate, profile, "apps", "stop")
        output, errors = capture.communicate(timeout=20)
        assert capture.returncode == 0, (output, errors)
    finally:
        for process in [*children, capture]:
            if process.poll() is None:
                process.kill()
                process.communicate(timeout=10)
    after_cpu = child_cpu()
    return {
        "nativeTrafficProcesses": workers,
        "generatedPayloadPerDirection": workers * 75 * 32768 * 2,
        "wallSeconds": round(time.monotonic() - start, 2),
        "collectorResidentKiB": resident_kib,
        "combinedChildrenCpuSeconds": round(after_cpu - before_cpu, 3) if before_cpu is not None else None,
    }


def fetch_stable(runtime, directory, version, package_directory):
    extension = "zip" if runtime.startswith("win-") else "tar.gz"
    name = f"OctetLedger-{version}-{runtime}.{extension}"
    base = f"https://github.com/Roman-Cuisset/octet-ledger/releases/download/v{version}/"
    package = package_directory / name
    checksum = package.with_name(name + ".sha256")
    if package.is_file() and checksum.is_file():
        expected = checksum.read_text(encoding="ascii").split()[0].lower()
    else:
        package = directory / name
        with urllib.request.urlopen(base + name + ".sha256", timeout=35) as response:
            expected = response.read(512).decode("ascii").split()[0].lower()
        with urllib.request.urlopen(base + name, timeout=60) as response, package.open("xb") as output:
            while block := response.read(1024 * 1024):
                output.write(block)
    assert sha256(package) == expected, "The stable release checksum differs."
    target = directory / ("stable.exe" if os.name == "nt" else "stable")
    extract_executable(package, runtime, target)
    return target


def verify_profile(candidate, stable, profile, stable_version):
    assert run(stable, profile, "--version") == f"OctetLedger {stable_version}"
    run(stable, profile, "collect")
    primary = profile / "octetledger.db"
    history = profile / "octetledger-apps.db"
    assert not history.exists(), "The sidecar was created while capture was disabled."
    hour = datetime.now(timezone.utc).replace(minute=0, second=0, microsecond=0)
    with closing(sqlite3.connect(primary)) as connection, connection:
        legacy_name = '=1+1, "Éditeur 日本"'
        connection.execute("INSERT INTO application_traffic_hour VALUES (?,?,?,?)",
                           (legacy_name, hour.strftime("%Y-%m-%dT%H:%M:%S.0000000+00:00"), 100, 50))
    old_totals = json.loads(run(stable, profile, "total", "--all", "--json"))
    assert json.loads(run(candidate, profile, "total", "--all", "--json")) == old_totals
    # Global commands initialize v7 and can rewrite its existing application_id pragma.
    # Measure file identity after that upgrade path, immediately before app-only commands.
    old_hash = sha256(primary)
    assert json.loads(run(candidate, profile, "apps", "status", "--json"))["running"] is False
    assert run(candidate, profile, "apps", "database", "check").endswith("has not been created.")
    run(candidate, profile, "apps", "top", "--count", "0", expected=2)
    csv_rows = list(csv.DictReader(io.StringIO(run(candidate, profile, "apps", "top", "--format", "csv"))))
    assert csv_rows[0]["application"] == "'" + legacy_name, "CSV lost Unicode or exposed a spreadsheet formula."
    assert not history.exists(), "Historical reads created the sidecar."

    workload = capture_workload(candidate, profile, Path(__file__).with_name("probe-app-traffic.py"))
    assert sha256(primary) == old_hash, "Application capture modified the interface database."
    if os.name != "nt":
        assert history.stat().st_mode & 0o777 == 0o600, "Application database is readable by other accounts."
    with closing(sqlite3.connect(history)) as connection:
        assert connection.execute("PRAGMA application_id").fetchone()[0] == 0x4F4C4150
        assert connection.execute("PRAGMA user_version").fetchone()[0] == 1
        batches = connection.execute("SELECT COUNT(*) FROM capture_batch").fetchone()[0]
    candidates = json.loads(run(candidate, profile, "apps", "top", "--format", "json"))["applications"]
    assert any(row["scope"] != "processTcpUdpPayload" or row["mechanism"] != "windows-etw-legacy" for row in candidates)
    assert len(candidates) >= 2, "The live capture did not add history alongside the legacy record."

    backups = profile.parent / "profile-snapshots"
    run(candidate, profile, "database", "backup-profile", str(backups))
    assert {file.name for file in backups.iterdir()} == {primary.name, history.name}
    assert run(candidate, profile, "apps", "database", "check", str(backups / history.name)).endswith("OK")
    other = profile.parent / "restored profile"
    run(candidate, other, "apps", "database", "restore", str(backups / history.name))
    assert run(candidate, other, "apps", "database", "check").endswith("OK")
    assert not (other / primary.name).exists(), "Restoring OLAP unexpectedly created an interface database."
    new_hash = sha256(history)
    primary_before_stable_reopen = sha256(primary)
    assert run(stable, profile, "db", "check").endswith("OK")
    assert sha256(primary) == primary_before_stable_reopen and sha256(history) == new_hash, "The stable executable changed stored histories."
    assert json.loads(run(stable, profile, "total", "--all", "--json")) == old_totals
    assert run(candidate, profile, "apps", "database", "check").endswith("OK")
    assert json.loads(run(candidate, profile, "apps", "top", "--format", "json"))["applications"] == candidates

    broken = profile.parent / "broken profile"
    broken.mkdir()
    for name in ("octetledger.db", "octetledger-apps.db", "settings.json"):
        (broken / name).write_text("deliberately invalid")
    samples = []
    for binary in (stable, candidate):
        laps = []
        for _ in range(3):
            before = time.perf_counter()
            version = run(binary, broken, "--version")
            laps.append(round((time.perf_counter() - before) * 1000, 2))
        samples.append({"version": version, "milliseconds": laps, "medianMs": statistics.median(laps)})
    (other / history.name).write_text("deliberately invalid")
    run(candidate, other, "apps", "database", "check", expected=1)
    run(candidate, other, "collect")
    assert run(candidate, other, "db", "check").endswith("OK")
    return {
        "nativeWorkload": workload,
        "applicationDbBytes": history.stat().st_size,
        "coverageRows": batches,
        "legacyHistoryRows": len(csv_rows),
        "mainHashPreserved": True,
        "stableReopenPreservedBothDatabases": True,
        "independentBackupAndRestore": True,
        "corruptApplicationDatabaseDidNotBlockInterfaceCollection": True,
        "startupWithCorruptProfile": samples,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("candidate_archive", type=Path)
    parser.add_argument("runtime")
    parser.add_argument("evidence", type=Path)
    parser.add_argument("--all-protocols", action="store_true")
    parser.add_argument("--stable-version", choices=("0.15.0", "0.16.0"), default="0.15.0")
    parser.add_argument("--stable-packages", type=Path, default=Path("artifacts/stable-release"))
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="octetledger-m2-package-") as temp:
        directory = Path(temp)
        candidate = directory / ("octetledger.exe" if os.name == "nt" else "octetledger")
        extract_executable(args.candidate_archive, args.runtime, candidate)
        expected_arch = args.runtime.split("-")[1]
        machine_arch = {"amd64": "x64", "x86_64": "x64", "arm64": "arm64", "aarch64": "arm64"}[platform.machine().lower()]
        assert read_native_architecture(candidate, args.runtime) == expected_arch == machine_arch
        stable = fetch_stable(args.runtime, directory, args.stable_version, args.stable_packages)
        result = verify_profile(candidate, stable, directory / "isolated profile", args.stable_version)
        if args.stable_version == "0.16.0":
            analytics = runpy.run_path(str(Path(__file__).with_name("verify-analytics-qualification.py")))
            result["analytics"] = analytics["verify"](candidate, stable, directory, run, sha256)
        result.update(runtime=args.runtime, architecture=machine_arch, packageSha256=sha256(args.candidate_archive))
        args.evidence.parent.mkdir(parents=True, exist_ok=True)
        args.evidence.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
        print(json.dumps(result), flush=True)
        if args.all_protocols:
            TRAFFIC.run(str(candidate), socket.AF_INET6, "::1", "tcp")
            if not args.runtime.startswith("linux-"):
                TRAFFIC.run(str(candidate), socket.AF_INET, "127.0.0.1", "udp")
                TRAFFIC.run(str(candidate), socket.AF_INET6, "::1", "udp")


if __name__ == "__main__":
    main()
