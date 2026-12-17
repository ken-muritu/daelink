"""Saved in ~/.config/Daelink/settings.json (same keys as the Windows app)."""
import json
import os

from gi.repository import GLib

FILE = os.path.join(GLib.get_user_config_dir(), "Daelink", "settings.json")
AUTOSTART = os.path.join(GLib.get_user_config_dir(), "autostart", "daelink.desktop")

# Stored as opt-outs so a missing value (older settings file) means the feature is on.
DEFAULTS = {
    "sound": "pc", "title": "Phone", "keepPhoneScreenOn": False, "noNotifications": False, "noCodeCopy": False,
    "noFingerprint": False, "saveTo": None, "sendTo": None, "lastPlace": None, "filesThumbs": False,
    "filesPreview": False, "phoneKeys": None, "noUpdateCheck": False, "noAutoUpdate": False,
    # Linux only: where the phone was last reached when both were on the same Wi-Fi, and which phone that was.
    "phoneAddress": None, "phoneId": None, "welcomed": False,
    # The Azure VM control link (see vms.py); empty until the user pastes it.
    "vmControl": None,
}


class Settings:
    def __init__(self):
        self.__dict__.update(DEFAULTS)

    @classmethod
    def load(cls, file=None):
        s = cls()
        try:
            with open(file or FILE, encoding="utf-8") as f:
                data = json.load(f)
            if isinstance(data, dict):
                for k in DEFAULTS:
                    if k in data:
                        setattr(s, k, data[k])
        except (OSError, ValueError):
            pass
        if s.sound != "phone":
            s.sound = "pc"
        if not isinstance(s.title, str) or not s.title.strip():
            s.title = "Phone"
        if not isinstance(s.phoneKeys, list):
            s.phoneKeys = None
        if not isinstance(s.vmControl, str):
            s.vmControl = None
        return s

    def save(self, file=None):
        file = file or FILE
        os.makedirs(os.path.dirname(file), exist_ok=True)
        tmp = file + ".tmp"
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump({k: getattr(self, k) for k in DEFAULTS}, f)
        os.replace(tmp, file)


def autostart_enabled():
    return os.path.isfile(AUTOSTART)


def set_autostart(on, launcher):
    """Start with the desktop session, in the tray (XDG autostart entry)."""
    if not on:
        try:
            os.remove(AUTOSTART)
        except FileNotFoundError:
            pass
        return
    os.makedirs(os.path.dirname(AUTOSTART), exist_ok=True)
    with open(AUTOSTART, "w", encoding="utf-8") as f:
        f.write("[Desktop Entry]\nType=Application\nName=Daelink\nComment=Your devices. One place.\n"
                "Exec=%s --tray\nIcon=tech.daelus.Daelink\nTerminal=false\nX-GNOME-Autostart-enabled=true\n"
                % desktop_quote(launcher))


def desktop_quote(arg):
    """Quote one argument for a desktop entry Exec line (Desktop Entry spec: double quotes, backslash escapes)."""
    out = ""
    for ch in arg:
        if ch in '"`$\\':
            out += "\\" + ch
        elif ch == "%":
            out += "%%"
        else:
            out += ch
    return '"' + out + '"'
