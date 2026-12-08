"""
Fingerprint-confirmed linking, used when the Daelink companion app is on the phone.

A laptop the phone already trusts connects straight away. For a new link: the laptop's own sign-in check first
(polkit: password or fingerprint, the Linux counterpart of Windows Hello), then the companion app asks for the
fingerprint, signs "daelink-link-v1|laptop id|nonce" with its Keystore key and writes the answer to its files
folder, which we read over adb and verify here. Unlinking on the phone removes the laptop from trusted.json,
so the next connect asks again. Without the companion app, nothing changes.
"""
import base64
import hashlib
import json
import os
import re
import secrets
import socket
import time

from gi.repository import Gio, GLib

from . import adb, p256

PACKAGE = "tech.daelus.daelink"
FILES = "/sdcard/Android/data/" + PACKAGE + "/files/"
POLKIT_ACTION = "tech.daelus.daelink.link"

_pc_id = None


def pc_id():
    """A stable id for this laptop: a hash of the machine name and this PC's adb key."""
    global _pc_id
    if _pc_id is None:
        key = os.path.join(os.path.expanduser("~"), ".android", "adbkey.pub")
        try:
            with open(key, encoding="utf-8", errors="replace") as f:
                pub = f.read()
        except OSError:
            pub = ""
        _pc_id = hashlib.sha256((socket.gethostname() + "|" + pub).encode("utf-8")).digest()[:16].hex()
    return _pc_id


def companion_installed(serial):
    return "package:" in adb.shell(serial, "pm path " + PACKAGE)


def _read(text):
    text = (text or "").strip()
    if not text.startswith("{"):
        return None
    try:
        d = json.loads(text)
    except ValueError:
        return None
    return d if isinstance(d, dict) else None


def verify(pub_b64, data, sig_b64):
    """Checks an Android SHA256withECDSA (DER) signature against a P-256 SubjectPublicKeyInfo."""
    try:
        return p256.verify(base64.b64decode(pub_b64), data, base64.b64decode(sig_b64))
    except (ValueError, TypeError):
        return False


def _polkit(method, params, reply, timeout_ms):
    bus = Gio.bus_get_sync(Gio.BusType.SYSTEM, None)
    return bus.call_sync("org.freedesktop.PolicyKit1", "/org/freedesktop/PolicyKit1/Authority",
                         "org.freedesktop.PolicyKit1.Authority", method, params, GLib.VariantType(reply),
                         Gio.DBusCallFlags.NONE, timeout_ms, None)


def laptop_check_ready():
    """True when the laptop's sign-in check (polkit action installed by install.sh) can be asked."""
    try:
        actions = _polkit("EnumerateActions", GLib.Variant("(s)", ("",)), "(a(ssssssuuua{ss}))", 10000).unpack()[0]
        return any(a[0] == POLKIT_ACTION for a in actions)
    except GLib.Error:
        return False


def laptop_check(message):
    """Asks for the laptop password or fingerprint. True when confirmed, or when the check is not set up
    on this laptop (the phone check still runs), mirroring Windows Hello on the Windows app."""
    if not laptop_check_ready():
        return True
    try:
        with open("/proc/self/stat") as f:
            start = int(f.read().rsplit(")", 1)[1].split()[19])
        subject = ("unix-process", {"pid": GLib.Variant("u", os.getpid()), "start-time": GLib.Variant("t", start)})
        asked = time.monotonic()
        r = _polkit("CheckAuthorization",
                    GLib.Variant("((sa{sv})sa{ss}us)", (subject, POLKIT_ACTION, {"polkit.message": message}, 1, "")),
                    "((bba{ss}))", 5 * 60 * 1000).unpack()[0]
        if r[0]:
            return True
        # Refused at once, with the question still open and nobody having dismissed it: nothing on this desktop
        # can ask for the password (no polkit agent running), so this check cannot be done here. The phone's
        # own check still runs. A wrong password or a cancelled prompt takes longer and is a real "no".
        return bool(r[1]) and r[2].get("polkit.dismissed") != "true" and time.monotonic() - asked < 1.5
    except (GLib.Error, OSError, ValueError, IndexError):
        return True


def confirm(serial, settings, status):
    """True when the phone may be opened. Blocks while the user confirms; call off the UI thread."""
    if settings.noFingerprint or not companion_installed(serial):
        return True
    if settings.phoneKeys is None:
        settings.phoneKeys = []

    trusted = _read(adb.shell(serial, "cat " + FILES + "trusted.json"))
    if trusted and isinstance(trusted.get("pcs"), list) and pc_id() in trusted["pcs"] \
            and trusted.get("pub") in settings.phoneKeys:
        return True

    if not laptop_check_ready():
        status("The laptop sign-in check is not set up (run install.sh once), so only the phone will be asked.")
    else:
        status("New link: confirm on this laptop with your password or fingerprint...")
    if not laptop_check("Link this laptop to your phone with Daelink"):
        status("Link cancelled on the laptop. Nothing was opened.")
        return False

    nonce = secrets.token_hex(16)
    name = re.sub(r"[^A-Za-z0-9-]", "", socket.gethostname())
    adb.shell(serial, "rm -f " + FILES + "link-result.json")
    adb.shell(serial, "input keyevent KEYCODE_WAKEUP")
    adb.shell(serial, "am start -n " + PACKAGE + "/.ConfirmActivity --es pc " + pc_id() +
              " --es name " + name + " --es nonce " + nonce)
    status("Now confirm with your fingerprint on the phone...")

    r = None
    for _ in range(90):
        time.sleep(1)
        r = _read(adb.shell(serial, "cat " + FILES + "link-result.json 2>/dev/null"))
        if r is not None and r.get("nonce") != nonce:
            r = None  # an old answer
        if r is not None:
            break
    adb.shell(serial, "rm -f " + FILES + "link-result.json")

    if r is None:
        status("No answer from the phone in 90 seconds. Nothing was opened.")
        return False
    if r.get("ok") is not True:
        err = r.get("error")
        status("Link not confirmed on the phone" + (": " + err if isinstance(err, str) and err else "."))
        return False
    pub, sig = r.get("pub"), r.get("sig")
    if r.get("pc") != pc_id() or not isinstance(pub, str) or not isinstance(sig, str) or \
            not verify(pub, ("daelink-link-v1|" + pc_id() + "|" + nonce).encode("utf-8"), sig):
        status("The phone's answer did not check out. Nothing was opened.")
        return False
    if pub not in settings.phoneKeys:
        settings.phoneKeys.append(pub)
        settings.save()
    status("Linked. Confirmed by fingerprint.")
    return True
