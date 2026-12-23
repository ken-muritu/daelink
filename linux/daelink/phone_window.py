"""
Makes the phone window look like the phone: its real size, rounded corners, kept on the screen.

Some desktops (COSMIC) shrink a new window to part of the screen, which leaves grey bars beside the phone's picture. A
Wayland app cannot correct that from outside, so the phone window runs through Xwayland and this helper sets the size.
It is its own process (python3 -m daelink.phone_window PID WIDTH HEIGHT) because Xlib ends the process on some errors.
"""
import ctypes as C
import math
import os
import sys
import time

CORNER = 0.08  # corner radius as part of the phone's width, about what phones have


def fit(width, height, max_width, max_height):
    """The size, made smaller if needed so all of it fits, with the phone's proportions kept."""
    s = min(1, max_width / width, max_height / height)
    return round(width * s), round(height * s)


def corner_rows(width, height):
    """(x, y, width, height) strips that together make a rectangle with rounded corners."""
    r = round(min(width, height) * CORNER)
    rows = []
    for y in range(height):
        k = r - y if y < r else y - (height - 1 - r) if y > height - 1 - r else 0
        inset = round(r - math.sqrt(r * r - k * k)) if k else 0
        rows.append((inset, y, width - 2 * inset, 1))
    return rows


def available():
    """True when the desktop can show X11 windows and both libraries are there."""
    if not os.environ.get("DISPLAY"):
        return False
    try:
        C.CDLL("libX11.so.6"), C.CDLL("libXext.so.6")
    except OSError:
        return False
    return True


class _Rect(C.Structure):
    _fields_ = [("x", C.c_short), ("y", C.c_short), ("w", C.c_ushort), ("h", C.c_ushort)]


class _Hints(C.Structure):
    _fields_ = [("flags", C.c_long)] + [(n, C.c_int) for n in (
        "x y w h min_w min_h max_w max_h inc_w inc_h ax ay bx by base_w base_h gravity").split()]


class Display:
    def __init__(self):
        self.x, self.ext = C.CDLL("libX11.so.6"), C.CDLL("libXext.so.6")
        P, W = C.c_void_p, C.c_ulong
        self.x.XOpenDisplay.restype = P
        self.x.XDefaultRootWindow.restype = W
        self.x.XInternAtom.restype = W
        for name, args in {
                "XDefaultRootWindow": [P], "XInternAtom": [P, C.c_char_p, C.c_int], "XFree": [P], "XSync": [P, C.c_int],
                "XQueryTree": [P, W, P, P, P, P], "XGetGeometry": [P, W] + [P] * 7,
                "XTranslateCoordinates": [P, W, W, C.c_int, C.c_int, P, P, P],
                "XGetWindowProperty": [P, W, W, C.c_long, C.c_long, C.c_int, W, P, P, P, P, P],
                "XSetWMNormalHints": [P, W, P], "XMapWindow": [P, W], "XWithdrawWindow": [P, W, C.c_int], "XMoveResizeWindow": [P, W, C.c_int, C.c_int, C.c_uint, C.c_uint]}.items():
            getattr(self.x, name).argtypes = args
        self.ext.XShapeCombineRectangles.argtypes = [P, W, C.c_int, C.c_int, C.c_int, P, C.c_int, C.c_int, C.c_int]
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

    def usable(self):
        """The part of the screen not covered by panels."""
        area = self.numbers(self.root, "_NET_WORKAREA")[:4]
        whole = self.geometry(self.root)
        return tuple(area) if len(area) == 4 and area[2] and area[3] else (0, 40, whole[2], whole[3] - 40)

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

    def round_corners(self, window, w, h):
        rows = corner_rows(w, h)
        rects = (_Rect * len(rows))(*rows)
        for kind in (0, 2):  # what is drawn, and what takes clicks
            self.ext.XShapeCombineRectangles(self.d, window, kind, 0, 0, rects, len(rows), 0, 0)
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
        window = next((w for w in d.windows() if d.numbers(w, "_NET_WM_PID") == [pid] and (d.geometry(w) or (0,) * 4)[2] > 50), None)
        time.sleep(0.1)
    ux, uy, uw, uh = d.usable()
    shaped = turned = None
    want, held, tries, reshown = None, 0, 0, False
    while alive(pid):
        g = d.geometry(window)
        if g is None:
            return
        if want is None and (g[2] > g[3]) != turned:  # just opened, or the phone was turned
            turned = g[2] > g[3]
            w, h = fit(*((height, width) if turned else (width, height)), uw, uh)
            want, held, tries = (w, h), 0, 20
        if want:
            # The desktop may still be choosing its own size for a new window, so keep asking until ours has held.
            x, y = min(max(g[0], ux), ux + uw - want[0]), min(max(g[1], uy), uy + uh - want[1])
            held = held + 1 if g[2:] == want and (reshown or g[:2] == (x, y)) else 0
            if g[2:] == want and not held and not reshown and tries < 18:  # COSMIC resizes a window but never moves it
                reshown = True
                d.show_again(window)
            tries -= 1
            if held == 3 or not tries:
                want = None
                d.free_size(window)
            elif not held:
                d.place(window, x, y, *want)
        if g[2:] != shaped:
            shaped = g[2:]
            d.round_corners(window, *shaped)
        time.sleep(0.15)


if __name__ == "__main__":
    main(*(int(a) for a in sys.argv[1:4]))
