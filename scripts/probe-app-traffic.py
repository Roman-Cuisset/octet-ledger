"""Probe the native app provider with deterministic local traffic and an isolated data directory."""

import argparse
import json
import os
from pathlib import Path
import platform
import socket
import subprocess
import tempfile
import time


def exercise_tcp(family, address):
    with socket.socket(family, socket.SOCK_STREAM) as listener:
        listener.bind((address, 0))
        listener.listen(1)
        with socket.socket(family, socket.SOCK_STREAM) as client:
            client.connect(listener.getsockname())
            with listener.accept()[0] as peer:
                client.settimeout(5)
                peer.settimeout(5)
                payload = b"x" * 32768
                # Span several counter samples with the same sockets.
                time.sleep(3)
                for _ in range(75):
                    client.sendall(payload)
                    receive(peer, len(payload))
                    peer.sendall(payload)
                    receive(client, len(payload))
                    time.sleep(0.06)
                time.sleep(2)


def receive(connection, size):
    while size:
        data = connection.recv(size)
        if not data:
            raise RuntimeError("Interrupted local TCP transfer.")
        size -= len(data)


def exercise_udp(family, address):
    with socket.socket(family, socket.SOCK_DGRAM) as peer, socket.socket(family, socket.SOCK_DGRAM) as client:
        peer.settimeout(5)
        peer.bind((address, 0))
        for _ in range(200):
            client.sendto(b"y" * 1024, peer.getsockname())
            if len(peer.recv(2048)) != 1024:
                raise RuntimeError("Interrupted local UDP transfer.")
            time.sleep(0.02)
        time.sleep(2)


def run(executable, family, address, protocol):
    with tempfile.TemporaryDirectory(prefix="octetledger-app-probe-") as directory:
        command = [executable, "--data-dir", directory, "apps"]

        def invoke(*arguments):
            result = subprocess.run(command + list(arguments), check=True, capture_output=True, text=True, timeout=20)
            return result.stdout.strip()

        capability = json.loads(invoke("capabilities", "--json"))["capability"]
        if capability["state"] != "available":
            raise RuntimeError(f"Provider unavailable: {capability}")
        monitor = subprocess.Popen(command + ["monitor", "--seconds", "18"],
                                   stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
        try:
            time.sleep(2)
            if protocol == "tcp":
                exercise_tcp(family, address)
            else:
                exercise_udp(family, address)
            if monitor.poll() is None:
                assert json.loads(invoke("status", "--json"))["running"], "Capture lock disappeared."
                invoke("stop")
            output, errors = monitor.communicate(timeout=20)
            if monitor.returncode != 0:
                raise RuntimeError(f"Capture exited with {monitor.returncode}\n{output}\n{errors}")
        finally:
            if monitor.poll() is None:
                monitor.terminate()
                monitor.wait(timeout=10)

        payload = json.loads(invoke("top", "--count", "100", "--format", "json"))
        matching = [row for row in payload["applications"]
                    if "python" in row["application"]["name"].lower()
                    and row["application"]["kind"] in ("executable", "processInstance")]
        if not matching:
            raise RuntimeError("No identified Python application was recorded.")
        rx = sum(row["bytesReceived"] for row in matching)
        tx = sum(row["bytesSent"] for row in matching)
        if min(rx, tx) < (65536 if protocol == "tcp" else 4096):
            raise RuntimeError(f"Observed byte counters are too small: RX={rx}, TX={tx}.")
        status = json.loads(invoke("status", "--json"))
        assert not status["running"], "Capture lock remained active."
        history = json.loads(invoke("history", "--id", matching[0]["application"]["id"], "--format", "json"))
        assert history["hours"], "No recorded hours for the identified application."
        assert invoke("top", "--format", "csv").startswith("application_id,application,")
        database = Path(directory) / "octetledger-apps.db"
        print(f"{platform.system()} {platform.machine()} {protocol} {address}: "
              f"{capability['platformMechanism']} RX={rx} TX={tx}; {database.stat().st_size} bytes SQLite", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("executable")
    parser.add_argument("--family", choices=("ipv4", "ipv6"), default="ipv4")
    parser.add_argument("--protocol", choices=("tcp", "udp"), default="tcp")
    args = parser.parse_args()
    family = socket.AF_INET6 if args.family == "ipv6" else socket.AF_INET
    address = "::1" if args.family == "ipv6" else "127.0.0.1"
    run(os.path.abspath(args.executable), family, address, args.protocol)
