import json
import os
import subprocess
import sys
import tempfile
import unittest
from unittest import mock
import urllib.error
import urllib.request

sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
from daelink import laptops  # noqa: E402

KEY = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAItest daelink-x"
STATUS = json.dumps({"BackendState": "Running", "Self": {"TailscaleIPs": ["100.64.0.1", "fd7a::1"]},
                     "Peer": {"a": {"HostName": "HP", "TailscaleIPs": ["100.64.0.2"], "OS": "windows", "Online": True},
                              "b": {"HostName": "phone", "TailscaleIPs": ["100.64.0.3"], "OS": "android", "Online": True}}})


class LaptopTests(unittest.TestCase):
    def test_parse_tailscale(self):
        ts = laptops.parse_tailscale(STATUS)
        self.assertTrue(ts["signed_in"])
        self.assertEqual(ts["ip"], "100.64.0.1")
        self.assertEqual([p["name"] for p in laptops.windows_peers(ts)], ["HP"])
        self.assertFalse(laptops.parse_tailscale("not json")["signed_in"])

    def test_saved_laptops_validate(self):
        f = os.path.join(tempfile.mkdtemp(), "l.json")
        laptops.add("HP", "ken", "100.64.0.2", f)
        self.assertEqual(laptops.load(f), [{"name": "HP", "user": "ken", "host": "100.64.0.2"}])
        for bad in (("HP", "ken", "100.64.0.2; rm -rf /"), ("HP", "ke n", "h"), ("HP", "k;n", "h"), ("HP", "", "h")):
            with self.assertRaises(ValueError):
                laptops.add(*bad, f)
        laptops.remove("HP", f)
        self.assertEqual(laptops.load(f), [])

    def test_setup_script_embeds_key_once(self):
        s = laptops.setup_script(KEY)
        self.assertIn("[string]$PublicKey='" + KEY + "'", s)
        with self.assertRaises(ValueError):
            laptops.setup_script("ssh-ed25519 AAAA'; calc; '")

    def test_setup_server_serves_only_the_script(self):
        srv = laptops.SetupServer("127.0.0.1", KEY)
        try:
            body = urllib.request.urlopen("http://127.0.0.1:%d/s" % srv.port, timeout=5).read().decode()
            self.assertIn(KEY, body)
            self.assertTrue(srv.fetched.wait(2))  # set just after the reply is written
            with self.assertRaises(urllib.error.HTTPError):
                urllib.request.urlopen("http://127.0.0.1:%d/etc/passwd" % srv.port, timeout=5)
            self.assertIn("irm http://127.0.0.1:%d/s" % srv.port, srv.line())
        finally:
            srv.stop()

    def test_login_problem_says_what_happened(self):
        item = {"name": "x", "user": "u", "host": "100.64.0.9"}
        done = lambda code, out="", err="": {"return_value": subprocess.CompletedProcess([], code, out, err)}  # noqa: E731
        for run, want in ((done(0, "ok\n"), None), (done(255, "", "** note\nu@x: Permission denied (publickey).\n"), laptops.REFUSED),
                          ({"side_effect": subprocess.TimeoutExpired("ssh", 30)}, "longer than 30 seconds"),
                          (done(255, "", "Connection reset by peer\n"), "Connection reset by peer"), (done(255), "code 255")):
            with mock.patch.object(laptops.subprocess, "run", **run):
                said = laptops.login_problem(item)
                self.assertEqual(laptops.can_login(item), want is None)
            if want is None or want == laptops.REFUSED:
                self.assertEqual(said, want)
            else:
                self.assertIn(want, said)
                self.assertNotIn("refused", said)

    def test_check_unreachable(self):
        res = laptops.check({"name": "x", "user": "u", "host": "127.0.0.1"})  # nothing on port 22 here
        if not laptops.port_open("127.0.0.1", 22):
            self.assertFalse(res[0][0])


if __name__ == "__main__":
    unittest.main()
