"""Unit tests for the parts of Daelink that need no phone and no display. Run: python3 -m unittest discover -s linux/tests"""
import base64
import hashlib
import io
import os
import socket
import sys
import tempfile
import unittest
from unittest import mock

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))

from daelink import APP_ID, __version__, files_model as fm, mirror as mirror_mod, net, notifier, p256, phone, phone_window, settings, update  # noqa: E402


class Notifications(unittest.TestCase):
    def notice(self, title, text):
        n = notifier.PhoneNotice("com.example", title, text)
        notifier.find_code(n)
        return n

    def test_mpesa_code(self):
        n = self.notice("MPESA", "SL81ABC2DE Confirmed. Ksh1,250.00 sent to JOHN DOE 0712345678 on 8/12/26")
        self.assertEqual((n.code, n.code_kind), ("SL81ABC2DE", "M-Pesa"))

    def test_one_time_code(self):
        n = self.notice("Google", "G-482913 is your verification code.")
        self.assertEqual((n.code, n.code_kind), ("482913", "Code"))

    def test_amounts_and_phone_numbers_are_not_codes(self):
        self.assertIsNone(self.notice("Bank", "Your PIN was used to pay 1,250.00 at 0712345678").code)
        self.assertIsNone(self.notice("Mum", "See you at 1830 then").code)

    def test_parse_dumpsys(self):
        dump = ("  NotificationRecord(0x0a1b: pkg=com.whatsapp user=UserHandle{0}\n      flags=0x10\n"
                "        android.title=String (Asha)\n        android.text=String (Your code is 5521)\n"
                "  NotificationRecord(0x0a1c: pkg=com.whatsapp user=UserHandle{0}\n      flags=0x10\n")
        got = notifier.parse(dump)
        self.assertEqual(len(got), 1)
        self.assertEqual((got[0].package, got[0].title, got[0].text, got[0].code), ("com.whatsapp", "Asha", "Your code is 5521", "5521"))

    def test_app_name(self):
        self.assertEqual(notifier.app_name("com.whatsapp"), "WhatsApp")


class Network(unittest.TestCase):
    def test_default_gateways(self):
        routes = ("Iface\tDestination\tGateway \tFlags\tRefCnt\tUse\tMetric\tMask\t\tMTU\tWindow\tIRTT\n"
                  "usb0\t00000000\t81B2A8C0\t0003\t0\t0\t100\t00000000\t0\t0\t0\n"
                  "usb0\t00B2A8C0\t00000000\t0001\t0\t0\t100\t00FFFFFF\t0\t0\t0\n"
                  "wlan0\t00000000\t010A140A\t0003\t0\t0\t600\t00000000\t0\t0\t0\n")
        self.assertEqual(dict(net.gateways(routes)), {"usb0": ["192.168.178.129"], "wlan0": ["10.20.10.1"]})

    def test_same_network(self):
        routes = ("Iface\tDestination\tGateway \tFlags\tRefCnt\tUse\tMetric\tMask\t\tMTU\tWindow\tIRTT\n"
                  "wlan0\t00000000\t010A140A\t0003\t0\t0\t600\t00000000\t0\t0\t0\n"
                  "wlan0\t0000140A\t00000000\t0001\t0\t0\t600\t0000FFFF\t0\t0\t0\n")
        self.assertTrue(net.on_link("10.20.210.32", routes))
        self.assertFalse(net.on_link("10.21.0.5", routes))
        self.assertFalse(net.on_link("8.8.8.8", routes))  # reachable only through the gateway
        self.assertFalse(net.on_link("not an address", routes))

    def test_no_routes(self):
        self.assertEqual(dict(net.gateways("Iface\tDestination\tGateway\n")), {})


class SettingsFile(unittest.TestCase):
    def test_round_trip_and_bad_file(self):
        with tempfile.TemporaryDirectory() as d:
            f = os.path.join(d, "sub", "settings.json")
            s = settings.Settings.load(f)
            self.assertEqual(s.sound, "pc")
            s.sound, s.saveTo = "phone", "/tmp/x y"
            s.save(f)
            again = settings.Settings.load(f)
            self.assertEqual((again.sound, again.saveTo), ("phone", "/tmp/x y"))
            with open(f, "w") as h:
                h.write("{not json")
            self.assertEqual(settings.Settings.load(f).sound, "pc")

    def test_desktop_quote(self):
        self.assertEqual(settings.desktop_quote('/home/a b/$x"y`z\\'), '"/home/a b/\\$x\\"y\\`z\\\\"')


class Signature(unittest.TestCase):
    # A P-256 public key (SubjectPublicKeyInfo) and an ECDSA-SHA256 signature made with OpenSSL.
    SPKI = base64.b64decode("MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEDR8xEsiBA5B3nB8aeX4Qr7aez7AN+FzRHPZfQ3ZSg/L04yRK+0Ecj7OGK/l6Pe0qOzH7fyslIG//tRm3GjxJfg==")
    DATA = b"daelink-link-v1|955375319f7c0e164a69f7713b844b96|00112233445566778899aabbccddeeff"
    SIG = base64.b64decode("MEYCIQCbX3DkYJ6C/rOdM54XqKfJg4J1D8pIY/Eg9s1dBAmG2wIhAK2aW4KeCYmmsX88az/xJbFe/UO3ORNZ6hvtm0hz+nze")

    def test_valid(self):
        self.assertTrue(p256.verify(self.SPKI, self.DATA, self.SIG))

    def test_tampered(self):
        self.assertFalse(p256.verify(self.SPKI, self.DATA + b"x", self.SIG))
        bad = bytearray(self.SIG)
        bad[-1] ^= 1
        self.assertFalse(p256.verify(self.SPKI, self.DATA, bytes(bad)))
        self.assertFalse(p256.verify(self.SPKI, self.DATA, b"\x30\x00"))
        self.assertFalse(p256.verify(b"junk", self.DATA, self.SIG))


class Files(unittest.TestCase):
    def test_parse_listing(self):
        out = ("directory|1796000000|4096|/storage/emulated/0/Download/My folder\n"
               "regular file|1796000100|2048|/storage/emulated/0/Download/a|b.JPG\r\n"
               "regular empty file|1796000200|0|/storage/emulated/0/Download/empty.txt\n"
               "regular file|1796000300|10|/storage/emulated/0/Download/.hidden\n"
               "symbolic link|1796000300|10|/storage/emulated/0/Download/link\n"
               "garbage line\n")
        got = fm.parse(out)
        self.assertEqual([(fm.leaf(e.path), e.dir, e.size, e.ext) for e in got],
                         [("My folder", True, 0, ""), ("a|b.JPG", False, 2048, ".jpg"), ("empty.txt", False, 0, ".txt")])

    def test_quoting_for_the_phone_shell(self):
        self.assertEqual(fm.q("it's $HOME"), "'it'\\''s $HOME'")
        self.assertIn("'/sdcard/a b'", fm.list_command("/sdcard/a b"))
        cmd = fm.search_command("/storage/emulated/0", "it's", fm.PHOTO)
        self.assertIn("-iname '*it'\\''s*'", cmd)
        self.assertIn("-prune", cmd)

    def test_paths_and_sizes(self):
        self.assertEqual(fm.leaf("/a/b/c.txt"), "c.txt")
        self.assertEqual(fm.parent_dir("/a/b/c.txt"), "/a/b")
        self.assertEqual(fm.parent_dir("/a"), "/")
        self.assertEqual([fm.size_text(n) for n in (5, 2048, 5 * 1048576, 3 * 1073741824)], ["5 B", "2 KB", "5.0 MB", "3.00 GB"])
        self.assertEqual(fm.plural(1) + "|" + fm.plural(2), "|s")

    def test_local_helpers(self):
        with tempfile.TemporaryDirectory() as d:
            os.makedirs(os.path.join(d, "top", "in"))
            for name, size in (("top/a.bin", 10), ("top/in/b.bin", 20), ("c.bin", 5)):
                with open(os.path.join(d, name), "wb") as h:
                    h.write(b"x" * size)
            got = fm.expand_local([os.path.join(d, "c.bin"), os.path.join(d, "top"), os.path.join(d, "missing")])
            self.assertEqual(sorted((os.path.basename(f), sub, size) for f, sub, size in got),
                             [("a.bin", "top", 10), ("b.bin", "top/in", 20), ("c.bin", "", 5)])
            self.assertTrue(fm.local_matches(os.path.join(d, "top"), (2, 30)))
            self.assertFalse(fm.local_matches(os.path.join(d, "top"), (2, 31)))
            self.assertTrue(fm.local_file_ok(os.path.join(d, "c.bin"), 5))
            self.assertFalse(fm.local_file_ok(os.path.join(d, "c.bin"), 6))
            self.assertEqual(fm.unique_local(os.path.join(d, "c.bin")), os.path.join(d, "c (2).bin"))
            self.assertEqual(fm.unique_local(os.path.join(d, "new.bin")), os.path.join(d, "new.bin"))

    def test_thumb_key_changes_with_the_file(self):
        a, b = fm.Entry("/x/a.jpg", False, 10, 100), fm.Entry("/x/a.jpg", False, 11, 100)
        self.assertNotEqual(fm.thumb_key(a), fm.thumb_key(b))
        self.assertEqual(len(fm.thumb_key(a)), 20)


class WifiRecovery(unittest.TestCase):
    def reopen(self, ident, serial, connects, port=""):
        mirror = mock.Mock()
        mirror.settings.phoneId = ident
        with mock.patch.object(phone.adb, "shell", side_effect=lambda _, c: port if "tcp.port" in c else serial), \
                mock.patch.object(phone.adb, "run") as run, \
                mock.patch.object(phone.adb, "connect", **({"side_effect": connects} if isinstance(connects, list)
                                                        else {"return_value": connects})), \
                mock.patch.object(phone.time, "sleep"):
            return phone.Phone(mirror, lambda _: None)._reopen_port("10.0.0.5:34729"), run.call_args_list

    def test_reopens_the_fixed_port(self):
        target, calls = self.reopen("ABC", "ABC", True)
        self.assertEqual(target, "10.0.0.5:5555")
        self.assertIn(mock.call("-s", "10.0.0.5:34729", "tcpip", "5555"), calls)

    def test_keeps_an_open_port(self):
        target, calls = self.reopen("ABC", "ABC", True, port="5555")
        self.assertEqual(target, "10.0.0.5:5555")
        self.assertNotIn(mock.call("-s", "10.0.0.5:34729", "tcpip", "5555"), calls)

    def test_waits_for_a_slow_phone(self):
        target, _ = self.reopen("ABC", "ABC", [False, False, True])
        self.assertEqual(target, "10.0.0.5:5555")

    def test_leaves_another_phone_alone(self):
        target, calls = self.reopen("ABC", "XYZ", True)
        self.assertEqual((target, calls), ("10.0.0.5:34729", []))

    def test_falls_back_when_the_port_does_not_answer(self):
        target, calls = self.reopen("ABC", "ABC", False)
        self.assertEqual(target, "10.0.0.5:34729")
        self.assertIn(mock.call("connect", "10.0.0.5:34729"), calls)


class WirelessDebugging(unittest.TestCase):
    def test_retries_a_refused_first_connect(self):
        mirror = mock.Mock()
        mirror.settings.phoneId = "ABC"
        found = "adb-ABC\t_adb-tls-connect._tcp\t10.0.0.5:34729"
        answers = [found, "failed to connect", "connected to 10.0.0.5:34729"]
        p = phone.Phone(mirror, lambda _: None)
        with mock.patch.object(phone.adb, "run", side_effect=answers), \
                mock.patch.object(p, "_reopen_port", return_value="10.0.0.5:5555"):
            p._connect_wireless_debugging()
        mirror.start.assert_called_once_with("10.0.0.5:5555")


class QrConnect(unittest.TestCase):
    def phone(self):
        return phone.Phone(mock.Mock(), lambda _: None)

    def test_qr_text_and_a_new_secret_each_time(self):
        name, password, text = phone.Phone.new_qr()
        self.assertEqual(text, "WIFI:T:ADB;S:%s;P:%s;;" % (name, password))
        self.assertNotEqual(password, phone.Phone.new_qr()[1])

    def test_pairs_only_with_the_phone_that_scanned_this_code(self):
        p = self.phone()
        listing = ("daelink-other\t_adb-tls-pairing._tcp\t10.0.0.9:1111\n"
                   "daelink-abc\t_adb-tls-pairing._tcp\t10.0.0.5:2222")
        with mock.patch.object(phone.adb, "run", return_value=listing), \
                mock.patch.object(p, "pair_wifi", return_value=True) as pair:
            self.assertTrue(p.pair_qr("daelink-abc", "secret", lambda: False))
        pair.assert_called_once_with("10.0.0.5:2222", "secret")

    def test_stops_when_the_window_closes(self):
        with mock.patch.object(phone.adb, "run") as run:
            self.assertFalse(self.phone().pair_qr("daelink-abc", "secret", lambda: True))
        run.assert_not_called()


class Updates(unittest.TestCase):
    def asset(self, name, url=None, digest="sha256:" + "0" * 64):
        return {"name": name, "browser_download_url": url or update.DOWNLOADS + "v9.0.0/" + name, "digest": digest}

    def test_version_order(self):
        self.assertTrue(update.newer("v0.10.0", "0.9.0"))
        self.assertFalse(update.newer("0.7.0", "0.7.0"))
        self.assertFalse(update.newer("nightly", "0.7.0"))

    def test_only_checksummed_files_from_this_project_are_used(self):
        r = update.parse({"tag_name": "v9.0.0", "assets": [
            self.asset("good"), self.asset("elsewhere", url="https://example.com/x"), self.asset("unsigned", digest="")]})
        self.assertEqual((r["version"], list(r["assets"])), ("9.0.0", ["good"]))
        self.assertIsNone(update.parse({"message": "rate limited"}))

    def test_wrong_checksum_is_refused_and_removed(self):
        release = {"version": "9.0.0", "assets": {"f": ("u", hashlib.sha256(b"expected").hexdigest())}}
        with tempfile.TemporaryDirectory() as d, mock.patch.object(update, "_open", lambda _u: io.BytesIO(b"other")):
            with self.assertRaises(update.UpdateError):
                update.download(release, "f", d)
            self.assertEqual(os.listdir(d), [])

    def test_phone_version(self):
        with mock.patch.object(update.adb, "shell", lambda *_a: "  versionCode=5\n    versionName=0.4.1\n"):
            self.assertEqual(update.phone_version("x"), "0.4.1")
        with mock.patch.object(update.adb, "shell", lambda *_a: ""):
            self.assertIsNone(update.phone_version("x"))

    def test_all_apps_carry_the_same_version(self):
        root = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..")
        gradle = [f for f in ("build.gradle.kts", "build.gradle") if os.path.exists(os.path.join(root, "android", "app", f))][0]
        with open(os.path.join(root, "Daelink.csproj"), encoding="utf-8") as f:
            self.assertIn("<Version>%s</Version>" % __version__, f.read())
        with open(os.path.join(root, "android", "app", gradle), encoding="utf-8") as f:
            self.assertIn('versionName = "%s"' % __version__, f.read())


class PhoneConnectProblems(unittest.TestCase):
    def open_window(self, script):
        """Runs Mirror.start with a stand-in scrcpy; returns (result, messages, the arguments of each run)."""
        with tempfile.TemporaryDirectory() as d:
            fake, runs, said = os.path.join(d, "scrcpy"), os.path.join(d, "runs"), []
            with open(fake, "w") as f:
                f.write('#!/bin/sh\necho "$*" >> "%s"\n%s\n' % (runs, script))
            os.chmod(fake, 0o755)
            m = mirror_mod.Mirror(settings.Settings(), said.append, lambda: None)
            with mock.patch.object(mirror_mod, "scrcpy_path", fake), mock.patch.object(mirror_mod.adb, "run"), \
                    mock.patch.object(mirror_mod.adb, "path", "/usr/bin/adb"), \
                    mock.patch.object(mirror_mod.adb, "shell", return_value=""), \
                    mock.patch.object(mirror_mod, "LOG", os.path.join(d, "log")), \
                    mock.patch.object(mirror_mod.security, "confirm", return_value=True) as confirm:
                result = m.start("ABC")
                m.stop()
            confirm.assert_called_once()
            with open(runs) as f:
                return result, said, f.read().splitlines()

    def test_no_sound_output_opens_without_sound(self):
        ok, said, runs = self.open_window(
            'case "$*" in *--no-audio*) echo "INFO: Texture: 720x1600"; sleep 5;; '
            '*) echo "ERROR: Could not open audio device: No default audio device available"; exit 1;; esac')
        self.assertTrue(ok)
        self.assertEqual(["--no-audio" in r for r in runs], [False, True])
        self.assertIn("without sound", said[-1])

    def test_sound_error_just_after_the_picture(self):
        ok, said, runs = self.open_window(
            'echo "INFO: Texture: 720x1600"; case "$*" in *--no-audio*) sleep 5;; '
            '*) sleep 0.5; echo "ERROR: Could not initialize SDL audio: none"; exit 1;; esac')
        self.assertTrue(ok)
        self.assertEqual(len(runs), 2)
        self.assertIn("without sound", said[-1])

    def test_other_errors_are_not_retried(self):
        ok, said, runs = self.open_window('echo "ERROR: Device disconnected"; exit 1')
        self.assertFalse(ok)
        self.assertEqual(len(runs), 1)
        self.assertIn("Device disconnected", said[-1])

    def test_a_phone_adb_found_by_itself_is_not_on_the_cable(self):
        found = "adb-R9ABC-005ulJ._adb-tls-connect._tcp"
        self.assertEqual([phone.adb.Device(s, "device").wifi for s in ("R9ABC", "10.0.0.5:5555", found, found + ".")],
                         [False, True, True, True])
        with mock.patch.object(mirror_mod.net, "phone_ips", return_value=[]):
            self.assertEqual([mirror_mod.how(s) for s in ("R9ABC", "10.0.0.5:5555", found)],
                             ["the cable", "Wi-Fi (10.0.0.5)", "Wi-Fi"])

    def test_tapping_allow_connects_without_pairing(self):
        m, answers = mock.Mock(), [[phone.adb.Device("10.0.0.5:5555", s)] for s in ("unauthorized", "unauthorized", "device")]
        p = phone.Phone(m, lambda _: None)
        p.on_unapproved = self.fail
        with mock.patch.object(phone.adb, "devices", side_effect=answers), mock.patch.object(phone.time, "sleep"):
            p._wait_for_allow()
        m.start.assert_called_once_with("10.0.0.5:5555")

    def test_phone_window_keeps_its_shape_and_fits(self):
        self.assertEqual(phone_window.fit(322, 699, 1366, 728), (322, 699))
        for w, h in (phone_window.fit(305, 904, 1366, 728), phone_window.fit(904, 305, 800, 728)):
            self.assertTrue(w <= 1366 and h <= 728)
            self.assertAlmostEqual(max(w, h) / min(w, h), 904 / 305, delta=0.02)

    def test_phone_window_on_a_desktop_that_shrinks_and_never_moves_it(self):
        """Behaves like COSMIC: a new window is made shorter, and its place is only chosen when it is shown."""
        class Desk:
            def __init__(self):
                self.g, self.log, self.ticks = (522, 115, 322, 444), [], 0
            def windows(self): return [7]
            def numbers(self, _w, _name): return [42]
            def on_screen(self, _w):
                self.looks = getattr(self, "looks", 0) + 1
                return self.looks > 3  # scrcpy shows its window a little after making it
            def usable(self, _w): return 0, 40, 1366, 728
            def geometry(self, _w):
                self.ticks += 1
                if self.ticks == 4:
                    self.g = (522, 115, 322, 444)  # its own choice arrives late
                if self.ticks == 30:
                    self.g = (522, 40, 699, 322)  # the phone is turned
                return self.g if self.ticks < 60 else None
            def place(self, _w, _x, _y, w, h): self.g = self.g[:2] + (w, h)
            def show_again(self, _w): self.log.append("shown"); self.g = (522, 32, 322, 632)  # made shorter once more
            def free_size(self, _w): self.log.append(self.g)
        desk = Desk()
        with mock.patch.object(phone_window, "alive", return_value=True), mock.patch.object(phone_window.time, "sleep"):
            phone_window.main(42, 322, 699, desk)
        self.assertEqual(desk.log, ["shown", (522, 32, 322, 699), (522, 40, 699, 322)])

    def test_phone_window_is_named_after_the_model(self):
        for answers, name in ((("Galaxy A20s", "", "", "samsung", "SM-A207F"), "Galaxy A20s"),
                              (("null", "Redmi Note 12", "", "Xiaomi", "23021RAAEG"), "Redmi Note 12"),
                              (("", "", "", "Google", "Pixel 7"), "Google Pixel 7"),
                              (("", "", "", "motorola", "motorola edge 40"), "motorola edge 40"),
                              (("", "", "", "", ""), "Phone"), (None, "Phone")):
            out = "\n".join("=" + a for a in answers).strip() if answers else "error: device offline"
            with mock.patch.object(mirror_mod.adb, "shell", return_value=out):
                self.assertEqual(mirror_mod.phone_name("ABC"), name)
                s = settings.Settings()
                self.assertEqual(mirror_mod.Mirror(s, None, None).title("ABC"), name)
                s.title = "My phone"
                self.assertEqual(mirror_mod.Mirror(s, None, None).title("ABC"), "My phone")

    def test_wifi_says_to_tap_allow(self):
        for state, online, word in (("unauthorized", ["10.0.0.5"], "Pair it once"), ("offline", ["10.0.0.5"], "not accepting"),
                                    ("offline", [], "not found")):
            said = []
            m = mock.Mock()
            m.settings.phoneId = m.settings.phoneAddress = None
            with mock.patch.object(phone.adb, "devices", return_value=[phone.adb.Device("10.0.0.5:5555", state)]), \
                    mock.patch.object(phone.adb, "run", return_value=""), \
                    mock.patch.object(phone.adb, "connect", return_value=False), \
                    mock.patch.object(phone.time, "sleep"), \
                    mock.patch.object(phone.net, "phone_ips", return_value=[]), \
                    mock.patch.object(phone.net, "tailscale_phone_ips", return_value=online):
                p, opened = phone.Phone(m, said.append), []
                p.on_unapproved = lambda: opened.append(1)
                self.assertFalse(p.connect_wifi())
            self.assertEqual(len(opened), state == "unauthorized")
            self.assertEqual(any("tap Allow" in s for s in said), state == "unauthorized")
            self.assertIn(word, said[-1])
            m.start.assert_not_called()

    def test_gateway_is_used_only_when_it_is_the_phone(self):
        for port_open, serial, used in ((False, "PHONE1", False), (True, "OTHER", False), (True, "", False), (True, "PHONE1", True)):
            said, ran = [], []
            m = mock.Mock()
            m.settings.phoneId = "PHONE1"
            with mock.patch.object(phone.adb, "answers", return_value=port_open), \
                    mock.patch.object(phone.adb, "connect", return_value=True) as connect, \
                    mock.patch.object(phone.adb, "shell", return_value=serial), \
                    mock.patch.object(phone.adb, "run", side_effect=lambda *a: ran.append(a) or ""):
                self.assertEqual(phone.Phone(m, said.append)._connect_gateway("192.168.1.1"), used)
            self.assertEqual(connect.called, port_open)
            self.assertEqual(bool(said), port_open)  # a router is never named as the phone
            self.assertEqual(("disconnect", "192.168.1.1:5555") in ran, port_open and not used)

    def test_linked_phone_is_remembered(self):
        for keys, known, answer, want in ((["k"], None, "PHONE1\n", "PHONE1"), ([], None, "PHONE1", None),
                                          (["k"], "OLD", "PHONE1", "OLD"), (["k"], None, "error: device offline", None)):
            s = settings.Settings()
            s.phoneKeys, s.phoneId, s.save = keys, known, mock.Mock()
            with mock.patch.object(mirror_mod.adb, "shell", return_value=answer):
                mirror_mod.Mirror(s, None, None).remember("10.0.0.5:5555")
            self.assertEqual(s.phoneId, want)

    def test_answers_needs_a_listening_port(self):
        with socket.socket() as s:
            s.bind(("127.0.0.1", 0))
            with mock.patch.object(phone.adb, "PORT", s.getsockname()[1]):
                self.assertFalse(phone.adb.answers("127.0.0.1", 0.5))
                s.listen(1)
                self.assertTrue(phone.adb.answers("127.0.0.1", 0.5))


class PhoneWindowGrouping(unittest.TestCase):
    def test_scrcpy_is_started_as_part_of_daelink(self):
        """The phone window must carry Daelink's app id, or the dock shows it as a separate "scrcpy" app."""
        with tempfile.TemporaryDirectory() as d:
            out = os.path.join(d, "env.txt")
            fake = os.path.join(d, "scrcpy")
            with open(fake, "w") as f:
                f.write("#!/bin/sh\nprintf '%s' \"$SDL_APP_ID\" > " + out + "\n")
            os.chmod(fake, 0o755)
            s = settings.Settings()
            s.noFingerprint = True
            m = mirror_mod.Mirror(s, lambda _: None, lambda: None)
            with mock.patch.object(mirror_mod, "scrcpy_path", fake), mock.patch.object(mirror_mod.adb, "run"), mock.patch.object(mirror_mod.adb, "path", "/usr/bin/adb"), \
                    mock.patch.object(mirror_mod.adb, "shell", return_value=""), \
                    mock.patch.object(mirror_mod, "LOG", os.path.join(d, "log")), \
                    mock.patch.object(mirror_mod.time, "sleep"):
                m.start("ABC123")
                m.proc.wait(5)
            with open(out) as f:
                self.assertEqual(f.read(), APP_ID)


if __name__ == "__main__":
    unittest.main()
