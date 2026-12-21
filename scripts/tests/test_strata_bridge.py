"""Protocol checks for the embedded Linux Strata bridge. No GPU or upstream downloads."""

import errno
import importlib.util
import os
import socket
import sys
import threading
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

_spec = importlib.util.spec_from_file_location("strata_bridge", Path(__file__).parents[1] / "strata" / "bridge.py")
if _spec is None or _spec.loader is None:
    raise ImportError("cannot read the embedded Strata bridge")
bridge = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(bridge)


class StrataBridgeTests(unittest.TestCase):
    def test_control_identity_context_and_capabilities_must_agree(self):
        health = {
            "service": "strata",
            "status": "ok",
            "loaded": True,
            "model": "xe-q4",
            "max_context": 4096,
            "images": False,
        }
        models = {"data": [{"id": "xe-q4", "max_model_len": 4096}]}
        owner = {"id": "live", "server": "strata", "state": "ready"}
        active = {"id": "xe-q4", "loaded": True, "context": 4096, "vision": False}
        responses = {"/health": health, "/v1/models": models, "/v1/telemetry": {"instance": owner, "model": active}}

        with patch.object(bridge, "read_status", side_effect=lambda _, path: responses[path]):
            bridge.verify_status(4567, "live", "xe-q4", 4096)
            for record, field, value in (
                (health, "images", True),
                (owner, "id", "old"),
                (active, "loaded", False),
                (active, "context", 2048),
            ):
                with self.subTest(field=field), patch.dict(record, {field: value}), self.assertRaises(RuntimeError):
                    bridge.verify_status(4567, "live", "xe-q4", 4096)

    @unittest.skipUnless(sys.platform == "linux", "Linux /proc and SO_PEERCRED required")
    def test_rejects_non_chat_requests_before_connecting(self):
        for method in (b"GET /health", b"POST /admin", b"POST /v1/chat/completions/other"):
            left, right = socket.socketpair()
            with left, right, patch.object(bridge.socket, "create_connection") as connect:
                left.sendall(method + b" HTTP/1.1\r\nHost: localhost\r\n\r\n")
                left.shutdown(socket.SHUT_WR)
                bridge.relay(right, 4321, 0)
                connect.assert_not_called()

    @unittest.skipUnless(sys.platform == "linux", "Linux sockets required")
    def test_half_closed_request_still_receives_response(self):
        downstream, client = socket.socketpair()
        control, upstream = socket.socketpair()
        stop, other = socket.socketpair()
        with downstream, client, control, upstream, stop, other:
            select_ready = bridge.select.select

            def wait(readers, writers, errors, timeout):
                return select_ready([stop if r == 0 else r for r in readers], writers, errors, 2)

            with patch.object(bridge.select, "select", wait):
                worker = threading.Thread(target=bridge.relay_chat, args=(client, control, stop.fileno()), daemon=True)
                worker.start()
                upstream.settimeout(3)
                downstream.settimeout(3)
                downstream.sendall(b"Connection: close\r\nContent-Length: 2\r\n\r\n{}")
                downstream.shutdown(socket.SHUT_WR)
                request = bytearray()
                while chunk := upstream.recv(4096):
                    request.extend(chunk)
                self.assertEqual(request.count(b"Connection: close"), 1)
                self.assertTrue(request.endswith(b"{}"))
                upstream.sendall(b"response")
                upstream.shutdown(socket.SHUT_WR)
                self.assertEqual(downstream.recv(20), b"response")
                worker.join(3)
                self.assertFalse(worker.is_alive())

    def test_half_close_after_control_exit_does_not_stop_the_server(self):
        client, control = Mock(spec=socket.socket), Mock(spec=socket.socket)
        client.recv.return_value = control.recv.return_value = b""
        control.shutdown.side_effect = OSError(errno.ENOTCONN, "already closed")
        control.send.return_value = len(bridge.CHAT)
        events = [([], [control], []), ([client], [], []), ([control], [], [])]
        with patch.object(bridge.select, "select", side_effect=events):
            bridge.relay_chat(client, control, 7)
        control.shutdown.assert_called_once_with(socket.SHUT_WR)
        control.recv.assert_called_once()

    @unittest.skipUnless(sys.platform == "linux", "Linux /proc required")
    def test_only_listener_must_be_owned_by_the_expected_process(self):
        with socket.socket() as test:
            test.bind(("127.0.0.1", 0))
            test.listen(1)
            address, port = test.getsockname()
            self.assertEqual(address, "127.0.0.1")
            fd_dir = f"/proc/{os.getpid()}/fd"
            link = os.readlink(f"{fd_dir}/{test.fileno()}")
            inode = link.removeprefix("socket:[").removesuffix("]")
            table = f"sl\n 0: 0100007F:{port:04X} 0 0A 0 0 0 0 0 {inode}\n"
            with patch.object(bridge.Path, "read_text", lambda path: table if path.name == "tcp" else "sl\n"):
                self.assertEqual(bridge.listener(os.getpid(), port), inode)
                with self.assertRaises(RuntimeError):
                    bridge.listener(os.getpid(), port + 1)
                with patch.object(bridge.Path, "iterdir", return_value=iter(())), self.assertRaises(RuntimeError):
                    bridge.listener(os.getpid(), port)


if __name__ == "__main__":
    unittest.main()
