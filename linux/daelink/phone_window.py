"""
Gives the phone window the phone's real size and keeps all of it, with its title bar, on the screen.

Some desktops (COSMIC) shrink a new window to part of the screen, which leaves grey bars beside the phone's picture. A
Wayland app cannot correct that from outside, so the phone window runs through Xwayland and this helper sets the size.
It is its own process (python3 -m daelink.phone_window PID WIDTH HEIGHT) because Xlib ends the process on some errors.
"""
import ctypes as C
import os
import sys
import time

TITLE_BAR = 40  # room for the desktop's title bar when it does not say how tall it is


def fit(width, height, max_width, max_height):
    """The size, made smaller if needed so all of it fits, with the phone's proportions kept."""
    s = min(1, max_width / width, max_height / height)
    return round(width * s), round(height * s)


def available():
    """True when the desktop can show X11 windows."""
    if not os.environ.get("DISPLAY"):
        return False
    try:
        C.CDLL("libX11.so.6")
    except OSError:
        return False
    return True


class _Hints(C.Structure):
    _fields_ = [("flags", C.c_long)] + [(n, C.c_int) for n in (
        "x y w h min_w min_h max_w max_h inc_w inc_h ax ay bx by base_w base_h gravity").split()]


class _Attributes(C.Structure):
    _fields_ = [(n, C.c_int) for n in "x y width height border depth".split()] + [("visual", C.c_void_p), ("root", C.c_ulong)] + [
        (n, C.c_int) for n in "kind bit_gravity win_gravity backing_store".split()] + [
        ("planes", C.c_ulong), ("pixel", C.c_ulong), ("save_under", C.c_int), ("colormap", C.c_ulong),
        ("map_installed", C.c_int), ("map_state", C.c_int), ("masks", C.c_long * 3), ("override", C.c_int), ("screen", C.c_void_p)]


class Display:
    def __init__(self):
        self.x = C.CDLL("libX11.so.6")
        P, W = C.c_void_p, C.c_ulong
        self.x.XOpenDisplay.restype = P
        self.x.XDefaultRootWindow.restype = W
        self.x.XInternAtom.restype = W
        for name, args in {
                "XDefaultRootWindow": [P], "XInternAtom": [P, C.c_char_p, C.c_int], "XFree": [P], "XGetWindowAttributes": [P, W, P], "XSync": [P, C.c_int],
                "XQueryTree": [P, W, P, P, P, P], "XGetGeometry": [P, W] + [P] * 7,
                "XTranslateCoordinates": [P, W, W, C.c_int, C.c_int, P, P, P],
                "XGetWindowProperty": [P, W, W, C.c_long, C.c_long, C.c_int, W, P, P, P, P, P],
                "XSetWMNormalHints": [P, W, P], "XMapWindow": [P, W], "XWithdrawWindow": [P, W, C.c_int], "XMoveResizeWindow": [P, W, C.c_int, C.c_int, C.c_uint, C.c_uint]}.items():
            getattr(self.x, name).argtypes = args
        self.d = self.x.XOpenDisplay(None)
        if not self.d:
            raise OSError("no X display")
        self._ignore = C.CFUNCTYPE(C.c_int, P, P)(lambda *_a: 0)  # the window may close at any moment
        self.x.XSetErrorHandler(self._ignore)
        self.root = self.x.XDefaultRootWindow(self.d)

    def numbers(self, window, name):
        """A window property made of numbers, or []."""
        kind, fmt, n, left, data = C.c_ulong(), C.c_int(), C.c_ulong(), C.c_ulong(), C.POINTER(C.c_ulong)()
        self.x.XGetWindowProperty(self.d, window, self.x.XInternAtom(self.d, name.encode(), 0), 0, 64, 0, 0,
                                  C.byref(kind), C.byref(fmt), C.byref(n), C.byref(left), C.byref(data))
        out = [data[i] for i in range(n.value)] if data and fmt.value == 32 else []
        if data:
            self.x.XFree(data)
        return out

    def windows(self, top=None, depth=3):
        root, parent, kids, n = C.c_ulong(), C.c_ulong(), C.POINTER(C.c_ulong)(), C.c_uint()
        if not self.x.XQueryTree(self.d, top or self.root, C.byref(root), C.byref(parent), C.byref(kids), C.byref(n)):
            return
        found = [kids[i] for i in range(n.value)]
        if kids:
            self.x.XFree(kids)
        for w in found:
            yield w
            if depth > 1:
                yield from self.windows(w, depth - 1)

    def geometry(self, window):
        """(x, y, width, height) on the screen, or None once the window is gone."""
        r, c, x, y = C.c_ulong(), C.c_ulong(), C.c_int(), C.c_int()
        w, h, b, depth = C.c_uint(), C.c_uint(), C.c_uint(), C.c_uint()
        if not self.x.XGetGeometry(self.d, window, *(C.byref(v) for v in (r, x, y, w, h, b, depth))):
            return None
        self.x.XTranslateCoordinates(self.d, window, self.root, 0, 0, C.byref(x), C.byref(y), C.byref(c))
        return x.value, y.value, w.value, h.value

    def on_screen(self, window):
        a = _Attributes()
        return bool(self.x.XGetWindowAttributes(self.d, window, C.byref(a))) and a.map_state == 2

    def usable(self, window):
        """The part of the screen the picture can use: not covered by panels, with room for the window's frame."""
        frame = self.numbers(window, "_NET_FRAME_EXTENTS")[:4]
        left, right, top, bottom = frame if len(frame) == 4 and frame[2] else (2, 2, TITLE_BAR, 2)
        area = self.numbers(self.root, "_NET_WORKAREA")[:4]
        whole = self.geometry(self.root)
        x, y, w, h = area if len(area) == 4 and area[2] and area[3] else (0, 32, whole[2], whole[3] - 32)
        return x + left, y + top, w - left - right, h - top - bottom

    def place(self, window, x, y, w, h):
        hints = _Hints(flags=8 | 16, w=w, h=h, min_w=w, min_h=h)  # a smaller window is refused while this is set
        self.x.XSetWMNormalHints(self.d, window, C.byref(hints))
        self.x.XMoveResizeWindow(self.d, window, x, y, w, h)
        self.x.XSync(self.d, 0)

    def show_again(self, window):
        """Takes the window away and shows it again, so the desktop places it anew, now knowing its size."""
        self.x.XWithdrawWindow(self.d, window, 0)
        self.x.XSync(self.d, 0)
        time.sleep(0.1)
        self.x.XMapWindow(self.d, window)
        self.x.XSync(self.d, 0)

    def free_size(self, window):
        self.x.XSetWMNormalHints(self.d, window, C.byref(_Hints()))  # scrcpy resizes it when the phone turns
        self.x.XSync(self.d, 0)


def alive(pid):
    try:
        os.kill(pid, 0)
    except OSError:
        return False
    return True


def main(pid, width, height, d=None):
    d = d or Display()
    window = None
    while window is None:
        if not alive(pid):
            return
        # scrcpy makes its window early and shows it with the first picture; the desktop only then picks a size.
        window = next((w for w in d.windows() if d.numbers(w, "_NET_WM_PID") == [pid] and d.on_screen(w)), None)
        time.sleep(0.1)
    ux, uy, uw, uh = d.usable(window)
    turned = None
    want, held, tries, reshown = None, 0, 0, False
    while alive(pid):
        g = d.geometry(window)
        if g is None:
            return
        if want is None and (g[2] > g[3]) != turned:  # just opened, or the phone was turned
            turned = g[2] > g[3]
            w, h = fit(*((height, width) if turned else (width, height)), uw, uh)
            want, held, tries = (w, h), 0, 30
        if want:
            # The desktop may still be choosing its own size for a new window, so keep asking until ours has held.
            x, y = min(max(g[0], ux), ux + uw - want[0]), min(max(g[1], uy), uy + uh - want[1])
            held = held + 1 if g[2:] == want and (reshown or g[:2] == (x, y)) else 0
            if g[2:] == want and not held and not reshown and tries < 28:  # COSMIC resizes a window but never moves it
                reshown = True
                d.show_again(window)
            tries -= 1
            if held == 6 or not tries:
                want = None
                d.free_size(window)
            elif not held:
                d.place(window, x, y, *want)
        time.sleep(0.15)


if __name__ == "__main__":
    main(*(int(a) for a in sys.argv[1:4]))
