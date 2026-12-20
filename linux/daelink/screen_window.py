"""The window for screen.py: another laptop's screen, with this laptop's mouse and keyboard."""
import threading

import gi

gi.require_version("Gdk", "4.0")
gi.require_version("Gtk", "4.0")
from gi.repository import Gdk, GdkPixbuf, Gio, GLib, Gtk  # noqa: E402

from . import screen  # noqa: E402

SHORTCUT = Gdk.ModifierType.CONTROL_MASK | Gdk.ModifierType.ALT_MASK | Gdk.ModifierType.SUPER_MASK


class ScreenWindow(Gtk.ApplicationWindow):
    def __init__(self, app, name, host, port, fetch_key):
        super().__init__(application=app, title=name + " - Daelink (F11: full screen)", default_width=1280, default_height=760)
        self.canvas = None
        self.size = None
        self.held = {}  # hardware key -> Windows key, so a release always matches its press
        self.buttons = set()
        self.pointer = None
        self.scrolled = 0.0
        self.picture = Gtk.Picture(can_shrink=True, hexpand=True, vexpand=True)
        self.note = Gtk.Label(label="Connecting to %s..." % name, wrap=True, margin_top=8, margin_bottom=8)
        box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL)
        box.append(self.note)
        box.append(self.picture)
        self.set_child(box)

        keys = Gtk.EventControllerKey(propagation_phase=Gtk.PropagationPhase.CAPTURE)
        keys.connect("key-pressed", self.key_pressed)
        keys.connect("key-released", self.key_released)
        self.add_controller(keys)
        motion = Gtk.EventControllerMotion()
        motion.connect("motion", self.moved)
        self.picture.add_controller(motion)
        click = Gtk.GestureClick(button=0)
        click.connect("pressed", lambda g, _n, x, y: self.press(g.get_current_button(), x, y))
        click.connect("released", lambda g, _n, x, y: self.release(g.get_current_button(), x, y))
        click.connect("cancel", lambda *_a: self.release_all())
        self.picture.add_controller(click)
        wheel = Gtk.EventControllerScroll(flags=Gtk.EventControllerScrollFlags.VERTICAL)
        wheel.connect("scroll", self.scroll)
        self.picture.add_controller(wheel)
        self.focus_watch = self.connect("notify::is-active", lambda *_a: None if self.is_active() else self.release_all())
        self.connect("close-request", self.closed)

        self.client = screen.Client(host, port, fetch_key, self.frame, self.say)
        self.ticks = GLib.timeout_add(15, self.flush_move)
        self.client.start()

    # ---- picture ----

    def on_main(self, fn):
        """Runs fn in the window's thread and waits, so frames are only acknowledged once they are on screen."""
        done = threading.Event()

        def work():
            try:
                fn()
            finally:
                done.set()
            return False
        GLib.idle_add(work, priority=GLib.PRIORITY_DEFAULT)
        while not done.wait(0.5):
            if self.client.closing.is_set():
                return

    def frame(self, w, h, tiles):
        parts = []
        for x, y, data in tiles:
            loader = GdkPixbuf.PixbufLoader.new_with_type("jpeg")
            try:
                loader.write(data)
                loader.close()
            except GLib.Error as ex:
                raise ValueError("bad tile") from ex
            parts.append((x, y, loader.get_pixbuf()))
        self.on_main(lambda: self.draw(w, h, parts))

    def draw(self, w, h, parts):
        if self.size != (w, h):
            self.canvas = GdkPixbuf.Pixbuf.new(GdkPixbuf.Colorspace.RGB, False, 8, w, h)
            self.canvas.fill(0x000000FF)
            self.size = (w, h)
        for x, y, p in parts:
            p.copy_area(0, 0, min(p.get_width(), w - x), min(p.get_height(), h - y), self.canvas, x, y)
        # A copy: the texture may still be read while the next tiles are drawn.
        self.picture.set_paintable(Gdk.Texture.new_for_pixbuf(self.canvas.copy()))

    def say(self, text):
        def show():
            self.note.set_label(text)
            self.note.set_visible(bool(text))
            return False
        GLib.idle_add(show)

    # ---- input ----

    def remote(self, x, y):
        return screen.to_remote(x, y, self.size, (self.picture.get_width(), self.picture.get_height()))

    def moved(self, _c, x, y):
        self.pointer = (x, y)

    def flush_move(self):
        if self.pointer:
            p = self.remote(*self.pointer)
            self.pointer = None
            if p:
                self.client.send("M %d %d" % p)
        return True

    def press(self, button, x, y):
        b = {1: 1, 3: 2, 2: 3, 8: 4, 9: 5}.get(button)
        if b and self.remote(x, y):
            self.pointer = (x, y)
            self.flush_move()
            self.buttons.add(b)
            self.client.send("D %d" % b)

    def release(self, button, x, y):
        b = {1: 1, 3: 2, 2: 3, 8: 4, 9: 5}.get(button)
        if b in self.buttons:
            self.pointer = (x, y)
            self.flush_move()
            self.buttons.discard(b)
            self.client.send("U %d" % b)

    def scroll(self, _c, _dx, dy):
        self.flush_move()
        self.scrolled -= dy * 120  # touchpads send small steps: pass them on once they add up
        n = int(self.scrolled)
        if n:
            self.scrolled -= n
            self.client.send("S %d" % n)
        return True

    def key_pressed(self, _c, keyval, keycode, state):
        name = Gdk.keyval_name(keyval) or ""
        if name == "F11":
            self.toggle_full_screen()
            return True
        code = Gdk.keyval_to_unicode(keyval)
        char = chr(code) if code else ""
        vk = screen.key_code(name, char, bool(state & SHORTCUT))
        if vk is not None:
            self.held[keycode] = vk
            self.client.send("H %d 1" % vk)
        elif char:
            for line in screen.text_lines(char):
                self.client.send(line)
        return True

    def key_released(self, _c, _keyval, keycode, _state):
        vk = self.held.pop(keycode, None)
        if vk is not None:
            self.client.send("H %d 0" % vk)

    def release_all(self):
        """Switching away must not leave a key or button held on the other laptop."""
        for vk in self.held.values():
            self.client.send("H %d 0" % vk)
        for b in self.buttons:
            self.client.send("U %d" % b)
        self.held.clear()
        self.buttons.clear()

    def toggle_full_screen(self):
        surface = self.get_surface()
        if self.is_fullscreen():
            self.unfullscreen()
            if isinstance(surface, Gdk.Toplevel):
                surface.restore_system_shortcuts()
        else:
            self.fullscreen()
            if isinstance(surface, Gdk.Toplevel):
                surface.inhibit_system_shortcuts(None)  # Alt+Tab and the Super key go to the other laptop

    def closed(self, *_a):
        self.release_all()
        GLib.source_remove(self.ticks)
        self.client.close()
        return False


def run(name, host, port, fetch_key):
    app = Gtk.Application(application_id="tech.daelus.Daelink.Screen", flags=Gio.ApplicationFlags.NON_UNIQUE)
    app.connect("activate", lambda a: ScreenWindow(a, name, host, port, fetch_key).present())
    return app.run([])
