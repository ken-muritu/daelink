"""
Reads the phone's notifications over adb (dumpsys notification --noredact), so no app is needed on the phone.
Nothing is stored: only a hash of what was already shown is kept in memory to avoid repeats.
"""
import re

from . import adb

SKIP = {"android", "com.android.systemui", "com.android.vending", "com.android.bluetooth"}
QUIET = 0x2 | 0x40 | 0x200  # FLAG_ONGOING_EVENT | FLAG_FOREGROUND_SERVICE | FLAG_GROUP_SUMMARY

_seen = set()
_primed = False


class PhoneNotice:
    def __init__(self, package, title, text):
        self.package, self.title, self.text = package, title, text
        self.code = None       # a one-time code or M-Pesa transaction code found in the text
        self.code_kind = None


def reset():
    global _primed
    _seen.clear()
    _primed = False


def poll(serial):
    """New notifications since the last call. The first call only learns what is already there."""
    global _primed
    dump = adb.run_wait(15000, "-s", serial, "shell", "dumpsys", "notification", "--noredact")
    fresh = []
    for n in parse(dump):
        key = (n.package, n.title, n.text)
        if key not in _seen:
            _seen.add(key)
            if _primed:
                fresh.append(n)
    if len(_seen) > 5000:
        _seen.clear()
    _primed = True
    return fresh


def parse(dump):
    out = []
    for block in re.split(r"NotificationRecord\(0x", dump)[1:]:
        m = re.search(r"pkg=(\S+)", block)
        pkg = m.group(1) if m else ""
        if pkg == "" or pkg in SKIP:
            continue
        flags = re.search(r"\n\s+flags=0x([0-9a-fA-F]+)", block)
        if flags and int(flags.group(1), 16) & QUIET:
            continue
        title = _extra(block, "title")
        text = _extra(block, "bigText") or _extra(block, "text")
        if title == "" and text == "":
            continue
        n = PhoneNotice(pkg, title, text)
        find_code(n)
        out.append(n)
    return out


def _extra(block, name):
    m = re.search(r"android\." + name + r"=\w+ \((.*)\)\s*$", block, re.MULTILINE)
    return m.group(1).strip() if m else ""


MPESA = re.compile(r"\b([A-Z0-9]{10})\s+Confirmed")
OTP_HINT = re.compile(r"\b(code|otp|one[- ]time|verification|verify|passcode|pin|token|login)\b", re.IGNORECASE)
OTP_DIGITS = re.compile(r"(?<!\d)(?<!\d[.,])(\d{4,8})(?!\d|[.,]\d)")


def find_code(n):
    """M-Pesa transaction codes first, then one-time codes (4-8 digits next to words like "code" or "OTP")."""
    both = n.title + " " + n.text
    mp = MPESA.search(both)
    if mp:
        n.code, n.code_kind = mp.group(1), "M-Pesa"
        return
    if not OTP_HINT.search(both):
        return
    d = OTP_DIGITS.search(n.text) or OTP_DIGITS.search(n.title)
    if d:
        n.code, n.code_kind = d.group(1), "Code"


NAMES = {
    "com.whatsapp": "WhatsApp", "com.whatsapp.w4b": "WhatsApp Business",
    "com.google.android.apps.messaging": "Messages", "com.samsung.android.messaging": "Messages",
    "com.google.android.gm": "Gmail", "com.instagram.android": "Instagram", "com.zhiliaoapp.musically": "TikTok",
    "org.telegram.messenger": "Telegram", "com.google.android.apps.tachyon": "Meet",
}


def app_name(pkg):
    """A friendly app name from the package, e.g. com.whatsapp -> WhatsApp."""
    if pkg in NAMES:
        return NAMES[pkg]
    last = pkg.split(".")[-1]
    return last[0].upper() + last[1:] if last else pkg
