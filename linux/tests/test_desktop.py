import os
import sys
import tempfile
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
        self.assertFalse([a for a in args if a.startswith("/floatbar")])
        self.assertNotIn("/d:", laptops.desktop_args("xfreerdp3", dict(ITEM, user="corp\\ken"), 3389))

    def test_password_goes_on_stdin_not_the_command_line(self):
        with mock.patch.object(laptops.shutil, "which", return_value="/usr/bin/xfreerdp3"), \
             mock.patch.object(laptops, "rdp_port", return_value=3390), \
             mock.patch.object(laptops, "desktop_facts", return_value=(None, False)), \
             mock.patch.object(laptops.subprocess, "Popen") as popen:
            popen.return_value.wait.return_value = 0
            laptops.open_desktop(ITEM, "s3cret pass")
        cmd = popen.call_args[0][0]
        self.assertIn("/from-stdin:force", cmd)
        self.assertNotIn("s3cret", " ".join(cmd))
        popen.return_value.stdin.write.assert_called_once_with(b"s3cret pass\n")

    def test_command_line_asks_in_the_same_terminal(self):
        with mock.patch.object(laptops.shutil, "which", return_value="/usr/bin/xfreerdp3"), \
             mock.patch.object(laptops, "rdp_port", return_value=3390), \
             mock.patch.object(laptops, "desktop_facts", return_value=(None, False)), \
             mock.patch.object(laptops.subprocess, "call") as call, \
             mock.patch.object(laptops, "in_terminal") as new_window:
            laptops.open_desktop(ITEM, here=True)
        self.assertEqual(call.call_args[0][0][0], "xfreerdp3")
        new_window.assert_not_called()

    def test_failures_are_explained_and_a_closed_window_is_not_one(self):
        seen = []
        for code, word in ((134, "password"), (135, "locked"), (141, "reach"), (143, "certificate"), (131, "Remote Desktop is allowed")):
            laptops._watch_desktop(mock.Mock(**{"wait.return_value": code}), seen.append)
            self.assertIn(word, seen[-1])
        self.assertNotIn("password", seen[2] + seen[3])
        for code in (0, 1, 11, 12, -15):
            laptops._watch_desktop(mock.Mock(**{"wait.return_value": code}), seen.append)
        self.assertEqual(len(seen), 5)
        laptops._watch_desktop(mock.Mock(**{"wait.return_value": 134}), None)  # nobody to tell: still fine

    def test_sound_stays_with_a_headset_connected_to_the_other_computer(self):
        for said, there in (("bluetooth=1\r\n", True), ("bluetooth=0\r\n", False), ("", False)):
            with mock.patch.object(laptops, "_run", return_value=mock.Mock(returncode=0, stdout=said)):
                _, headset = laptops.desktop_facts(ITEM)
            args = laptops.desktop_args("xfreerdp3", ITEM, 3390, headset=headset)
            self.assertEqual(("/audio-mode:1" in args, "/sound" in args), (there, not there))
        with mock.patch.object(laptops, "_run", return_value=None):
            self.assertEqual(laptops.desktop_facts(ITEM), (None, False))

    def test_chosen_sound_beats_the_headset_and_mic_only_goes_when_sound_comes_here(self):
        for sound, headset, there in (("here", True, False), ("there", False, True), ("junk", True, True)):
            args = laptops.desktop_args("xfreerdp3", dict(ITEM, sound=sound, mic=True), 3390, headset=headset)
            self.assertEqual(("/audio-mode:1" in args, "/microphone" in args), (there, not there))
        self.assertNotIn("/microphone", laptops.desktop_args("xfreerdp3", ITEM, 3390))

    def test_choices_are_saved_and_survive_setting_up_again(self):
        with tempfile.TemporaryDirectory() as d:
            file = os.path.join(d, "laptops.json")
            laptops.add("HP", "ken", "100.64.0.2", file)
            laptops.set_option("HP", "sound", laptops.next_sound(laptops.load(file)[0]), file)
            laptops.set_option("HP", "mic", True, file)
            laptops.add("HP", "ken", "100.64.0.3", file)
            item = laptops.load(file)[0]
        self.assertEqual((item["sound"], item["mic"], item["host"]), ("here", True, "100.64.0.3"))

    def test_certificate_comes_from_the_paired_link(self):
        raw = "-".join(["AB"] * 32)
        with mock.patch.object(laptops, "_run", return_value=mock.Mock(returncode=0, stdout="cert=%s\r\n" % raw)):
            fp, headset = laptops.desktop_facts(ITEM)
        self.assertFalse(headset)
        self.assertEqual(fp, ":".join(["ab"] * 32))
        args = laptops.desktop_args("xfreerdp3", ITEM, 3390, fp)
        self.assertIn("/cert:deny,fingerprint:sha256:" + fp, args)
        self.assertNotIn("/cert:tofu", args)
        for bad in (None, mock.Mock(returncode=1, stdout="cert=" + raw), mock.Mock(returncode=0, stdout="cert=AB-CD")):
            with mock.patch.object(laptops, "_run", return_value=bad):
                self.assertIsNone(laptops.desktop_facts(ITEM)[0])


if __name__ == "__main__":
    unittest.main()
