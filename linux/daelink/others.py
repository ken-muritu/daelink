"""Phones besides your own (a virtual phone, a spare one), saved in phones.json like the Windows app."""
import json
import os
import subprocess

from . import adb

_open = {}  # address -> the scrcpy process


def file():
    base = os.environ.get("XDG_CONFIG_HOME") or os.path.join(os.path.expanduser("~"), ".config")
    return os.path.join(base, "Daelink", "phones.json")


def is_address(address):
    """host:port with no spaces, so it is safe to hand to adb."""
    parts = (address or "").split(":")
    if len(parts) != 2 or not parts[0] or parts[0].startswith("-") or any(c.isspace() for c in parts[0]):
        return False
    return parts[1].isdigit() and 0 < int(parts[1]) < 65536


def load(path=None):
    try:
        with open(path or file(), encoding="utf-8-sig") as f:
            saved = json.load(f)
        return [{"name": p["name"], "address": p["address"]} for p in saved
                if str(p.get("name", "")).strip() and is_address(p.get("address"))]
    except (OSError, ValueError, TypeError, AttributeError, KeyError):
        return []


def save(phones, path=None):
    path = path or file()
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8") as f:
        json.dump(phones, f)


def add(name, address, path=None):
    phones = [p for p in load(path) if p["address"] != address]
    save(phones + [{"name": name, "address": address}], path)


def remove(address, path=None):
    save([p for p in load(path) if p["address"] != address], path)


def args(scrcpy, phone, sound):
    # AAC because an emulated phone often has no Opus encoder.
    out = [scrcpy, "--serial=" + phone["address"], "--window-title=" + phone["name"],
           "--max-size=800", "--max-fps=30", "--video-bit-rate=1M", "--audio-codec=aac"]
    if sound == "phone":
        out.append("--no-audio")
    return out


def open_phone(scrcpy, phone, sound, status):
    """Connects and opens the phone's window. Returns it, or None after saying why not."""
    running = _open.get(phone["address"])
    if running and running.poll() is None:
        status(phone["name"] + " is already open.")
        return running
    status("Connecting to " + phone["name"] + "...")
    if "connected to" not in adb.run_wait(15000, "connect", phone["address"]):
        status("%s did not answer at %s. Is Tailscale on?" % (phone["name"], phone["address"]))
        return None
    try:
        p = subprocess.Popen(args(scrcpy, phone, sound), env=dict(os.environ, ADB=adb.path),
                             cwd=os.path.dirname(scrcpy), stdin=subprocess.DEVNULL, start_new_session=True)
    except OSError as ex:
        status("Could not start scrcpy: " + str(ex))
        return None
    try:  # scrcpy quits within a few seconds when it cannot show the screen
        code = p.wait(4)
        status("Could not show %s (scrcpy exit %d). Allow USB debugging on it, then try again." % (phone["name"], code))
        return None
    except subprocess.TimeoutExpired:
        pass
    _open[phone["address"]] = p
    status(phone["name"] + " is open.")
    return p
