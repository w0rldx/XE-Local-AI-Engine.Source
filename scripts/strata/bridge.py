"""Run in XE's private PID and network namespaces using the pinned Control interpreter."""

import contextlib
import http.client
import json
import os
import select
import socket
import struct
import subprocess
import sys
import time
from pathlib import Path
from typing import Any

PYTHON = "/ctrl/python/bin/python3.12"
ENGINE = "/eng/strata"
SOCKET = Path("/run/xe/engine.sock")
READY = Path("/scratch/ready.json")
CONFIG = Path("/scratch/config.json")
LOOPBACK = "127.0.0.1"
CHAT = b"POST /v1/chat/completions HTTP/1.1\r\n"


def require(condition: bool) -> None:
    if not condition:
        raise RuntimeError("Strata ownership or configuration mismatch")


def listener(pid: int, port: int) -> str:
    sockets = []
    for table in (Path("/proc/net/tcp"), Path("/proc/net/tcp6")):
        if table.exists():
            for line in table.read_text().splitlines()[1:]:
                row = line.split()
                if row[3] == "0A":
                    sockets.append((row[1], row[9]))
    require(len(sockets) == 1 and sockets[0][0] == f"0100007F:{port:04X}")
    inode = sockets[0][1]
    for descriptor in Path(f"/proc/{pid}/fd").iterdir():
        with contextlib.suppress(FileNotFoundError):
            if os.readlink(descriptor) == f"socket:[{inode}]":
                return inode
    raise RuntimeError("Unowned Strata listener")


def read_status(port: int, endpoint: str) -> dict[str, Any]:
    with contextlib.closing(http.client.HTTPConnection(LOOPBACK, port, timeout=10)) as client:
        client.request("GET", endpoint)
        response = client.getresponse()
        data = response.read(2_097_153)
        require(response.status == 200 and len(data) <= 2_097_152)
        return json.loads(data)


def verify_status(port: int, instance: str, model: str, context: int) -> None:
    health = read_status(port, "/health")
    require(health["service"] == "strata" and health["status"] == "ok" and health["loaded"] is True)
    require(health["max_context"] == context and health["model"] == model and health["images"] is False)
    models = read_status(port, "/v1/models")["data"]
    require(len(models) == 1 and models[0]["id"] == model and models[0]["max_model_len"] == context)
    telemetry = read_status(port, "/v1/telemetry")
    owner, active = telemetry["instance"], telemetry["model"]
    require(owner["server"] == "strata" and owner["state"] == "ready" and bool(instance) and owner["id"] == instance)
    require(
        active["id"] == model and active["loaded"] is True and active["context"] == context and not active["vision"]
    )


def native_pid(expected: list[str]) -> int:
    engines = []
    for process in Path("/proc").glob("[0-9]*"):
        with contextlib.suppress(FileNotFoundError, PermissionError):
            if (process / "exe").samefile(ENGINE):
                argv = (process / "cmdline").read_bytes().decode().rstrip("\0").split("\0")
                require(argv == [ENGINE, "--serve", *expected])
                engines.append(int(process.name))
    require(len(engines) == 1)
    return engines[0]


def relay(client: socket.socket, port: int, engine: int) -> None:
    # The pinned Control uses HTTP/1.0, always closing after a response. Do not reuse this socket.
    _, uid, _ = struct.unpack("3i", client.getsockopt(socket.SOL_SOCKET, socket.SO_PEERCRED, 12))
    require(uid == os.getuid())
    header = bytearray()
    deadline = time.monotonic() + 10
    while len(header) < len(CHAT):
        readable = select.select([client, 0, engine], [], [], max(0, deadline - time.monotonic()))[0]
        if not readable or 0 in readable or engine in readable:
            return
        part = client.recv(len(CHAT) - len(header))
        if not part:
            return
        header.extend(part)
    if header != CHAT:
        return
    with socket.create_connection((LOOPBACK, port), timeout=5) as control:
        relay_chat(client, control, engine)


def relay_chat(client: socket.socket, control: socket.socket, engine: int) -> None:
    client.setblocking(False)
    control.setblocking(False)
    pending = {control: CHAT, client: b""}
    allowance = {client: 32 << 20, control: 32 << 20}
    upstream = True
    while True:
        readers: list[socket.socket | int] = [0, engine]
        if not pending[client]:
            readers.append(control)
        if upstream and not pending[control]:
            readers.append(client)
        ready, writable, _ = select.select(readers, [sock for sock in pending if pending[sock]], [], 250)
        if 0 in ready or engine in ready or not (ready or writable):
            return
        for destination in writable:
            with contextlib.suppress(BlockingIOError):
                sent = destination.send(pending[destination])
                pending[destination] = pending[destination][sent:]
        for source in (control, client):
            if source not in ready:
                continue
            try:
                payload = source.recv(65536)
            except BlockingIOError:
                continue
            if not payload:
                if source is control:
                    return
                with contextlib.suppress(OSError):  # Control can finish before the client half-closes.
                    control.shutdown(socket.SHUT_WR)
                upstream = False
                continue
            allowance[source] -= len(payload)
            if allowance[source] < 0:
                raise ConnectionResetError("Strata message exceeded its byte limit")
            pending[client if source is control else control] = payload


def serve(server: subprocess.Popen[bytes], model: str, context: int, expected: list[str]) -> None:
    deadline = time.monotonic() + 180
    while not READY.exists():
        require(server.poll() is None and time.monotonic() < deadline)
        if select.select([sys.stdin], [], [], 0.1)[0]:
            return
    require(READY.is_file() and not READY.is_symlink() and READY.stat().st_size < 4096)
    record = json.loads(READY.read_bytes())
    require(record["pid"] == server.pid and os.path.samefile(f"/proc/{server.pid}/exe", PYTHON))
    require(record["model_id"] == model and record["bound_host"] == LOOPBACK and record["model_state"] == "ready")
    port = int(record["bound_port"])
    require(1024 <= port < 65536)
    inode = listener(server.pid, port)
    verify_status(port, record["instance_id"], model, context)
    engine = os.pidfd_open(native_pid(expected))
    try:
        require(listener(server.pid, port) == inode and server.poll() is None)
        with socket.socket(socket.AF_UNIX) as bridge:
            bridge.bind(str(SOCKET))
            bridge.listen(2)
            print(f"ready {model} {context}", flush=True)
            while server.poll() is None:
                readable, _, _ = select.select([bridge, sys.stdin, engine], [], [], 0.5)
                if sys.stdin in readable or engine in readable:
                    break
                if bridge in readable:
                    client, _ = bridge.accept()
                    with client:
                        require(server.poll() is None and listener(server.pid, port) == inode)
                        with contextlib.suppress(BrokenPipeError, ConnectionResetError, TimeoutError):
                            relay(client, port, engine)
    finally:
        os.close(engine)
        SOCKET.unlink(missing_ok=True)


def main() -> None:
    os.umask(0o077)
    require(not READY.exists() and not SOCKET.exists())
    require(len(Path("/proc/net/route").read_text().splitlines()) == 1)
    config = json.loads(Path("/launch.json").read_bytes())
    expected = list(config["args"])
    require(config["exe"] == ENGINE and "--native" in expected)
    context = int(expected[expected.index("--max-context") + 1])
    if "--mtp" in expected:
        # Control removes the disabled MTP switch when forming the native argv.
        index = expected.index("--mtp")
        require(expected[index + 1] == "0")
        del expected[index : index + 2]
    CONFIG.write_text(json.dumps(config))
    args = [
        PYTHON,
        "-s",
        "-B",
        "-E",
        "-u",
        "-m",
        "serve.server",
        "--config",
        str(CONFIG),
        "--engine",
        "strata",
        "--host",
        LOOPBACK,
        "--port",
        "0",
        "--strict-model",
        "--ready-file",
        str(READY),
        "--offline",
        "--parallel",
        "1",
        "--max-queue",
        "2",
        "--queue-timeout",
        "20",
        "--no-fit-max-tokens",
        "--shutdown-timeout",
        "4",
    ]
    with subprocess.Popen(
        args, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL
    ) as server:
        try:
            serve(server, config["model_name"], context, expected)
        finally:
            if server.poll() is None:
                server.terminate()
                try:
                    server.wait(timeout=12)
                except subprocess.TimeoutExpired:
                    server.kill()


if __name__ == "__main__":
    main()
