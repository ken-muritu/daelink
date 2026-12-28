"""The Daelink panel, tray icon and application."""
import os
import re
import shutil
import sys
import threading
import time

import gi

gi.require_version("Gtk", "4.0")
gi.require_version("Gdk", "4.0")
gi.require_version("GdkPixbuf", "2.0")
from gi.repository import Gdk, GdkPixbuf, Gio, GLib, Gtk  # noqa: E402

from . import APP_ID, __version__, adb, desktop, laptops, mirror as mirror_mod, net, notifier, others, settings as settings_mod, update, vms  # noqa: E402
from .mirror import Mirror  # noqa: E402
from .phone import Phone  # noqa: E402
from .qrcodegen import QrCode  # noqa: E402
from .tray import Item, Tray  # noqa: E402

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))  # the folder holding the daelink package

CSS = """
window.daelink { background: #F6F2EB; color: #0D1424; }
.dl-header { background: #0D1424; padding: 12px 18px; }
.daelink label.dl-title { color: #F6F2EB; font-weight: 600; font-size: 16px; }
.daelink label.dl-tag { color: #D9A54C; font-size: 11px; }
.daelink button { background: #F6F2EB; color: #1C2B4A; border: 1px solid #1C2B4A; border-radius: 4px;
  font-weight: 600; box-shadow: none; text-shadow: none; min-height: 30px; }
.daelink button:hover { background: #E8DFD0; }
.daelink button:active { background: #E7BE74; }
.daelink button:disabled { color: #9aa3b2; border-color: #B4BBC6; }
.daelink button.dl-primary { background: #D9A54C; color: #0D1424; border-color: #D9A54C; }
.daelink button.dl-primary:hover { background: #E7BE74; }
.daelink button.dl-primary:disabled { background: #E8DFD0; border-color: #E8DFD0; color: #5B667A; }
.daelink checkbutton, .daelink label { color: #0D1424; }
.daelink .dl-muted { color: #5B667A; }
.daelink .dl-off { color: #B4BBC6; }
.daelink .dl-on { color: #1C2B4A; }
.daelink .dl-hot { color: #B22222; }
.daelink .dl-group { color: #1C2B4A; font-weight: 600; }
.daelink .dl-hint { color: #5B667A; font-size: 11px; }
.daelink entry, .daelink textview { background: white; color: #0D1424; }
.daelink frame.dl-box { border: 1px solid #B4BBC6; border-radius: 4px; padding: 6px 10px; }
"""


def find_tools():
    """(scrcpy, adb): the bundled pair beside the app, else a matching pair from the system. None when missing."""
    dirs = []
    if os.environ.get("DAELINK_SCRCPY_DIR"):
        dirs.append(os.environ["DAELINK_SCRCPY_DIR"])
    for base in (ROOT, os.path.dirname(ROOT)):
        try:
            dirs += sorted((os.path.join(base, d) for d in os.listdir(base) if d.startswith("scrcpy-linux")), reverse=True)
        except OSError:
            pass
    for d in dirs:
        s, a = os.path.join(d, "scrcpy"), os.path.join(d, "adb")
        if os.access(s, os.X_OK) and os.access(a, os.X_OK):
            return s, a
    s, a = shutil.which("scrcpy"), shutil.which("adb")
    return (s, a) if s and a else None


def find_icon():
    for p in (os.path.join(os.path.dirname(ROOT), "daelink.png"), os.path.join(os.path.dirname(ROOT), "assets", "daelink.png")):
        if os.path.isfile(p):
            return p
    return None


def icon_pixmaps(path, sizes=(22, 32, 48)):
    """The app icon as StatusNotifierItem pixmaps: (width, height, ARGB32 bytes in network order)."""
    out = []
    if not path:
        return out
    for size in sizes:
        try:
            pb = GdkPixbuf.Pixbuf.new_from_file_at_scale(path, size, size, True)
        except GLib.Error:
            continue
        if not pb.get_has_alpha():
            pb = pb.add_alpha(False, 0, 0, 0)
        w, h, stride, px = pb.get_width(), pb.get_height(), pb.get_rowstride(), pb.get_pixels()
        argb = bytearray(w * h * 4)
        for y in range(h):
            row = px[y * stride:y * stride + w * 4]
            argb[y * w * 4 + 0:(y + 1) * w * 4:4] = row[3::4]
            argb[y * w * 4 + 1:(y + 1) * w * 4:4] = row[0::4]
            argb[y * w * 4 + 2:(y + 1) * w * 4:4] = row[1::4]
            argb[y * w * 4 + 3:(y + 1) * w * 4:4] = row[2::4]
        out.append((w, h, bytes(argb)))
    return out


def launcher_path():
    """The command that starts Daelink (used for the autostart entry)."""
    for p in (os.environ.get("DAELINK_LAUNCHER"), os.path.join(ROOT, "daelink"),
              os.path.join(os.path.dirname(ROOT), "daelink")):
        if p and os.path.isfile(p):
            return os.path.abspath(p)
    return os.path.abspath(sys.argv[0])


class StatusRow(Gtk.Box):
    """One status line made of (icon, text, style) parts, e.g. tether / Wi-Fi / Bluetooth or battery / heat / data."""
    def __init__(self):
        super().__init__(orientation=Gtk.Orientation.HORIZONTAL, spacing=12)
        self.theme = Gtk.IconTheme.get_for_display(Gdk.Display.get_default())

    def show_parts(self, parts):
        child = self.get_first_child()
        while child is not None:
            nxt = child.get_next_sibling()
            self.remove(child)
            child = nxt
        for icons, text, style in parts:
            box = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=4)
            name = next((i for i in icons if self.theme.has_icon(i)), None)
            if name is not None:
                img = Gtk.Image.new_from_icon_name(name)
                img.set_pixel_size(16)
                img.add_css_class(style)
                box.append(img)
            lab = Gtk.Label(label=text, xalign=0)
            lab.add_css_class(style)
            lab.set_ellipsize(3)
            box.append(lab)
            self.append(box)


def battery_icons(level, charging):
    step = min(100, max(0, int(round(level / 10.0)) * 10))
    return ["battery-level-%d%s-symbolic" % (step, "-charging" if charging else ""),
            "battery-good-charging-symbolic" if charging else "battery-good-symbolic", "battery-symbolic"]


def link_parts(text):
    icons = {"USB tether": ["network-wired-symbolic", "drive-removable-media-usb-symbolic"],
             "Wi-Fi": ["network-wireless-symbolic", "network-wireless-signal-excellent-symbolic"],
             "Bluetooth": ["bluetooth-active-symbolic", "bluetooth-symbolic"]}
    return [(icons[m.group(1)], "Tether" if m.group(1) == "USB tether" else m.group(1),
             "dl-on" if m.group(2) == "on" else "dl-off")
            for m in re.finditer(r"(USB tether|Wi-Fi|Bluetooth): (on|off)", text)]


def health_parts(text):
    parts = []
    for part in text.split(" · "):
        if not part:
            continue
        b = re.match(r"Battery (\d+)%", part)
        if b:
            parts.append((battery_icons(int(b.group(1)), "charging" in part), b.group(1) + "%", "dl-muted"))
        elif "°C" in part:
            hot = "(hot)" in part
            parts.append((["temperature-symbolic", "sensors-temperature-symbolic"], part.replace(" (hot)", ""),
                          "dl-hot" if hot else "dl-muted"))
        elif part.startswith("Data: "):
            parts.append((["network-cellular-signal-excellent-symbolic", "network-cellular-symbolic"], part[6:], "dl-muted"))
        else:
            parts.append((["phone-symbolic", "smartphone-symbolic"], part, "dl-muted"))
    return parts


class Panel(Gtk.ApplicationWindow):
    def __init__(self, app):
        super().__init__(application=app, title="Daelink")
        self.app = app
        self.settings = settings_mod.Settings.load()
        self.mirror = Mirror(self.settings, self.set_status, lambda: self.per_mm)
        self.mirror.on_exit = lambda: GLib.idle_add(self._mirror_closed)
        self.phone = Phone(self.mirror, self.set_status)
        self.phone.on_unapproved = lambda: GLib.idle_add(lambda: (self.pair_dialog(), False)[-1])
        self.per_mm = None
        self.busy = self.quitting = self.connected_once = self.polling = False
        self.last_heat_warn = self.last_battery_warn = 0.0
        self.transfer = None
        self.pending_copy = None
        self.buttons = []
        self.release = None  # the newest release, once GitHub has answered
        self.release_asked = 0.0
        self.update_target = None  # "laptop" or "phone"
        self.auto_tried = None
        self.hotkey_text = ""  # set once the desktop confirms the global key

        self.add_css_class("daelink")
        self.set_resizable(False)
        self.set_default_size(360, -1)
        self.other_box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=6)
        self.set_icon_name(APP_ID)

        outer = Gtk.Box(orientation=Gtk.Orientation.VERTICAL)
        self.set_child(outer)
        header = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=12)
        header.add_css_class("dl-header")
        icon = find_icon()
        if icon:
            img = Gtk.Image.new_from_file(icon)
            img.set_pixel_size(36)
            header.append(img)
        titles = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, valign=Gtk.Align.CENTER)
        t = Gtk.Label(label="Daelink", xalign=0)
        t.add_css_class("dl-title")
        tag = Gtk.Label(label="Your devices. One place.", xalign=0)
        tag.add_css_class("dl-tag")
        titles.append(t)
        titles.append(tag)
        header.append(titles)
        outer.append(header)

        body = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=6)
        for side in ("top", "bottom", "start", "end"):
            getattr(body, "set_margin_" + side)(14 if side in ("top", "bottom") else 18)
        # Two columns, each scrolling when the screen is short, so nothing is ever cut off.
        columns = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL)
        outer.append(columns)
        columns.append(self._scrolled(body))

        self.devices = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=8)
        body.append(self.devices)
        tools = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=6)
        for side in ("top", "bottom", "end"):
            getattr(tools, "set_margin_" + side)(14 if side != "end" else 18)
        tools.set_size_request(324, -1)
        side_column = self._scrolled(tools)
        side_column.set_visible(False)
        columns.append(side_column)
        body.append(self.other_box)
        more = Gtk.ToggleButton(label="Phone tools and settings")
        more.connect("toggled", lambda b: side_column.set_visible(b.get_active()))
        body.append(more)
        add_phone = Gtk.Button(label="Add a phone...")
        add_phone.connect("clicked", lambda _b: self.add_phone_dialog())
        body.append(add_phone)
        self.render_devices()
        self.render_others()

        primary = self._button("Connect by cable", lambda: self.run(self.phone.connect_cable))
        primary.add_css_class("dl-primary")
        tools.append(primary)
        tools.append(self._button("Connect by Wi-Fi", lambda: self.run(self.phone.connect_wifi)))
        tools.append(self._button("Check / fix the connection", lambda: self.run(self.phone.reset)))
        row = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=6, homogeneous=True)
        row.append(self._button("USB tethering on", lambda: self.run(self.phone.turn_on_usb_tether)))
        row.append(self._button("Transfer files...", lambda: self.open_transfer(None), blocks=False))
        tools.append(row)
        row = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=6, homogeneous=True)
        row.append(self._button("Connect by QR code...", self.pair_dialog, blocks=False))
        self.toggle_button = self._button("Show/hide phone", lambda: self.toggle_phone(True), blocks=False)
        row.append(self.toggle_button)
        tools.append(row)

        box = Gtk.Frame()
        box.add_css_class("dl-box")
        inner = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=2)
        lab = Gtk.Label(label="Phone sound plays on", xalign=0)
        lab.add_css_class("dl-group")
        inner.append(lab)
        radios = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=24)
        self.rb_pc = Gtk.CheckButton(label="This PC")
        self.rb_phone = Gtk.CheckButton(label="The phone", group=self.rb_pc)
        (self.rb_pc if self.settings.sound == "pc" else self.rb_phone).set_active(True)
        self.rb_pc.connect("toggled", lambda b: b.get_active() and self.set_sound("pc"))
        self.rb_phone.connect("toggled", lambda b: b.get_active() and self.set_sound("phone"))
        radios.append(self.rb_pc)
        radios.append(self.rb_phone)
        inner.append(radios)
        box.set_child(inner)
        tools.append(box)

        def screen_off(v):
            self.settings.keepPhoneScreenOn = not v
            self.save_settings()
            self.set_status("Applies the next time the phone window opens." if self.mirror.is_open else "Saved.")

        def start_up(v):
            try:
                settings_mod.set_autostart(v, launcher_path())
            except OSError as ex:
                self.set_status("Could not change start-up: " + str(ex))

        tools.append(self._check("Phone screen off while mirroring", not self.settings.keepPhoneScreenOn, screen_off))
        tools.append(self._check("Show phone notifications here", not self.settings.noNotifications,
                                lambda v: (setattr(self.settings, "noNotifications", not v), self.save_settings())))
        tools.append(self._check("Copy codes (OTP, M-Pesa) to the clipboard", not self.settings.noCodeCopy,
                                lambda v: (setattr(self.settings, "noCodeCopy", not v), self.save_settings())))
        tools.append(self._check("Start when I log in (in the tray)", settings_mod.autostart_enabled(), start_up))

        tools.append(self._check("Check for updates", not self.settings.noUpdateCheck, self._set_update_check))
        tools.append(self._check("Install updates automatically", not self.settings.noAutoUpdate, self._set_auto_update))

        self.update_button = self._button("", lambda: self.run(self._install_update))
        self.update_button.add_css_class("dl-primary")
        self.update_button.set_visible(False)
        body.append(self.update_button)

        self.links = StatusRow()
        self.health = StatusRow()
        self.status = Gtk.Label(xalign=0, yalign=0, wrap=True)
        self.status.set_size_request(324, 64)
        self.status.set_max_width_chars(42)
        body.append(self.links)
        body.append(self.health)
        body.append(self.status)

        drop = Gtk.DropTarget.new(Gdk.FileList, Gdk.DragAction.COPY)
        drop.connect("drop", self._dropped)
        self.add_controller(drop)
        self.connect("close-request", self._close_request)
        self.connect("notify::is-active", self._active_changed)

        GLib.timeout_add_seconds(45, lambda: (self.check_updates(), False)[1])  # soon after start, even in the tray
        GLib.timeout_add_seconds(4 * 3600, lambda: (self.check_updates(), True)[1])
        GLib.timeout_add_seconds(60, self._refresh_tick)
        GLib.timeout_add_seconds(6, self._notice_tick)

    # ----- updates -----

    def check_updates(self):
        """Offers a newer laptop app first, then a newer phone app."""
        def work():
            if self.settings.noUpdateCheck:
                GLib.idle_add(self._offer, None, "")
                return
            wait = 6 * 3600 if self.release else 600  # ask again sooner while there has been no answer
            if not self.release_asked or time.monotonic() - self.release_asked > wait:
                self.release_asked = time.monotonic()
                self.release = update.latest() or self.release
            release, target, label = self.release, None, ""
            if os.environ.get("DAELINK_DEBUG"):
                print("update: latest=%s this=%s" % (release and release["version"], __version__),
                      file=sys.stderr, flush=True)
            if release is not None:
                if update.newer(release["version"], __version__):
                    if update.LINUX_ASSET in release["assets"]:
                        target, label = "laptop", "Update Daelink to " + release["version"]
                elif update.APK_ASSET in release["assets"]:
                    serial = adb.any_ready(self.mirror.serial)
                    old = update.phone_version(serial) if serial else None
                    if old and update.newer(release["version"], old):
                        target, label = "phone", "Update the phone app to " + release["version"]
            GLib.idle_add(self._offer, target, label)

        threading.Thread(target=work, daemon=True).start()

    def _offer(self, target, label):
        self.update_target = target
        self.update_button.set_label(label)
        self.update_button.set_visible(target is not None)
        # Install by itself when nobody is using the phone window (never interrupt a mirroring session), once per version.
        key = (target, self.release and self.release["version"])
        if (target and not self.settings.noAutoUpdate and not self.busy and not self.mirror.is_open
                and key != self.auto_tried):
            self.auto_tried = key
            self.run(self._install_update)
        return False

    def _set_auto_update(self, on):
        self.settings.noAutoUpdate = not on
        self.save_settings()
        self.check_updates()

    def _set_update_check(self, on):
        self.settings.noUpdateCheck = not on
        self.save_settings()
        self.check_updates()

    def _install_update(self):
        """Runs off the UI thread, from the update button."""
        release = self.release
        try:
            if self.update_target == "phone":
                serial = adb.any_ready(self.mirror.serial)
                if serial is None:
                    self.set_status("Connect the phone first, then update its app.")
                    return
                self.set_status("Updating the app on the phone...")
                update.update_phone(serial, release)
                self.set_status("The phone app is now " + release["version"] + ".")
            elif self.update_target == "laptop":
                self.set_status("Downloading Daelink " + release["version"] + "...")
                launcher = update.install_laptop(release)
                self.set_status("Installed. Restarting Daelink...")
                update.restart(launcher)
                GLib.idle_add(self.quit)
        except update.UpdateError as ex:
            self.set_status(str(ex))

    # ----- widgets -----

    def _button(self, text, action, blocks=True):
        b = Gtk.Button(label=text)
        b.connect("clicked", lambda _b: action())
        if blocks:
            self.buttons.append(b)
        return b

    def _check(self, text, on, changed):
        c = Gtk.CheckButton(label=text, active=on)
        c.connect("toggled", lambda b: changed(b.get_active()))
        return c

    def save_settings(self):
        try:
            self.settings.save()
        except OSError as ex:
            self.set_status("Could not save the setting: " + str(ex))

    def set_hotkey_text(self, text):
        self.hotkey_text = text
        self.toggle_button.set_label("Show/hide (%s)" % text if text else "Show/hide phone")

    # ----- status -----

    def set_status(self, text):
        """Safe from any thread."""
        GLib.idle_add(self._set_status, text)

    def _set_status(self, text):
        if os.environ.get("DAELINK_DEBUG"):
            print("status: " + text, file=sys.stderr, flush=True)
        self.status.set_label(text)
        tip = "Daelink: " + text
        self.app.tray.set_tooltip(tip if len(tip) <= 63 else tip[:60] + "...")
        return False

    def _update_per_mm(self):
        """Window units per millimetre of the screen this panel is on (for the life-size phone window)."""
        display = Gdk.Display.get_default()
        mon = None
        surface = self.get_surface()
        if surface is not None:
            mon = display.get_monitor_at_surface(surface)
        if mon is None:
            mons = display.get_monitors()
            mon = mons.get_item(0) if mons.get_n_items() else None
        self.per_mm = None
        self.mirror.one_to_one = lambda: (
            mon is not None and mon.get_scale_factor() == 1 and getattr(mon, "get_scale", lambda: 1)() == 1)
        if mon is not None:
            g, mm_w, mm_h = mon.get_geometry(), mon.get_width_mm(), mon.get_height_mm()
            if mm_w > 0 and mm_h > 0 and g.width > 0 and g.height > 0:
                # One scale for both directions (screen pixels are square; the reported millimetres are rounded),
                # measured along the diagonal, so the phone window keeps the phone's proportions.
                s = (g.width ** 2 + g.height ** 2) ** 0.5 / (mm_w ** 2 + mm_h ** 2) ** 0.5
                self.per_mm = (s, s)

    # ----- running phone actions -----

    def run(self, action):
        """Runs a blocking phone action off the UI thread, one at a time."""
        if self.busy:
            self.set_status("Still working on the last step...")
            return
        self.busy = True
        self._update_per_mm()
        self.set_cursor(Gdk.Cursor.new_from_name("progress", None))
        for b in self.buttons:
            b.set_sensitive(False)

        def work():
            try:
                action()
            except Exception as ex:  # noqa: BLE001 - report anything, like the Windows app
                self.set_status("Something went wrong: " + str(ex))
            l = h = ""
            try:
                l, h = net.links(), self.phone.health()
            except Exception:  # noqa: BLE001
                pass
            GLib.idle_add(done, l, h)

        def done(l, h):
            self.busy = False
            self.set_cursor(None)
            for b in self.buttons:
                b.set_sensitive(True)
            self.show_info(l, h)
            self.check_updates()
            return False

        threading.Thread(target=work, daemon=True).start()

    def refresh_info(self):
        def work():
            try:
                l, h = net.links(), self.phone.health()
            except Exception:  # noqa: BLE001
                l = h = ""
            GLib.idle_add(lambda: self.show_info(l, h) and False)

        threading.Thread(target=work, daemon=True).start()

    def _refresh_tick(self):
        if not self.busy and not self.quitting:
            self.refresh_info()
        return not self.quitting

    def _mirror_closed(self):
        if not self.busy and not self.quitting:
            self.refresh_info()
        return False

    def show_info(self, l, h):
        if l:
            self.links.show_parts(link_parts(l))
        if not h:
            return
        self.health.show_parts(health_parts(h))
        now = time.monotonic()
        if Phone.is_hot(h) and (self.last_heat_warn == 0 or now - self.last_heat_warn > 15 * 60):
            self.last_heat_warn = now
            t = re.search(r"[\d.]+ °C", h)
            self.app.notes.show("Your phone is hot (%s)" % (t.group(0) if t else ""),
                                "Turn the phone screen off while mirroring, or take it off the charger for a while.")
        b = re.search(r"Battery (\d+)%", h)
        if b and int(b.group(1)) <= 15 and (self.last_battery_warn == 0 or now - self.last_battery_warn > 30 * 60):
            self.last_battery_warn = now
            self.app.notes.show("Phone battery %s%%" % b.group(1), "Plug the phone in soon.")

    # ----- notifications from the phone -----

    def _notice_tick(self):
        if self.quitting:
            return False
        if self.polling or self.busy or (self.settings.noNotifications and self.settings.noCodeCopy):
            return True
        self.polling = True

        def work():
            fresh = None
            try:
                serial = adb.any_ready(self.mirror.serial)
                if serial is not None:
                    fresh = notifier.poll(serial)
            except Exception:  # noqa: BLE001
                fresh = None
            GLib.idle_add(done, fresh)

        def done(fresh):
            self.polling = False
            for n in (fresh or [])[:3]:
                app_name = notifier.app_name(n.package)
                if n.code is not None and not self.settings.noCodeCopy:
                    kind = "M-Pesa code " if n.code_kind == "M-Pesa" else "Code "
                    if desktop.copy_text(n.code, self.is_active()):
                        self.app.notes.show(kind + n.code + " copied", app_name + ": " + n.text, ("app", n.package))
                    else:
                        self.app.notes.show(kind + n.code + " · click to copy", app_name + ": " + n.text,
                                            ("copy", n.code), "Copy")
                elif not self.settings.noNotifications:
                    self.app.notes.show(app_name + (" · " + n.title if n.title else ""), n.text, ("app", n.package))
            return False

        threading.Thread(target=work, daemon=True).start()
        return True

    def notice_clicked(self, tag):
        if tag[0] == "app":
            pkg = tag[1]
            threading.Thread(target=lambda: self.phone.open_app(pkg), daemon=True).start()
        elif tag[0] == "copy":
            # Wayland only lets the focused window set the clipboard: come to the front, then copy.
            self.pending_copy = tag[1]
            self.set_visible(True)
            self.present()
            if self.is_active():
                self._active_changed()

    def _active_changed(self, *_a):
        if self.pending_copy is not None and self.is_active():
            code, self.pending_copy = self.pending_copy, None
            Gdk.Display.get_default().get_clipboard().set(code)
            self.set_status("Code " + code + " copied.")

    # ----- phone window -----

    def toggle_phone(self, from_click=False):
        """
        Hides the phone window when it is open, otherwise finds the phone and opens it.
        Linux desktops (Wayland) do not let one app minimise another app's window, so hiding closes the
        phone window and showing opens it again; the phone itself is not touched.
        """
        if self.mirror.is_open:
            threading.Thread(target=self.mirror.stop, daemon=True).start()
            self.set_status("Phone window hidden. Press %s or click again to bring it back." % (self.hotkey_text or "Show/hide"))
            return
        if from_click:
            self.show_panel(True)
        elif not self.busy:
            self.connected_once = True
            self.run(self.phone.connect_auto)

    def show_panel(self, connect):
        """Show the panel; when connect is set and no phone window is open, find the phone too."""
        self.check_updates()
        first = not self.connected_once
        self.connected_once = True
        self.set_visible(True)
        self.present()
        if not self.settings.welcomed:
            GLib.idle_add(self.welcome)
            return
        if (connect or first) and not self.mirror.is_open:
            self.run(self.phone.connect_auto)
        elif not self.busy:
            self.refresh_info()

    def _close_request(self, *_a):
        if self.quitting:
            return False
        # The close button hides to the tray; Quit in the tray menu exits. With no tray, minimise instead.
        if self.app.tray.available:
            self.set_visible(False)
        else:
            self.minimize()
        return True

    def quit(self):
        self.quitting = True
        self.app.tray.stop()
        self.mirror.stop()  # otherwise the phone window outlives Daelink and the next start opens a second one
        if self.transfer is not None:
            self.transfer._destroyed()
            self.transfer.destroy()
        self.app.quit()

    def set_sound(self, where):
        if where == self.settings.sound:
            return
        self.settings.sound = where
        self.save_settings()
        self.app.tray.refresh()
        label = "PC" if where == "pc" else "phone"
        serial = self.mirror.serial
        if self.mirror.is_open and serial is not None:
            # scrcpy picks audio at start-up, so reopen the window with the new setting.
            def reopen():
                self.mirror.stop()
                self.mirror.start(serial)
                self.set_status("Phone sound now plays on the " + label + ".")
            self.run(reopen)
        else:
            self.set_status("Phone sound now plays on the " + label + ".")

    # ----- files -----

    def open_transfer(self, dropped):
        from .files import TransferWindow  # the Files window is only built when it is first opened
        if self.transfer is None:
            self.transfer = TransferWindow(self.app, lambda: adb.any_ready(self.mirror.serial), self.settings)
            # Runs after the Files window's own handler, so only when it really closes (not mid-transfer).
            self.transfer.connect("close-request", lambda *_a: setattr(self, "transfer", None))
        if dropped:
            self.transfer.add_local(dropped)
        self.transfer.set_visible(True)
        self.transfer.present()

    def _dropped(self, _target, value, _x, _y):
        paths = [f.get_path() for f in value.get_files() if f.get_path()]
        if paths:
            self.open_transfer(paths)
        return bool(paths)

    # ----- pair over Wi-Fi -----

    def pair_dialog(self):
        d = Gtk.Window(title="Connect by QR code", transient_for=self, modal=True, resizable=False)
        d.add_css_class("daelink")
        box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=6)
        for side in ("top", "bottom", "start", "end"):
            getattr(box, "set_margin_" + side)(14)
        help_ = Gtk.Label(wrap=True, xalign=0, max_width_chars=44, label=(
            "Phone and laptop on the same Wi-Fi. On the phone: Settings › Developer options › Wireless debugging › "
            "Pair device with QR code, then scan this. Android 11 or newer."))
        addr, code = Gtk.Entry(), Gtk.Entry()
        code.set_max_width_chars(12)
        ok = Gtk.Button(label="Pair", halign=Gtk.Align.END)
        ok.add_css_class("dl-primary")
        box.append(help_)
        name, password, text = self.phone.new_qr()
        picture = qr_picture(text)
        box.append(picture)
        setup = Gtk.ToggleButton(label="New phone? Show the setup code")

        def swap(button):
            if button.get_active():
                help_.set_label("Scan this with the phone's normal camera. It opens a checklist for the phone's settings.")
            else:
                help_.set_label(first_help)
            picture.set_paintable(qr_picture(SETUP_URL if button.get_active() else text).get_paintable())
            button.set_label("Back to the connect code" if button.get_active() else "New phone? Show the setup code")

        first_help = help_.get_label()
        setup.connect("toggled", swap)
        box.append(setup)
        box.append(Gtk.Label(wrap=True, xalign=0, max_width_chars=44, label=(
            "Or choose \"Pair device with pairing code\" on the phone and type what it shows:")))
        box.append(Gtk.Label(label="IP address & port (e.g. 192.168.1.5:37123)", xalign=0))
        box.append(addr)
        box.append(Gtk.Label(label="Pairing code", xalign=0))
        box.append(code)
        box.append(ok)
        d.set_child(box)

        def go(*_a):
            a, c = addr.get_text().strip(), code.get_text().strip()
            d.destroy()
            if not re.fullmatch(r"[\d.]+:\d+", a) or not re.fullmatch(r"\d{6}", c):
                self.set_status("Type the IP address:port and the 6-digit code exactly as the phone shows them.")
                return
            self.run(lambda: self.phone.pair_wifi(a, c))

        ok.connect("clicked", go)
        addr.connect("activate", lambda *_a: code.grab_focus())
        code.connect("activate", go)
        closed = threading.Event()

        def on_close(*_a):
            closed.set()
            return False

        def wait_for_scan():
            def found():
                return closed.is_set()
            try:
                if self.phone.pair_qr(name, password, found):
                    GLib.idle_add(d.destroy)
            except Exception as ex:  # noqa: BLE001 - report anything, like run()
                self.set_status("Something went wrong: " + str(ex))

        d.connect("close-request", on_close)
        d.connect("destroy", on_close)
        threading.Thread(target=wait_for_scan, daemon=True).start()
        d.present()

    # ---- other laptops (Windows, over Tailscale) ---------------------------------------------------------------

    def welcome(self):
        """First run: one question, then straight into the right flow."""
        d, box = self._dialog("Welcome to Daelink")
        head = Gtk.Label(label="What do you want to link first?", xalign=0)
        head.add_css_class("dl-group")
        box.append(head)
        box.append(Gtk.Label(wrap=True, xalign=0, max_width_chars=44, label=(
            "Daelink puts your phone and your other laptops in one place. You can add more devices any time.")))

        def choose(fn):
            self.settings.welcomed = True
            self.save_settings()
            d.destroy()
            fn()
        phone = Gtk.Button(label="My phone")
        phone.add_css_class("dl-primary")
        phone.connect("clicked", lambda _b: choose(lambda: self.run(self.phone.connect_auto)))
        lap = Gtk.Button(label="A Windows laptop")
        lap.connect("clicked", lambda _b: choose(lambda: self.add_laptop_dialog(self, self.render_devices)))
        skip = Gtk.Button(label="Not now")
        skip.connect("clicked", lambda _b: choose(lambda: None))
        for b in (phone, lap, skip):
            box.append(b)
        d.connect("close-request", lambda *_a: (setattr(self.settings, "welcomed", True), self.save_settings(), False)[-1])
        d.present()

    def render_devices(self):
        """Home: one card per device with its state and one main action."""
        box = self.devices
        child = box.get_first_child()
        while child:
            nxt = child.get_next_sibling()
            box.remove(child)
            child = nxt
        lab = Gtk.Label(label="Your devices", xalign=0)
        lab.add_css_class("dl-group")
        box.append(lab)

        def fill(row, actions):
            child = row.get_first_child()
            while child:
                nxt = child.get_next_sibling()
                row.remove(child)
                child = nxt
            for text, fn, primary in actions:
                b = Gtk.Button(label=text)
                b.connect("clicked", lambda _b, fn=fn: fn())
                if primary:
                    b.add_css_class("dl-primary")
                row.append(b)

        def card(title, state_text, actions):
            f = Gtk.Frame()
            f.add_css_class("dl-box")
            inner = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=4)
            t = Gtk.Label(label=title, xalign=0)
            t.add_css_class("dl-group")
            state = Gtk.Label(label=state_text, xalign=0, wrap=True, max_width_chars=44)
            row = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=6, homogeneous=True)
            fill(row, actions)
            for w in (t, state, row):
                inner.append(w)
            f.set_child(inner)
            box.append(f)
            return state, row

        self.phone_state, _row = card("Phone", "Cable, Wi-Fi or away from home: Daelink finds the way.",
                                [("Open phone", lambda: self.run(self.phone.connect_auto), True),
                                 ("Add by QR...", self.pair_dialog, False)])
        for item in laptops.load():
            def gone(item=item):
                laptops.remove(item["name"])
                self.render_devices()

            def probe(item, state, row):
                res = laptops.check(item)
                if len(res) == 1:
                    text = "\u2717 " + res[0][1]
                elif not res[1][0]:
                    text = "\u2717 " + res[1][1]
                else:
                    text = "\u2713 Ready" if res[2][0] or res[3][0] else (
                        "\u2713 Terminal only. To see its screen, click Share this screen in Daelink there.")
                remove = ("Remove", gone, False)
                if not res[0][0] or (not res[1][0] and res[1][1] != laptops.REFUSED):
                    acts = [("Try again", self.render_devices, True), remove]
                elif not res[1][0]:
                    acts = [("Set up again", lambda: self.add_laptop_dialog(self, self.render_devices, item), True), remove]
                else:
                    acts = [("Terminal", lambda: self._laptop_do(laptops.open_terminal, item), not (res[2][0] or res[3][0])), remove]
                    if res[2][0]:
                        acts.insert(0, ("Desktop", lambda: self._desktop_dialog(item), not res[3][0]))
                    if res[3][0]:
                        acts.insert(0, ("Screen", lambda: self._laptop_do(laptops.open_screen, item), True))
                options = bool(res[0][0] and len(res) > 2 and res[1][0] and res[2][0])
                GLib.idle_add(lambda: (state.set_label(text), fill(row, acts),
                                       options and row.get_parent().append(self._desktop_options(item)), False)[-1])
            state, row = card(item["name"], "Checking...", [("Remove", gone, False)])
            threading.Thread(target=probe, args=(item, state, row), daemon=True).start()
        self._vm_card(card)
        add = Gtk.Button(label="Add a Windows laptop...")
        add.connect("clicked", lambda _b: self.add_laptop_dialog(self, self.render_devices))
        box.append(add)

    # ---- Azure VMs (control service on the laptop that holds the Remote Desktop windows) -------------------------

    def _vm_card(self, card):
        link = self.settings.vmControl
        if not link or not vms.parse(link):
            card("Azure VMs", "One tap to open and keep your four VMs connected.",
                 [("Set link...", self.vm_link_dialog, True)])
            return
        state, row = card("Azure VMs", "Checking...", [("Change link", self.vm_link_dialog, False)])

        def probe():
            try:
                st = vms.status(link)
                text = ("\u2713 " if all(v.get("up") for v in st.get("vms", [])) else "\u2717 ") + vms.summary(st)
                acts = [("Open all", lambda: self._vm_do(vms.open_all, link, "Opening the VMs..."), True)]
                acts += [("Reconnect " + v["name"], lambda n=v["name"]: self._vm_do(vms.reconnect, link, "Reconnecting...", n), False)
                         for v in st.get("vms", []) if not v.get("up")]
                acts += [("Resume watchdog" if st.get("paused") else "Pause watchdog",
                          lambda p=not st.get("paused"): self._vm_do(vms.set_paused, link, "Done.", p), False),
                         ("Open page", lambda: Gio.AppInfo.launch_default_for_uri(vms.page_url(link), None), False),
                         ("Refresh", self.render_devices, False)]
            except RuntimeError as ex:
                text = "\u2717 " + str(ex)
                acts = [("Try again", self.render_devices, True), ("Change link", self.vm_link_dialog, False)]
            GLib.idle_add(lambda: (state.set_label(text), self._fill_row(row, acts), False)[-1])
        threading.Thread(target=probe, daemon=True).start()

    def _fill_row(self, row, actions):
        child = row.get_first_child()
        while child:
            nxt = child.get_next_sibling()
            row.remove(child)
            child = nxt
        for text, fn, primary in actions:
            b = Gtk.Button(label=text)
            b.connect("clicked", lambda _b, fn=fn: fn())
            if primary:
                b.add_css_class("dl-primary")
            row.append(b)

    def _vm_do(self, fn, link, message, *args):
        self.set_status(message)

        def work():
            try:
                fn(link, *args)
                GLib.timeout_add_seconds(5, lambda: (self.render_devices(), False)[-1])
            except RuntimeError as ex:
                GLib.idle_add(lambda: (self.set_status(str(ex)), False)[-1])
        threading.Thread(target=work, daemon=True).start()

    def vm_link_dialog(self):
        d, box = self._dialog("Azure VMs link")
        box.append(Gtk.Label(wrap=True, xalign=0, max_width_chars=48, label=(
            "Paste the VM control link (it looks like http://100.x.x.x:8765/?t=...). It stays on this laptop, "
            "and works only on your Tailscale network.")))
        entry = Gtk.Entry(text=self.settings.vmControl or "")
        entry.set_width_chars(44)
        note = Gtk.Label(xalign=0, wrap=True, max_width_chars=48)
        ok = Gtk.Button(label="Save", halign=Gtk.Align.END)
        ok.add_css_class("dl-primary")
        for w in (entry, note, ok):
            box.append(w)

        def save(_b=None):
            text = entry.get_text().strip()
            if not text:
                self.settings.vmControl = None
            elif vms.parse(text):
                self.settings.vmControl = text
            else:
                note.set_label("That is not a VM control link.")
                return
            self.save_settings()
            d.destroy()
            self.render_devices()
        ok.connect("clicked", save)
        entry.connect("activate", save)
        d.present()

    def _link_setup(self):
        if not laptops.setup_link():
            self.set_status("No terminal program found. Install Tailscale from tailscale.com/download, then run: sudo tailscale up")

    def _desktop_options(self, item):
        """Where Desktop plays sound, and whether it sends this laptop's microphone. Used the next time it opens."""
        row = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=6, homogeneous=True)
        sound, mic = Gtk.Button(), Gtk.Button()

        def show():
            sound.set_label("Sound: " + laptops.SOUND[laptops.sound_of(item)])
            mic.set_label("Mic: " + ("On" if item.get("mic") is True else "Off"))

        def change(key, value):
            item[key] = value
            laptops.set_option(item["name"], key, value)
            show()

        sound.connect("clicked", lambda _b: change("sound", laptops.next_sound(item)))
        mic.connect("clicked", lambda _b: change("mic", item.get("mic") is not True))
        show()
        row.append(sound)
        row.append(mic)
        return row

    def _laptop_do(self, fn, item):
        try:
            fn(item)
        except (RuntimeError, OSError) as ex:
            self.set_status(str(ex))

    def _desktop_dialog(self, item):
        """Ask for the Windows password here, so no terminal window is needed. It is not saved."""
        d, box = self._dialog("Desktop: " + item["name"])
        box.append(Gtk.Label(label="Windows password for %s (not the PIN)" % item["user"], xalign=0))
        entry = Gtk.PasswordEntry(show_peek_icon=True)
        box.append(entry)

        def connect(*_):
            password = entry.get_text()
            if not password:
                return
            entry.set_text("")
            d.destroy()
            say = lambda text: GLib.idle_add(lambda: (self.set_status(text), False)[-1])  # noqa: E731
            self.set_status("Connecting to %s... Ctrl+Alt+Enter leaves full screen." % item["name"])

            def work():
                try:
                    laptops.open_desktop(item, password, say)
                except (RuntimeError, OSError) as ex:
                    say(str(ex))
            threading.Thread(target=work, daemon=True).start()

        entry.connect("activate", connect)
        button = Gtk.Button(label="Connect")
        button.add_css_class("suggested-action")
        button.connect("clicked", connect)
        box.append(button)
        d.present()

    def _scrolled(self, child):
        s = Gtk.ScrolledWindow(hscrollbar_policy=Gtk.PolicyType.NEVER, propagate_natural_height=True,
                               propagate_natural_width=True, child=child)
        monitors = Gdk.Display.get_default().get_monitors()
        high = monitors.get_item(0).get_geometry().height if monitors.get_n_items() else 768
        s.set_max_content_height(max(320, high - 180))  # the panel, the title bar and our header
        return s

    def render_others(self):
        box = self.other_box
        while box.get_first_child():
            box.remove(box.get_first_child())
        for phone in others.load():
            row = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=6)
            open_it = Gtk.Button(label="Open " + phone["name"], hexpand=True)
            open_it.connect("clicked", lambda _b, p=phone: self.open_other(p))
            drop = Gtk.Button(label="Remove")
            drop.connect("clicked", lambda _b, p=phone: (others.remove(p["address"]), self.phones_changed(),
                                                         self.set_status("Removed " + p["name"] + ".")))
            row.append(open_it)
            row.append(drop)
            box.append(row)

    def open_other(self, phone):
        self.run(lambda: others.open_phone(mirror_mod.scrcpy_path, phone, self.settings.sound, self.set_status))

    def phones_changed(self):
        self.render_others()
        self.get_application().rebuild_menu()

    def add_phone_dialog(self):
        d, box = self._dialog("Add a phone")
        name = Gtk.Entry(placeholder_text="A name, e.g. Spare phone")
        address = Gtk.Entry(placeholder_text="Address and debugging port, e.g. 100.64.0.5:5555")
        address.set_width_chars(44)
        problem = Gtk.Label(xalign=0, wrap=True)
        ok = Gtk.Button(label="Add")
        ok.add_css_class("dl-primary")

        def save(_b):
            n, a = name.get_text().strip(), address.get_text().strip()
            if not n or not others.is_address(a):
                problem.set_label("Give it a name and an address with a port.")
                return
            others.add(n, a)
            self.phones_changed()
            self.set_status("Added " + n + ".")
            d.close()

        ok.connect("clicked", save)
        for w in (name, address, problem, ok):
            box.append(w)
        d.present()

    def _dialog(self, title, parent=None):
        d = Gtk.Window(title=title, transient_for=parent or self, modal=True, resizable=False)
        d.add_css_class("daelink")
        box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=8)
        for side in ("top", "bottom", "start", "end"):
            getattr(box, "set_margin_" + side)(14)
        d.set_child(box)
        return d, box

    def add_laptop_dialog(self, parent, done, prefill=None):
        d, box = self._dialog("Add a Windows laptop", parent)
        ts = laptops.tailscale()
        if not ts["signed_in"]:
            box.append(Gtk.Label(wrap=True, xalign=0, max_width_chars=48, label=(
                "First, set up the private link on this laptop (it is how your laptops find each other, from any "
                "network). A terminal opens, installs it and asks you to sign in. Come back here when it says Done.")))
            link = Gtk.Button(label="Set up the private link")
            link.add_css_class("dl-primary")
            link.connect("clicked", lambda _b: self._link_setup())
            box.append(link)
            box.append(Gtk.Label(wrap=True, xalign=0, max_width_chars=48, label="Then close this and choose Add again."))
            d.present()
            return
        box.append(Gtk.Label(wrap=True, xalign=0, max_width_chars=48, label=(
            "1. On the Windows laptop install Tailscale (tailscale.com/download) and sign in with the same account.")))
        box.append(Gtk.Label(label="2. Which laptop is it?", xalign=0))
        addr, user = Gtk.Entry(placeholder_text="Tailscale address, e.g. 100.64.0.2"), Gtk.Entry(
            placeholder_text="Windows user name (the folder name under C:\\Users)")
        for p in laptops.windows_peers(ts):
            b = Gtk.Button(label="%s  (%s)%s" % (p["name"], p["ip"], "" if p["online"] else "  - offline"))
            b.connect("clicked", lambda _b, p=p: addr.set_text(p["ip"]))
            box.append(b)
        if prefill:
            addr.set_text(prefill["host"])
            user.set_text(prefill["user"])
        box.append(addr)
        box.append(user)
        out = Gtk.Entry(editable=False)
        out.set_visible(False)
        help_ = Gtk.Label(wrap=True, xalign=0, max_width_chars=48)
        show = Gtk.Button(label="3. Show the setup line")
        show.add_css_class("dl-primary")
        copy = Gtk.Button(label="Copy the line")
        copy.set_visible(False)
        for w in (show, out, copy, help_):
            box.append(w)
        state = {"srv": None, "closed": False}

        def go(_b):
            host, u = addr.get_text().strip(), user.get_text().strip()
            if not laptops.HOST_RE.match(host) or not laptops.USER_RE.match(u):
                help_.set_label("Fill in the address and the Windows user name first.")
                return
            try:
                state["srv"] = laptops.SetupServer(ts["ip"], laptops.ensure_key())
            except (RuntimeError, OSError, ValueError) as ex:
                help_.set_label(str(ex))
                return
            show.set_visible(False)
            out.set_text(state["srv"].line())
            out.set_visible(True)
            copy.set_visible(True)
            help_.set_label("On the Windows laptop: Start menu, type PowerShell, right-click it, Run as administrator. "
                            "Paste the line, press Enter. This window finishes by itself when it works.")
            item = {"name": host if not laptops.windows_peers(ts) else next(
                (p["name"] for p in ts["peers"] if p["ip"] == host), host), "user": u, "host": host}

            def wait():
                import time as _t
                end = _t.time() + 900
                while not state["closed"] and _t.time() < end:
                    if laptops.can_login(item):
                        laptops.add(item["name"], u, host)
                        GLib.idle_add(finish)
                        return
                    _t.sleep(3)

            def finish():
                done()
                d.destroy()
            threading.Thread(target=wait, daemon=True).start()

        def on_copy(_b):
            Gdk.Display.get_default().get_clipboard().set(out.get_text())
            copy.set_label("Copied")

        def closing(*_a):
            state["closed"] = True
            if state["srv"]:
                state["srv"].stop()
            return False
        show.connect("clicked", go)
        copy.connect("clicked", on_copy)
        d.connect("close-request", closing)
        d.connect("destroy", closing)
        d.present()


SETUP_URL = "https://daelink.daelus.co.ke/connect"


def qr_picture(text, scale=6, quiet=4):
    """The QR code for text as a picture: black on white with the quiet zone scanners need."""
    qr = QrCode.encode_text(text, QrCode.Ecc.MEDIUM)
    side = (qr.get_size() + 2 * quiet) * scale
    pixels = bytearray()
    for y in range(side):
        for x in range(side):
            dark = qr.get_module(x // scale - quiet, y // scale - quiet)  # False outside the code
            pixels += b"\0\0\0" if dark else b"\xff\xff\xff"
    texture = Gdk.MemoryTexture.new(side, side, Gdk.MemoryFormat.R8G8B8, GLib.Bytes.new(bytes(pixels)), side * 3)
    picture = Gtk.Picture.new_for_paintable(texture)
    picture.set_size_request(side, side)
    picture.set_halign(Gtk.Align.CENTER)
    return picture


class DaelinkApp(Gtk.Application):
    def __init__(self):
        super().__init__(application_id=APP_ID, flags=Gio.ApplicationFlags.HANDLES_COMMAND_LINE)
        self.panel = None
        self.tray = None
        self.notes = None
        self.hotkey = None
        self.add_main_option("tray", 0, GLib.OptionFlags.NONE, GLib.OptionArg.NONE, "Start hidden in the tray", None)
        self.add_main_option("toggle", 0, GLib.OptionFlags.NONE, GLib.OptionArg.NONE,
                             "Show or hide the phone window (bind this to a key)", None)
        self.add_main_option("quit", 0, GLib.OptionFlags.NONE, GLib.OptionArg.NONE, "Quit Daelink", None)
        self.add_main_option("version", 0, GLib.OptionFlags.NONE, GLib.OptionArg.NONE, "Print the version", None)

    def do_handle_local_options(self, options):
        if options.contains("version"):
            print("Daelink " + __version__)
            return 0
        return -1

    def do_startup(self):
        Gtk.Application.do_startup(self)
        css = Gtk.CssProvider()
        css.load_from_data(CSS.encode("utf-8")) if Gtk.get_minor_version() < 12 else css.load_from_string(CSS)
        Gtk.StyleContext.add_provider_for_display(Gdk.Display.get_default(), css, Gtk.STYLE_PROVIDER_PRIORITY_APPLICATION)

    def _build(self):
        """Returns False (after telling the user) when scrcpy is missing."""
        tools = find_tools()
        if tools is None:
            self._fatal("scrcpy was not found next to Daelink. Keep the scrcpy-linux folder from the Daelink "
                        "download beside the app, or install scrcpy and adb with your package manager.")
            return False
        mirror_mod.scrcpy_path, adb.path = tools
        icon = find_icon()
        self.hold()  # keep running while the panel is hidden in the tray
        # Ctrl+C, a logout or `kill` must close the phone window too, not leave it behind.
        for sig in (2, 15, 1):
            GLib.unix_signal_add(GLib.PRIORITY_DEFAULT, sig, lambda: self.panel.quit() or False)
        self.notes = desktop.Notifications(icon, lambda tag: self.panel.notice_clicked(tag))
        sound = lambda: self.panel.settings.sound  # noqa: E731
        self.menu = lambda: [
            Item("Open Daelink", lambda: self.panel.show_panel(False)),
            Item("Connect", lambda: self.panel.show_panel(True)),
            Item("Show/hide phone", lambda: self.panel.toggle_phone(True)),
            Item("Transfer files...", lambda: self.panel.open_transfer(None)),
            Item("Sound plays on", children=[
                Item("This PC", lambda: self.panel.rb_pc.set_active(True), "radio", lambda: sound() == "pc"),
                Item("The phone", lambda: self.panel.rb_phone.set_active(True), "radio", lambda: sound() == "phone")]),
            Item(kind="separator"),
            Item("Quit", lambda: self.panel.quit()),
        ]
        self.phone_rows = lambda: [Item("Open " + p["name"], lambda p=p: self.panel.open_other(p))
                                   for p in others.load()]
        menu = lambda: self.menu()[:3] + self.phone_rows() + self.menu()[3:]  # noqa: E731
        self.rebuild_menu = lambda: self.tray.set_items(menu())
        self.tray = Tray(APP_ID, "Daelink", icon_pixmaps(icon), menu(), lambda: self.panel.show_panel(False))
        self.panel = Panel(self)
        started = self.tray.start()
        if os.environ.get("DAELINK_DEBUG"):
            print("tray: %s" % ("shown" if started else "no tray on this desktop"), file=sys.stderr, flush=True)
        self.hotkey = desktop.GlobalShortcut(lambda: self.panel.toggle_phone(False), self._hotkey_state)
        self.hotkey.start()
        return True

    def _hotkey_state(self, ok, trigger):
        if os.environ.get("DAELINK_DEBUG"):
            print("hotkey: ok=%s trigger=%r tray=%s" % (ok, trigger, self.tray.available), file=sys.stderr, flush=True)
        self.panel.set_hotkey_text((trigger or "Ctrl+Alt+P") if ok else "")

    def _fatal(self, text):
        w = Gtk.ApplicationWindow(application=self, title="Daelink", resizable=False)
        box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=12)
        for side in ("top", "bottom", "start", "end"):
            getattr(box, "set_margin_" + side)(18)
        box.append(Gtk.Label(label=text, wrap=True, max_width_chars=48, xalign=0))
        b = Gtk.Button(label="Close", halign=Gtk.Align.END)
        b.connect("clicked", lambda *_a: w.destroy())
        box.append(b)
        w.set_child(box)
        w.present()

    def do_command_line(self, command_line):
        opts = command_line.get_options_dict()
        first = self.panel is None
        if opts.contains("quit"):
            if not first:
                self.panel.quit()
            return 0
        if first and not self._build():
            return 1
        if opts.contains("toggle"):
            self.panel.toggle_phone(False)
        elif first and opts.contains("tray"):
            if not self.tray.available:
                self.panel.show_panel(False)  # no tray on this desktop: never start invisible
        else:
            # One Daelink at a time; a second launch brings the first one forward and connects.
            self.panel.show_panel(not first)
        return 0


def main(argv=None):
    return DaelinkApp().run(sys.argv if argv is None else argv)
