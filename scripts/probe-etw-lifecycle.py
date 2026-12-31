"""Inspect ETW ownership and recovery using only captures created by this Windows test."""

import argparse
import json
import re
import subprocess
import tempfile
import time
from pathlib import Path


def call(executable, directory, *arguments):
    return subprocess.run(
        [executable, "--data-dir", directory, "apps", *arguments],
        capture_output=True, text=True, timeout=15,
    )


def sessions():
    query = subprocess.run(["logman", "query", "-ets"], capture_output=True, text=True, timeout=15)
    if query.returncode & 0xFFFFFFFF == 0x80071068:  # logman with no active ETW consumers on ARM64
        return set()
    query.check_returncode()
    return set(re.findall(r"(?im)^\s*(OctetLedger-Applications-\d+-[0-9a-f]{32})\s+", query.stdout))


def own_session(process, before):
    deadline = time.monotonic() + 12
    while time.monotonic() < deadline:
        candidates = [name for name in sessions() - before if name.startswith(f"OctetLedger-Applications-{process.pid}-")]
        if len(candidates) == 1:
            return candidates[0]
        if process.poll() is not None:
            output, error = process.communicate()
            raise RuntimeError(f"Capture did not start ({process.returncode}): {output} {error}")
        time.sleep(0.2)
    raise RuntimeError("Could not identify the ETW session of the test process.")


def start(executable, directory):
    return subprocess.Popen(
        [executable, "--data-dir", directory, "apps", "monitor", "--seconds", "35"],
        stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True,
    )


def graceful(executable, directory, process):
    stop = call(executable, directory, "stop")
    stop.check_returncode()
    output, error = process.communicate(timeout=15)
    if process.returncode:
        raise RuntimeError(f"Capture did not stop cleanly: {output} {error}")


def native_probe(executable):
    with tempfile.TemporaryDirectory(prefix="octetledger-etw-m2-") as directory:
        first_dir = str(Path(directory) / "first")
        second_dir = str(Path(directory) / "second")
        initial = sessions()
        processes = []
        owned = set()
        try:
            first = start(executable, first_dir)
            processes.append(first)
            first_name = own_session(first, initial)
            owned.add(first_name)
            denied = call(executable, first_dir, "monitor", "--seconds", "1")
            assert denied.returncode == 1 and "already being captured" in denied.stderr, denied.stderr

            second = start(executable, second_dir)
            processes.append(second)
            second_name = own_session(second, initial)
            owned.add(second_name)
            assert first_name in sessions(), "Another profile replaced the first capture."
            graceful(executable, second_dir, second)
            active = sessions()
            assert first_name in active and second_name not in active, "Graceful stop affected a separate session."

            neighbor = start(executable, second_dir)
            processes.append(neighbor)
            neighbor_name = own_session(neighbor, initial)
            owned.add(neighbor_name)
            first.kill()
            first.communicate(timeout=10)
            residual = first_name in sessions()
            replacement = start(executable, first_dir)
            processes.append(replacement)
            replacement_name = own_session(replacement, initial)
            owned.add(replacement_name)
            recovered = first_name not in sessions()
            assert recovered, "The interrupted capture's session was not recovered."
            assert neighbor_name in sessions(), "Recovery stopped the separate profile's session."
            graceful(executable, first_dir, replacement)
            graceful(executable, second_dir, neighbor)
            assert replacement_name not in sessions(), "Restarted capture leaked its ETW session."
            assert json.loads(call(executable, first_dir, "status", "--json").stdout)["running"] is False
            print(json.dumps({
                "sameProfileRejected": True,
                "separateProfileUnaffected": True,
                "gracefulStopReleasedSession": True,
                "restartAfterKill": True,
                "residualAfterKill": residual,
                "residualGoneOnRestart": recovered,
            }))
        finally:
            for process in processes:
                if process.poll() is None:
                    process.kill()
                    process.communicate(timeout=10)
            # These names were discovered immediately after starting our own newly allocated PIDs.
            for name in owned & sessions():
                subprocess.run(["logman", "stop", name, "-ets"], capture_output=True, timeout=15, check=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("executable", type=lambda value: str(Path(value).resolve(strict=True)))
    native_probe(parser.parse_args().executable)
