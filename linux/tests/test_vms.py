import http.server
import json
import os
import sys
import threading
import unittest

sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
from daelink import vms  # noqa: E402

TOKEN = "0123456789abcdef0123456789abcdef"


class Fake(http.server.BaseHTTPRequestHandler):
    calls = []
    paused = False

    def log_message(self, *a):
        pass

    def do_GET(self):
        from urllib.parse import urlparse, parse_qs
        u = urlparse(self.path)
        q = parse_qs(u.query)
        if q.get("t", [""])[0] != TOKEN:
            self.send_response(403)
            self.end_headers()
            return
        Fake.calls.append((u.path, q.get("vm", [None])[0]))
        if u.path == "/api/pause":
            Fake.paused = True
        if u.path == "/api/resume":
            Fake.paused = False
        body = json.dumps({"vms": [{"name": "WVM1", "up": True}, {"name": "WVM2", "up": False}],
                           "paused": Fake.paused}).encode()
        self.send_response(200)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


class VmsTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.srv = http.server.HTTPServer(("127.0.0.1", 0), Fake)
        threading.Thread(target=cls.srv.serve_forever, daemon=True).start()
        cls.link = "http://127.0.0.1:%d/?t=%s" % (cls.srv.server_port, TOKEN)

    @classmethod
    def tearDownClass(cls):
        cls.srv.shutdown()

    def test_parse(self):
        self.assertEqual(vms.parse("http://100.92.218.109:8765/?t=" + TOKEN), ("http://100.92.218.109:8765", TOKEN))
        self.assertEqual(vms.parse(" http://hp/?t=" + TOKEN + " "), ("http://hp", TOKEN))
        for bad in ("", None, "https://x/?t=" + TOKEN, "http://x:99999/?t=" + TOKEN, "http://x/?t=short",
                    "http://x/?t=" + TOKEN + "&a=b", "http://x y/?t=" + TOKEN, "javascript:alert(1)"):
            self.assertIsNone(vms.parse(bad), bad)

    def test_status_and_summary(self):
        st = vms.status(self.link)
        self.assertEqual(vms.summary(st), "1 of 2 connected (down: WVM2)")

    def test_actions_send_the_token_and_name(self):
        Fake.calls.clear()
        vms.open_all(self.link)
        vms.reconnect(self.link, "WVM2")
        vms.set_paused(self.link, True)
        self.assertIn(("/api/open", None), Fake.calls)
        self.assertIn(("/api/reconnect", "WVM2"), Fake.calls)
        self.assertTrue(vms.summary(vms.status(self.link)).endswith("Watchdog paused"))
        vms.set_paused(self.link, False)

    def test_wrong_token_and_unreachable(self):
        bad = self.link.replace(TOKEN, "f" * 32)
        with self.assertRaisesRegex(RuntimeError, "refused"):
            vms.status(bad)
        with self.assertRaisesRegex(RuntimeError, "Cannot reach"):
            vms.status("http://127.0.0.1:59999/?t=" + TOKEN)
        with self.assertRaisesRegex(RuntimeError, "not a VM"):
            vms.status("nonsense")


if __name__ == "__main__":
    unittest.main()
