"""Exercise the shipped C ABI with real local sockets; no third-party packages.

Run after cargo build --release: python tests/core_smoke.py
No internet, administrator privileges or system network changes are required.
"""
import ctypes
import json
import os
import pathlib
import socket
import ssl
import sys
import threading
import time
import unittest
from concurrent.futures import ThreadPoolExecutor
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

ROOT = pathlib.Path(__file__).resolve().parents[1]
LIBRARY_NAME = "netwatch_core.dll" if sys.platform == "win32" else "libnetwatch_core.so"
BUILD_DIR = pathlib.Path(os.environ.get("CARGO_TARGET_DIR", ROOT / "rust-core" / "target"))
LIBRARY = pathlib.Path(os.environ.get("NETWATCH_CORE_LIBRARY", BUILD_DIR / "release" / LIBRARY_NAME))
native = ctypes.CDLL(str(LIBRARY.resolve()))
native.nw_call.argtypes = [ctypes.c_char_p]
native.nw_call.restype = ctypes.c_void_p
native.nw_free.argtypes = [ctypes.c_void_p]
native.nw_free.restype = None


def raw_call(raw):
    pointer = native.nw_call(raw)
    if not pointer:
        raise AssertionError("C ABI returned a null pointer")
    try:
        return json.loads(ctypes.string_at(pointer))
    finally:
        native.nw_free(pointer)


def call(action, **parameters):
    response = raw_call(json.dumps(dict(action=action, **parameters)).encode())
    if not response.get("ok"):
        raise RuntimeError(response.get("error", response))
    return response["result"]


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    entered_stall = threading.Event()
    release_stall = threading.Event()

    def log_message(self, *_):
        pass

    def handle(self):
        try:
            super().handle()
        except (ConnectionResetError, ConnectionAbortedError, BrokenPipeError):
            pass  # Expected when the client cancels or rejects the TLS certificate.

    def do_GET(self):
        path = self.path.split("?", 1)[0]
        if path == "/stall":
            self.entered_stall.set()
            self.release_stall.wait(8)
        if path == "/slow-head":
            time.sleep(0.3)
        if path in ("/redirect", "/loop"):
            self.send_response(302)
            self.send_header("Location", "/ok" if path == "/redirect" else "/loop")
            self.send_header("Content-Length", "0")
            self.end_headers()
            return
        body = b"local network diagnostic fixture"
        self.send_response(503 if path == "/unavailable" else 200)
        self.send_header("Content-Type", "text/plain")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        try:
            self.wfile.write(body)
        except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
            pass


class AbiTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        cls.server.daemon_threads = True
        cls.thread = threading.Thread(target=cls.server.serve_forever, daemon=True)
        cls.thread.start()
        cls.url = f"http://127.0.0.1:{cls.server.server_port}"
        cls.tls_server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        cls.tls_server.daemon_threads = True
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        context.load_cert_chain(ROOT / "tests/fixtures/localhost-cert.pem", ROOT / "tests/fixtures/localhost-key.pem")
        cls.tls_server.socket = context.wrap_socket(cls.tls_server.socket, server_side=True)
        cls.tls_thread = threading.Thread(target=cls.tls_server.serve_forever, daemon=True)
        cls.tls_thread.start()

    @classmethod
    def tearDownClass(cls):
        Handler.release_stall.set()
        cls.server.shutdown()
        cls.server.server_close()
        cls.tls_server.shutdown()
        cls.tls_server.server_close()

    def site(self, path, **kwargs):
        return call("site", url=self.url + path, timeout_ms=3000, id="site-smoke", **kwargs)

    def test_01_protocol_handles_bad_requests(self):
        self.assertFalse(raw_call(b"{")["ok"])
        self.assertFalse(raw_call(b'{"action":"not-an-operation"}')["ok"])
        self.assertIn("verdicts", call("info"))

    def test_02_http_has_real_stage_timings(self):
        result = self.site("/slow-head")["Basic"]
        self.assertTrue(result["Ok"], result)
        self.assertEqual(result["Status"], 200)
        self.assertGreaterEqual(result["TtfbMs"], 250)
        self.assertGreaterEqual(result["TotalMs"], result["TtfbMs"])
        self.assertLess(result["ConnectMs"], result["TtfbMs"])
        self.assertIsNone(result["TlsMs"])

    def test_03_relative_redirect(self):
        result = self.site("/redirect")
        self.assertTrue(result["Basic"]["Ok"], result)
        self.assertTrue(result["Redirects"])
        self.assertTrue(result["FinalUrl"].endswith("/ok"))

    def test_04_redirect_loop_is_bounded(self):
        start = time.monotonic()
        result = self.site("/loop")
        self.assertFalse(result["Basic"]["Ok"])
        self.assertLess(time.monotonic() - start, 4)

    def test_05_http_error_is_distinct_from_connect_failure(self):
        result = self.site("/unavailable")["Basic"]
        self.assertFalse(result["Ok"])
        self.assertEqual(result["Status"], 503)
        self.assertIn("HTTP", result["Stage"].upper())

    def test_06_sensitive_url_is_not_returned_for_logs(self):
        result = self.site("/ok?token=DO_NOT_LOG_QUERY#DO_NOT_LOG_FRAGMENT")
        raw = json.dumps(result)
        self.assertNotIn("DO_NOT_LOG_QUERY", raw)
        self.assertNotIn("DO_NOT_LOG_FRAGMENT", raw)

    def test_07_closed_port_identifies_tcp(self):
        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            port = sock.getsockname()[1]
        result = call("site", url=f"http://127.0.0.1:{port}/", timeout_ms=1000, id="refused")["Basic"]
        self.assertFalse(result["Ok"])
        self.assertIn("TCP", result["Stage"].upper())
        self.assertEqual(result["Status"], 0)

    def test_08_cancel_interrupts_stalled_request(self):
        Handler.entered_stall.clear()
        Handler.release_stall.clear()
        with ThreadPoolExecutor(max_workers=1) as pool:
            pending = pool.submit(call, "site", url=self.url + "/stall", timeout_ms=7000, id="cancel-smoke")
            self.assertTrue(Handler.entered_stall.wait(3), "Request never reached fixture")
            start = time.monotonic()
            call("cancel", id="cancel-smoke")
            try:
                result = pending.result(timeout=2)
                self.assertFalse(result["Basic"]["Ok"])
            except RuntimeError as error:
                self.assertTrue(str(error))
            finally:
                Handler.release_stall.set()
            self.assertLess(time.monotonic() - start, 2)

    def test_09_untrusted_certificate_is_rejected(self):
        result = call("site", url=f"https://127.0.0.1:{self.tls_server.server_port}/ok", timeout_ms=3000, id="tls-untrusted")
        self.assertFalse(result["Basic"]["Ok"])
        self.assertEqual(result["Basic"]["Stage"], "TLS")
        self.assertFalse(result["CertValid"])

    def test_10_trace_loopback_uses_real_system_command(self):
        result = call("trace", target="127.0.0.1", max_hops=3, id="trace-loopback")
        self.assertEqual(len(result), 1)
        self.assertEqual(result[0]["Hop"], 1)
        self.assertEqual(result[0]["Ip"], "127.0.0.1")
        self.assertTrue(result[0]["Responds"])
        self.assertEqual(result[0]["Role"], "цель")

    def test_11_ping_loopback_uses_real_system_command(self):
        result = call("ping", target="127.0.0.1", count=2, id="ping-loopback")
        self.assertEqual(result["Received"], 2, result)

    def test_12_ipv6_loopback_ping_and_trace(self):
        try:
            with socket.socket(socket.AF_INET6, socket.SOCK_STREAM) as sock:
                sock.bind(("::1", 0))
        except OSError as error:
            self.skipTest(f"IPv6 loopback is unavailable: {error}")
        ping = call("ping", target="::1", count=1, id="ping-v6")
        self.assertEqual(ping["Received"], 1, ping)
        path = call("trace", target="::1", max_hops=3, id="trace-v6")
        self.assertEqual(path[0]["Ip"], "::1", path)
        self.assertEqual(path[0]["Role"], "цель")

    def test_13_cancels_running_icmp_test(self):
        test_id = "cancel-running-ping"
        with ThreadPoolExecutor(max_workers=1) as pool:
            pending = pool.submit(call, "ping", target="127.0.0.1", count=150, id=test_id)
            deadline = time.monotonic() + 3
            while time.monotonic() < deadline:
                if any(event["id"] == test_id for event in call("poll")):
                    break
                time.sleep(0.02)
            else:
                call("cancel", id=test_id)
                self.fail("ICMP test did not start")
            self.assertTrue(call("cancel", id=test_id)["Cancelled"])
            result = pending.result(timeout=2)
            self.assertTrue(result["Cancelled"], result)
            self.assertLess(result["Sent"], 150, result)

    def test_14_timed_loopback_stability_completes(self):
        result = call("stability", target="127.0.0.1", icmp=True, seconds=2, id="timed-loopback")
        self.assertFalse(result["Cancelled"], result)
        self.assertGreaterEqual(result["ElapsedMs"], 1900, result)
        self.assertGreaterEqual(result["Received"], 1, result)
        self.assertEqual(result["Received"], result["Sent"], result)

    def test_15_stopping_continuous_stability_preserves_measurements(self):
        test_id = "continuous-loopback"
        with ThreadPoolExecutor(max_workers=1) as pool:
            pending = pool.submit(call, "stability", target="127.0.0.1",
                                  icmp=True, continuous=True, id=test_id)
            try:
                deadline = time.monotonic() + 3
                while time.monotonic() < deadline:
                    updates = [event["data"] for event in call("poll") if event["id"] == test_id]
                    if any(update["received"] > 0 for update in updates):
                        self.assertTrue(all(update["fraction"] is None for update in updates), updates)
                        break
                    time.sleep(0.02)
                else:
                    self.fail("Continuous test did not report a loopback response")
            finally:
                self.assertTrue(call("cancel", id=test_id)["Cancelled"])
            result = pending.result(timeout=2)
            self.assertTrue(result["Cancelled"], result)
            self.assertGreaterEqual(result["Received"], 1, result)
            self.assertEqual(result["Received"], result["Sent"], result)
            self.assertTrue(any(sample is not None for sample in result["Samples"]), result)


    def test_16_ipv6_only_rejects_v4_even_when_working(self):
        self.assertTrue(self.site("/ok")["Basic"]["Ok"])
        for action in ("ping", "trace", "stability"):
            with self.subTest(action=action), self.assertRaisesRegex(RuntimeError, "IPv6"):
                call(action, target="127.0.0.1", count=1, ipv6_only=True)
        refused = self.site("/ok", ipv6_only=True)["Basic"]
        self.assertFalse(refused["Ok"])
        self.assertIn("IPv6", refused["Error"])
        self.assertTrue(self.site("/ok", ipv6_only=False)["Basic"]["Ok"])

    def test_17_ipv6_only_allows_ipv6_and_relative_redirect(self):
        class V6Server(ThreadingHTTPServer):
            address_family = socket.AF_INET6

        try:
            server = V6Server(("::1", 0), Handler)
        except OSError as error:
            self.skipTest(f"IPv6 loopback is unavailable: {error}")
        with server:
            threading.Thread(target=server.serve_forever, daemon=True).start()
            try:
                url = f"http://[::1]:{server.server_port}/redirect"
                result = call("site", url=url, timeout_ms=3000, ipv6_only=True)
                self.assertTrue(result["Basic"]["Ok"], result)
                self.assertEqual(result["Basic"]["Ip"], "::1")
                self.assertTrue(result["FinalUrl"].endswith("/ok"))
            finally:
                server.shutdown()


if __name__ == "__main__":
    unittest.main(verbosity=2)
