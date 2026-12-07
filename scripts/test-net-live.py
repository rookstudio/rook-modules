#!/usr/bin/env python3
"""Live end-to-end smoke for the netplay sidecar.

Starts a local TCP echo server, hosts it with `rook-net host --admission`, joins
with a second sidecar, approves the pending endpoint through the loopback control
socket, proves the tunnel, forces a reconnect with the `drop` diagnostic, proves it
again, then kicks the endpoint and asserts the guest stops instead of retrying.

The sidecar uses iroh's public relays by default, so this script needs network
access. It is deliberately not part of the hermetic gate; run it manually:

    python3 scripts/test-net-live.py
    ROOK_NET=/path/to/rook-net python3 scripts/test-net-live.py

Exit code 0 means every assertion passed.
"""

from __future__ import annotations

import json
import os
import socket
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path


ROOT = Path(__file__).resolve().parent.parent
BINARY = Path(os.environ.get("ROOK_NET", ROOT / "net" / "target" / "release" / "rook-net"))
TIMEOUT = 60.0


def fail(message: str) -> "NoReturn":
    print(f"netplay live: {message}", file=sys.stderr)
    raise SystemExit(1)


def events(path: Path) -> list[dict]:
    try:
        return [
            json.loads(line)
            for line in path.read_text().splitlines()
            if line.strip()
        ]
    except (FileNotFoundError, json.JSONDecodeError):
        return []


def wait_event(path: Path, name: str, process: subprocess.Popen, timeout: float = TIMEOUT) -> dict:
    deadline = time.time() + timeout
    while time.time() < deadline:
        for event in events(path):
            if event.get("event") == name:
                return event
        if process.poll() is not None:
            fail(f"{process.args[0]} exited before '{name}' with {process.returncode}")
        time.sleep(0.1)
    fail(f"no '{name}' event within {timeout:0} seconds")


def wait_reconnected(path: Path, process: subprocess.Popen, timeout: float = 30.0) -> dict:
    return wait_event(path, "reconnected", process, timeout)


def control(port: int, token: str, command: dict) -> dict:
    with socket.create_connection(("127.0.0.1", port), timeout=5) as stream:
        stream.sendall(
            f"ROOKCTL1 {token}\n{json.dumps(command, separators=(',', ':'))}\n".encode()
        )
        data = b""
        while not data.endswith(b"\n"):
            chunk = stream.recv(4096)
            if not chunk:
                break
            data += chunk
    if not data:
        fail("control socket closed without an answer")
    try:
        return json.loads(data)
    except json.JSONDecodeError as error:
        fail(f"control answer is not JSON: {data!r} ({error})")


def echo_once(port: int, payload: bytes) -> bytes:
    with socket.create_connection(("127.0.0.1", port), timeout=10) as stream:
        stream.sendall(payload)
        return stream.recv(4096)


def start_echo() -> tuple[socket.socket, int]:
    listener = socket.socket()
    listener.bind(("127.0.0.1", 0))
    listener.listen(8)
    port = listener.getsockname()[1]

    def serve() -> None:
        while True:
            try:
                client, _ = listener.accept()
            except OSError:
                return

            def loop(stream: socket.socket) -> None:
                try:
                    while True:
                        data = stream.recv(65536)
                        if not data:
                            break
                        stream.sendall(data)
                finally:
                    stream.close()

            threading.Thread(target=loop, args=(client,), daemon=True).start()

    threading.Thread(target=serve, daemon=True).start()
    return listener, port


def main() -> None:
    if not BINARY.is_file():
        fail(f"sidecar not found at {BINARY}; set ROOK_NET or run scripts/build-net.sh")

    token = "live-" + os.urandom(16).hex()
    control_token = "ctl-" + os.urandom(16).hex()
    environment = dict(os.environ, ROOK_NET_TOKEN=token, ROOK_NET_CONTROL_TOKEN=control_token)
    echo_listener, game_port = start_echo()
    work = Path(tempfile.mkdtemp(prefix="rook-net-live-"))
    host_out = work / "host.out"
    join_out = work / "join.out"
    host = join = None
    try:
        with host_out.open("w+") as output:
            host = subprocess.Popen(
                [
                    str(BINARY),
                    "host",
                    "--port",
                    str(game_port),
                    "--ttl",
                    "120",
                    "--stats-interval",
                    "1",
                    "--admission",
                ],
                env=environment,
                stdout=output,
                stderr=subprocess.DEVNULL,
                text=True,
            )
        hosting = wait_event(host_out, "hosting", host)
        if hosting.get("admission") != "prompt":
            fail(f"host did not enable admission: {hosting.get('admission')!r}")
        port = hosting.get("controlPort")
        if not isinstance(port, int) or not 1 <= port <= 65535:
            fail(f"host did not advertise a usable control port: {port!r}")

        with join_out.open("w+") as output:
            join = subprocess.Popen(
                [
                    str(BINARY),
                    "join",
                    "--ticket",
                    hosting["ticket"],
                    "--local-port",
                    "0",
                    "--ttl",
                    "120",
                    "--stats-interval",
                    "1",
                ],
                env=environment,
                stdout=output,
                stderr=subprocess.DEVNULL,
                text=True,
            )

        request = wait_event(host_out, "admission-request", host)
        pending = control(port, control_token, {"command": "list"})
        if not pending.get("ok") or pending.get("admission") != "prompt":
            fail(f"control list did not report prompt admission: {pending}")
        peers = pending.get("peers") or []
        if not any(peer.get("id") == request["id"] and peer.get("state") == "pending" for peer in peers):
            fail(f"pending endpoint is missing from control list: {peers}")

        approved = control(port, control_token, {"command": "approve", "guest": request["id"]})
        if not approved.get("ok"):
            fail(f"approve failed: {approved}")
        joined = wait_event(join_out, "joined", join)
        first = echo_once(joined["localPort"], b"live-one")
        if first != b"live-one":
            fail(f"first tunnel echo mismatch: {first!r}")

        dropped = control(port, control_token, {"command": "drop", "guest": request["id"]})
        if not dropped.get("ok"):
            fail(f"drop failed: {dropped}")
        wait_reconnected(join_out, join)
        deadline = time.time() + 15
        second = b""
        while time.time() < deadline:
            try:
                second = echo_once(joined["localPort"], b"live-two")
                if second == b"live-two":
                    break
            except OSError:
                pass
            time.sleep(0.2)
        if second != b"live-two":
            fail(f"second tunnel echo mismatch after reconnect: {second!r}")

        deadline = time.time() + 10
        while time.time() < deadline:
            stats = [event for event in events(join_out) if event.get("event") == "stats"]
            if stats and stats[-1].get("reconnects", 0) >= 1 and stats[-1].get("state") == "connected":
                break
            time.sleep(0.2)
        else:
            fail(f"stats never reported a connected reconnected link: {stats[-1] if stats else None}")

        kicked = control(port, control_token, {"command": "kick", "guest": request["id"]})
        if not kicked.get("ok"):
            fail(f"kick failed: {kicked}")
        deadline = time.time() + 20
        while time.time() < deadline and join.poll() is None:
            time.sleep(0.2)
        if join.poll() is None:
            fail("guest did not stop after a kick")
        names = [event.get("event") for event in events(join_out)]
        if "reconnect-denied" not in names:
            fail(f"guest did not report reconnect-denied: {names}")
        denied = control(port, control_token, {"command": "list"})
        if not any(peer.get("id") == request["id"] and peer.get("state") == "denied"
                   and peer.get("connected") is False for peer in denied.get("peers") or []):
            fail(f"denied endpoint is not listed as denied/disconnected: {denied}")

        print("NETPLAY LIVE OK: admission, drop/reconnect, echo, kick and denial")
    finally:
        for process in (join, host):
            if process is not None and process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    process.kill()
        echo_listener.close()


if __name__ == "__main__":
    main()
