"""The real GTK window against a fake laptop. Needs a display (CI runs it under Xvfb)."""
import os
import sys
import unittest

sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
sys.path.insert(0, os.path.dirname(__file__))
try:
    import gi
    gi.require_version("Gtk", "4.0")
    from gi.repository import Gdk, GdkPixbuf, GLib, Gtk
    READY = Gtk.init_check()
except (ImportError, ValueError):
    READY = False
from test_screen import FakeLaptop  # noqa: E402


def tile(w, h, rgba):
    p = GdkPixbuf.Pixbuf.new(GdkPixbuf.Colorspace.RGB, False, 8, w, h)
    p.fill(rgba)
    return bytes(p.save_to_bufferv("jpeg", [], [])[1])


@unittest.skipUnless(READY or os.environ.get("CI"), "no GTK 4 display")  # CI must run it, so there it fails instead
class WindowTests(unittest.TestCase):
    def test_window(self):
        from daelink.screen_window import ScreenWindow
        pc = FakeLaptop(tiles=[(0, 0, tile(500, 600, 0xFF0000FF)), (500, 0, tile(500, 600, 0x0000FFFF))])
        app = Gtk.Application(application_id="tech.daelus.DaelinkTest")
        app.register(None)
        win = ScreenWindow(app, "Test", "127.0.0.1", pc.port, lambda: pc.key)
        # Only this test's input: the display's own pointer and focus events would land in between.
        win.disconnect(win.focus_watch)
        for c in list(win.picture.observe_controllers()):
            win.picture.remove_controller(c)
        win.present()
        loop = GLib.MainContext.default()

        def pump(test, ms=8000):
            end = GLib.get_monotonic_time() + ms * 1000
            while GLib.get_monotonic_time() < end:
                while loop.iteration(False):
                    pass
                if test():
                    return True
                GLib.usleep(5000)
            return False

        self.assertTrue(pump(lambda: "A" in pc.lines and not win.note.get_visible() and win.picture.get_width() > 100))
        px, stride = win.canvas.get_pixels(), win.canvas.get_rowstride()
        near = lambda x, want: all(abs(a - b) < 12 for a, b in zip(px[300 * stride + x * 3:300 * stride + x * 3 + 3], want))
        self.assertTrue(near(250, (255, 0, 0)) and near(750, (0, 0, 255)))

        def sent(*want):
            ok = pump(lambda: pc.input()[-len(want):] == list(want), 3000)
            self.assertTrue(ok, pc.input())
            pc.lines.clear()

        def middle():  # measured each time: the picture still grows a little once the note above it is gone
            return win.picture.get_width() / 2, win.picture.get_height() / 2

        win.press(1, *middle())
        win.release(1, *middle())
        sent("M 32767 32767", "D 1", "M 32767 32767", "U 1")
        ctrl = Gdk.ModifierType.CONTROL_MASK
        win.key_pressed(None, Gdk.KEY_Control_L, 37, 0)
        win.key_pressed(None, Gdk.KEY_c, 54, ctrl)
        win.key_released(None, Gdk.KEY_c, 54, ctrl)
        win.key_released(None, Gdk.KEY_Control_L, 37, ctrl)
        sent("H 162 1", "H 67 1", "H 67 0", "H 162 0")
        win.key_pressed(None, Gdk.KEY_h, 43, 0)
        win.key_pressed(None, Gdk.KEY_exclam, 10, Gdk.ModifierType.SHIFT_MASK)
        sent("T 104", "T 33")
        win.scroll(None, 0, 1)
        sent("S -120")
        win.press(3, *middle())
        win.release_all()
        sent("M 32767 32767", "D 2", "U 2")
        win.press(2, *middle())
        win.release(2, *middle())
        sent("M 32767 32767", "D 3", "M 32767 32767", "U 3")
        pc.frame([])
        self.assertTrue(pump(lambda: win.note.get_visible() and "locked" in win.note.get_label()))
        win.close()
        self.assertTrue(pump(lambda: not win.client.thread.is_alive()))
        pc.listener.close()


if __name__ == "__main__":
    unittest.main()
