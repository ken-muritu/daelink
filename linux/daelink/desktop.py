"""Desktop integration over standard freedesktop interfaces: notifications, global shortcut, clipboard, files."""
import os
import sys
import shutil
import subprocess

import gi

gi.require_version("Gdk", "4.0")
from gi.repository import Gdk, Gio, GLib  # noqa: E402

from . import APP_ID


def is_wayland():
    d = Gdk.Display.get_default()
    return d is not None and "Wayland" in type(d).__name__


class Notifications:
    """org.freedesktop.Notifications. Clicking a notification calls on_click(tag) with the tag it was sent with."""
    NAME, PATH = "org.freedesktop.Notifications", "/org/freedesktop/Notifications"

    def __init__(self, icon_path, on_click):
        self.icon, self.on_click, self.tags = icon_path or "", on_click, {}
        self.bus = None
        self.markup = None  # whether this desktop reads the text as markup; asked once
        try:
            self.bus = Gio.bus_get_sync(Gio.BusType.SESSION, None)
            self.bus.signal_subscribe(self.NAME, self.NAME, "ActionInvoked", self.PATH, None,
                                      Gio.DBusSignalFlags.NONE, self._invoked)
            self.bus.signal_subscribe(self.NAME, self.NAME, "NotificationClosed", self.PATH, None,
                                      Gio.DBusSignalFlags.NONE, self._closed)
        except GLib.Error:
            self.bus = None

    def _invoked(self, conn, sender, path, iface, signal, params):
        nid, _action = params.unpack()  # a click on the notification ("default") or on its button ("act")
        if nid in self.tags:
            self.on_click(self.tags.pop(nid))

    def _closed(self, conn, sender, path, iface, signal, params):
        self.tags.pop(params.unpack()[0], None)

    def show(self, title, text, tag=None, action_label="Open"):
        """tag: anything; when set the notification is clickable and on_click(tag) runs."""
        if self.bus is None:
            return
        if len(text) > 200:
            text = text[:197] + "..."
        if self.markup is None:
            try:
                caps = self.bus.call_sync(self.NAME, self.PATH, self.NAME, "GetCapabilities", None,
                                          GLib.VariantType("(as)"), Gio.DBusCallFlags.NONE, 3000, None).unpack()[0]
                self.markup = "body-markup" in caps
            except GLib.Error:
                self.markup = False
        body = GLib.markup_escape_text(text) if self.markup else text
        actions = ["default", action_label, "act", action_label] if tag is not None else []
        hints = {"desktop-entry": GLib.Variant("s", APP_ID)}
        # A code that still has to be clicked to be copied stays up longer than an ordinary notification.
        args = GLib.Variant("(susssasa{sv}i)", ("Daelink", 0, self.icon, title, body, actions, hints,
                                                 20000 if action_label == "Copy" else 6000))

        def done(bus, result):
            try:
                nid = bus.call_finish(result).unpack()[0]
            except GLib.Error:
                return
            if tag is not None:
                self.tags[nid] = tag
                if len(self.tags) > 200:
                    for k in sorted(self.tags)[:100]:
                        del self.tags[k]

        self.bus.call(self.NAME, self.PATH, self.NAME, "Notify", args, GLib.VariantType("(u)"),
                      Gio.DBusCallFlags.NONE, 5000, None, done)


def _debug(text):
    if os.environ.get("DAELINK_DEBUG"):
        print(text, file=sys.stderr, flush=True)


class GlobalShortcut:
    """
    Ctrl+Alt+P anywhere, through the XDG GlobalShortcuts portal (GNOME 48+, KDE Plasma, Hyprland).
    Where the desktop has no such portal, `daelink --toggle` can be bound to a key in the keyboard settings.
    """
    DEST, PATH = "org.freedesktop.portal.Desktop", "/org/freedesktop/portal/desktop"
    IFACE = "org.freedesktop.portal.GlobalShortcuts"

    def __init__(self, on_pressed, on_state):
        """on_state(ok: bool, trigger: str) is called once the desktop answers."""
        self.on_pressed, self.on_state = on_pressed, on_state
        self.bus = None
        self.session = None
        self._n = 0

    def start(self):
        try:
            # A connection of our own, so the app id can be registered before any other portal call on it.
            addr = Gio.dbus_address_get_for_bus_sync(Gio.BusType.SESSION, None)
            self.bus = Gio.DBusConnection.new_for_address_sync(
                addr, Gio.DBusConnectionFlags.AUTHENTICATION_CLIENT | Gio.DBusConnectionFlags.MESSAGE_BUS_CONNECTION,
                None, None)
        except GLib.Error:
            self.on_state(False, "")
            return
        try:
            self.bus.call_sync(self.DEST, self.PATH, "org.freedesktop.host.portal.Registry", "Register",
                               GLib.Variant("(sa{sv})", (APP_ID, {})), None, Gio.DBusCallFlags.NONE, 3000, None)
        except GLib.Error as ex:
            _debug("hotkey Register: " + ex.message)  # older portals have no registry; the desktop identifies the app itself
        self.bus.signal_subscribe(self.DEST, self.IFACE, "Activated", self.PATH, None,
                                  Gio.DBusSignalFlags.NONE, self._activated)
        self._request("CreateSession", lambda token: GLib.Variant("(a{sv})", ({
            "handle_token": GLib.Variant("s", token), "session_handle_token": GLib.Variant("s", "daelink")},)),
            self._created)

    def _request(self, method, make_args, on_response):
        self._n += 1
        token = "daelink%d" % self._n
        sender = self.bus.get_unique_name()[1:].replace(".", "_")
        path = "/org/freedesktop/portal/desktop/request/%s/%s" % (sender, token)
        sub = [0]

        def response(conn, s, p, i, sig, params):
            self.bus.signal_unsubscribe(sub[0])
            code, results = params.unpack()
            _debug("hotkey %s -> code %s %s" % (method, code, results))
            on_response(code, results)

        sub[0] = self.bus.signal_subscribe(self.DEST, "org.freedesktop.portal.Request", "Response", path, None,
                                           Gio.DBusSignalFlags.NONE, response)

        def called(bus, result):
            try:
                bus.call_finish(result)
            except GLib.Error as ex:
                _debug("hotkey %s failed: %s" % (method, ex.message))
                self.bus.signal_unsubscribe(sub[0])
                self.on_state(False, "")

        self.bus.call(self.DEST, self.PATH, self.IFACE, method, make_args(token), None,
                      Gio.DBusCallFlags.NONE, 10000, None, called)

    def _created(self, code, results):
        if code != 0 or "session_handle" not in results:
            self.on_state(False, "")
            return
        self.session = results["session_handle"]
        shortcut = ("toggle", {"description": GLib.Variant("s", "Show or hide the phone window"),
                               "preferred_trigger": GLib.Variant("s", "CTRL+ALT+p")})
        self._request("BindShortcuts", lambda token: GLib.Variant("(oa(sa{sv})sa{sv})", (
            self.session, [shortcut], "", {"handle_token": GLib.Variant("s", token)})), self._bound)

    def _bound(self, code, results):
        if code != 0:
            self.on_state(False, "")
            return
        trigger = ""
        for sid, props in results.get("shortcuts", []):
            if sid == "toggle":
                trigger = props.get("trigger_description", "")
        self.on_state(True, trigger)

    def _activated(self, conn, sender, path, iface, signal, params):
        session, shortcut_id = params.unpack()[:2]
        if session == self.session and shortcut_id == "toggle":
            self.on_pressed()


def copy_text(text, window_focused):
    """
    Puts text on the laptop clipboard. Returns True when it is known to be there.
    Wayland only lets the focused app set the clipboard, so in the background wl-copy (wl-clipboard) is used
    when it is installed; without it the caller offers a click-to-copy notification instead.
    """
    display = Gdk.Display.get_default()
    if display is None:
        return False
    if is_wayland() and not window_focused:
        tool = shutil.which("wl-copy")
        if tool is None:
            return False
        try:
            p = subprocess.run([tool, "--", text], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                               stderr=subprocess.DEVNULL, timeout=5)
            return p.returncode == 0
        except (OSError, subprocess.TimeoutExpired):
            return False
    display.get_clipboard().set(text)
    return True


def copy_files(paths):
    """Puts files on the clipboard so they can be pasted into a folder, email or chat (needs the window focused).
    False when this GTK is too old for it."""
    value = file_list(paths)
    if value is None:
        return False
    Gdk.Display.get_default().get_clipboard().set(value)
    return True


def file_list(paths):
    """Files as a value for the clipboard or a drag. None on GTK older than 4.8, which cannot build one."""
    try:
        return Gdk.FileList.new_from_list([Gio.File.new_for_path(p) for p in paths])
    except AttributeError:
        return None


def trash(path):
    """Moves a laptop file to the Trash. True when it is gone from its place."""
    try:
        Gio.File.new_for_path(path).trash(None)
    except GLib.Error:
        return False
    return not os.path.lexists(path)


def open_file(path):
    """Opens a file with the laptop's default app. Returns an error text, or None when it opened."""
    try:
        Gio.AppInfo.launch_default_for_uri(Gio.File.new_for_path(path).get_uri(), None)
        return None
    except GLib.Error as ex:
        return ex.message


def show_in_folder(path):
    """Opens the file manager with this file selected; falls back to opening its folder."""
    uri = Gio.File.new_for_path(path).get_uri()
    try:
        bus = Gio.bus_get_sync(Gio.BusType.SESSION, None)
        bus.call_sync("org.freedesktop.FileManager1", "/org/freedesktop/FileManager1", "org.freedesktop.FileManager1",
                      "ShowItems", GLib.Variant("(ass)", ([uri], "")), None, Gio.DBusCallFlags.NONE, 5000, None)
        return
    except GLib.Error:
        pass
    open_file(path if os.path.isdir(path) else os.path.dirname(path))
