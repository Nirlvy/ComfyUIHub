"""Portable install checks with a local CONNECT listener and synthetic wheel data."""
from email.message import Message
import hashlib
from io import BytesIO
from pathlib import Path
import socketserver
import sys
import tempfile
import threading
import time
import unittest
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src/Backend"))
import bootstrap
import downloads
from workspace import manifest

URL = "https://files.pythonhosted.org/packages/ab/a.whl"
BODY = b"123456789"
SHA = hashlib.sha256(BODY).hexdigest()


class Data(BytesIO):
    def __init__(self, body, start=None):
        super().__init__(body)
        self.status = 206 if start is not None else 200
        self.headers = Message()
        self.headers["Content-Length"] = str(len(body))
        if start is not None:
            self.headers["Content-Range"] = f"bytes {start}-8/9"


class TransferChecks(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name).resolve()
        self.client = downloads.Downloads(self.root)
        self.target = self.root / "a.whl"
        self.part = self.root / "a.whl.part"

    def fetch(self):
        return self.client.fetch("demo", URL, SHA, self.target, len(BODY)).read_bytes()

    def test_source_limit_applies_to_announced_and_streamed_sizes(self):
        url = "https://codeload.github.com/org/repository/zip/revision"
        opener = Mock()
        oversized = Data(BODY)
        oversized.headers.replace_header("Content-Length", str(downloads.MAX_SOURCE_ARCHIVE + 1))
        opener.open.return_value = oversized
        with self.assertRaisesRegex(ValueError, "源码压缩包"):
            self.client.transfer("example", "GitHub", url, self.part, 0, opener)
        self.assertFalse(self.part.exists())
        unannounced = Data(BODY)
        del unannounced.headers["Content-Length"]
        opener.open.return_value = unannounced
        with patch.object(downloads, "MAX_SOURCE_ARCHIVE", len(BODY) - 1):
            with self.assertRaisesRegex(ValueError, "源码压缩包"):
                self.client.transfer("example", "GitHub", url, self.part, 0, opener)
        opener.open.return_value = Data(BODY)
        with patch.object(downloads, "MAX_SOURCE_ARCHIVE", len(BODY)):
            self.client.transfer("example", "GitHub", url, self.part, 0, opener)
        self.assertEqual(self.part.read_bytes(), BODY)

    def test_plugin_first_launch(self):
        (self.root / "venv").mkdir()
        plugin = self.root / "ComfyUI/custom_nodes/ComfyUI-Custom-Scripts"
        plugin.mkdir(parents=True)
        defaults = plugin / "pysssss.default.json"
        defaults.write_text("{}")
        source = plugin / "pysssss.py"
        source.write_text("pass")
        pristine = manifest(self.root)
        (plugin / "pysssss.json").write_text(defaults.read_text())
        self.assertEqual(manifest(self.root), pristine)
        source.write_text("changed")
        self.assertNotEqual(manifest(self.root), pristine)
        source.write_text("pass")
        defaults.write_text('{"new": true}')
        self.assertNotEqual(manifest(self.root), pristine)

    def test_locks(self):
        count = 0
        for py, spec in bootstrap.LOCK.items():
            for torch, devices in spec["torch"].items():
                for backend in devices:
                    resolved = bootstrap.resolve(py, torch, backend)
                    self.assertEqual(len(resolved), 87)
                    self.assertEqual(resolved["torch"]["version"], torch + "+" + backend)
                    for wheel in resolved.values():
                        self.assertGreater(wheel["size"], 0)
                        self.assertTrue(wheel["url"].startswith("https://"))
                        self.assertRegex(wheel["sha256"], r"^[0-9a-f]{64}$")
                    count += 1
        self.assertEqual(count, 14)
        self.assertRaises(ValueError, bootstrap.resolve, "3.13.17", "2.8.0", "cu130")
        self.assertEqual(list(downloads.sources(URL, "official")), [("官方", URL)])

    def test_extra_mirrors(self):
        custom = ["https://one.invalid/root/", "https://two.invalid", "https://two.invalid/"]
        roots = downloads.mirror_roots(custom)
        mirrors = list(downloads.sources(URL, "cn", roots, []))
        self.assertEqual(mirrors[:2], [("one.invalid", "https://one.invalid/root/packages/ab/a.whl"),
                                      ("two.invalid", "https://two.invalid/packages/ab/a.whl")])
        self.assertEqual(mirrors[-1], ("官方", URL))
        self.assertIn("TUNA", mirrors[-2][0])
        torch = "https://download-r2.pytorch.org/whl/cpu/torch%2Bcpu.whl"
        self.assertEqual(next(downloads.sources(torch, "cn", [], roots))[1], "https://one.invalid/root/cpu/torch%2Bcpu.whl")
        self.assertEqual(list(downloads.sources(torch, "official", roots, roots)), [("官方", torch)])
        for invalid in [["http://host"], ["https://a:b@host"], ["https://host/?token=t"], ["https://x #bad"], custom * 4]:
            self.assertRaises(ValueError, downloads.mirror_roots, invalid)

    @patch("downloads.build_opener")
    def test_resume_and_reuse(self, factory):
        self.part.write_bytes(BODY[:4])
        opener = factory.return_value
        opener.open.return_value = Data(BODY[4:], 4)
        self.assertEqual(self.fetch(), BODY)
        request = opener.open.call_args.args[0]
        self.assertEqual(request.headers["Range"], "bytes=4-")
        self.assertEqual(request.host, "mirrors.tuna.tsinghua.edu.cn")
        self.assertEqual(self.fetch(), BODY)
        self.assertEqual(opener.open.call_count, 1)
        self.assertFalse(self.part.exists())

    @patch("downloads.build_opener")
    def test_range_ignored(self, factory):
        self.part.write_bytes(b"bad")
        factory.return_value.open.return_value = Data(BODY)
        self.assertEqual(self.fetch(), BODY)

    @patch("downloads.build_opener")
    def test_bad_mirror(self, factory):
        opener = factory.return_value
        opener.open.side_effect = [Data(b"corrupted"), Data(b"corrupted"), Data(BODY)]
        self.assertEqual(self.fetch(), BODY)
        self.assertEqual(opener.open.call_args.args[0].full_url, URL)

    @patch("downloads.build_opener")
    def test_digest_mandatory(self, factory):
        self.client.mode = "official"
        factory.return_value.open.side_effect = [Data(b"corrupted"), Data(b"corrupted")]
        self.assertRaisesRegex(ValueError, "SHA-256", self.fetch)
        self.assertFalse(self.target.exists())
        self.assertFalse(self.part.exists())

    @patch("downloads.build_opener")
    def test_slow_mirror_keeps_prefix_for_direct_source(self, factory):
        client = self.client
        length = 6 * 1024**2
        block = 256 * 1024
        body = b"x" * length
        data = Data(body)
        more = Data(body[block:], block)
        more.headers.replace_header("Content-Range", f"bytes {block}-{length-1}/{length}")
        client.status = lambda *args: None
        factory.return_value.open.side_effect = [data, more]
        tick = iter([0, 0, 0, 18])
        with patch("downloads.time.monotonic", side_effect=lambda: next(tick, 19)):
            path = client.fetch("speed", URL, hashlib.sha256(body).hexdigest(), self.target, length)
        self.assertEqual(path.read_bytes(), body)
        request = factory.return_value.open.call_args.args[0]
        self.assertEqual(request.full_url, URL)
        self.assertEqual(request.headers["Range"], f"bytes={block}-")

    def test_control(self):
        session = downloads.Downloads(self.root, {"task": "a" * 32})
        session.control.write_text("pause")
        worker = threading.Thread(target=session.checkpoint, daemon=True)
        worker.start()
        time.sleep(.1)
        self.assertTrue(worker.is_alive())
        session.control.write_text("resume")
        worker.join(3)
        self.assertFalse(worker.is_alive())
        session.control.write_text("cancel")
        self.assertRaises(downloads.Cancelled, session.checkpoint)

    def test_custom_proxy(self):
        lines = []

        class Reject(socketserver.StreamRequestHandler):
            def handle(self):
                lines.append(self.rfile.readline())
                self.wfile.write(b"HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n")

        self.assertEqual(downloads.proxy_config(""), {})
        self.assertIsNone(downloads.proxy_config("system"))
        for url in ["http://name:password@localhost:80", "http://localhost", "socks5://localhost:1080"]:
            self.assertRaises(ValueError, downloads.proxy_config, url)
        with socketserver.TCPServer(("127.0.0.1", 0), Reject) as server:
            worker = threading.Thread(target=server.serve_forever, daemon=True)
            worker.start()
            try:
                self.client = downloads.Downloads(self.root, dict(mode="official",
                    proxy=f"http://127.0.0.1:{server.server_address[1]}"))
                with patch("urllib.request.proxy_bypass", return_value=False):
                    self.assertRaises(ValueError, self.fetch)
                self.assertTrue(lines[0].startswith(b"CONNECT files.pythonhosted.org:443 "))
            finally:
                server.shutdown()
                worker.join(2)


if __name__ == "__main__":
    unittest.main()
