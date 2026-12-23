import os
import sys
import unittest
from unittest import mock

sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
from daelink import laptops  # noqa: E402

ITEM = {"name": "HP", "user": "ken", "host": "100.64.0.2"}


class DesktopTests(unittest.TestCase):
    def test_fills_screen_checks_certificate_and_has_dock_id(self):
        args = laptops.desktop_args("xfreerdp3", ITEM, 3390)
        for want in ("/v:100.64.0.2:3390", "/f", "/dynamic-resolution", "/cert:tofu", "/d:",
                     "/wm-class:tech.daelus.Daelink.Desktop", "+auto-reconnect", "/sound"):
            self.assertIn(want, args)
        self.assertNotIn("/cert:ignore", args)
        self.assertFalse([a for a in args if a.startswith(("/floatbar", "/scale"))])
        self.assertIn("/scale-desktop:107", laptops.desktop_args("xfreerdp3", dict(ITEM, scale=107), 3390))
        self.assertNotIn("/scale-desktop:9", laptops.desktop_args("xfreerdp3", dict(ITEM, scale=9), 3390))
        self.assertNotIn("/d:", laptops.desktop_args("xfreerdp3", dict(ITEM, user="corp\\ken"), 3389))

    def test_password_goes_on_stdin_not_the_command_line(self):
        with mock.patch.object(laptops.shutil, "which", return_value="/usr/bin/xfreerdp3"), \
             mock.patch.object(laptops, "rdp_port", return_value=3390), \
             mock.patch.object(laptops.subprocess, "Popen") as popen:
            laptops.open_desktop(ITEM, "s3cret pass")
        cmd = popen.call_args[0][0]
        self.assertIn("/from-stdin:force", cmd)
        self.assertNotIn("s3cret", " ".join(cmd))
        popen.return_value.stdin.write.assert_called_once_with(b"s3cret pass\n")

    def test_command_line_asks_in_the_same_terminal(self):
        with mock.patch.object(laptops.shutil, "which", return_value="/usr/bin/xfreerdp3"), \
             mock.patch.object(laptops, "rdp_port", return_value=3390), \
             mock.patch.object(laptops.subprocess, "call") as call, \
             mock.patch.object(laptops, "in_terminal") as new_window:
            laptops.open_desktop(ITEM, here=True)
        self.assertEqual(call.call_args[0][0][0], "xfreerdp3")
        new_window.assert_not_called()

    def test_early_failure_is_reported(self):
        seen = []
        proc = mock.Mock(**{"wait.return_value": 131})
        laptops._watch_start(proc, seen.append)
        self.assertIn("131", seen[0])
        proc.wait.return_value = 141
        laptops._watch_start(proc, seen.append)
        self.assertNotIn("password", seen[1])
        proc.wait.return_value = 12  # closed by the user
        laptops._watch_start(proc, seen.append)
        self.assertEqual(len(seen), 2)
        proc.wait.return_value = 143
        laptops._watch_start(proc, seen.append)
        self.assertIn("certificate", seen[2])


if __name__ == "__main__":
    unittest.main()
