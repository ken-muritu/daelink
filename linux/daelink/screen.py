"""See and control a Windows laptop that shares its screen. The Linux counterpart of src/ScreenViewer.cs; the protocol
is described in src/ShareScreen.cs. No GTK here (the window is screen_window.py), so this can be tested anywhere."""
import socket
import struct
import threading

PORT = 8766
LOCKED = "That laptop is locked, so its screen cannot be shown. Unlock it there."

# X/GDK key names to Windows virtual keys, for keys that are not plain text.
NAMED = {"BackSpace": 8, "Tab": 9, "ISO_Left_Tab": 9, "Return": 13, "KP_Enter": 13, "Shift_L": 160, "Shift_R": 161,
         "Control_L": 162, "Control_R": 163, "Alt_L": 164, "Alt_R": 165, "Meta_L": 164, "ISO_Level3_Shift": 165,
         "Pause": 19, "Caps_Lock": 20, "Escape": 27, "space": 32, "Prior": 33, "Page_Up": 33, "Next": 34, "Page_Down": 34,
         "End": 35, "Home": 36, "Left": 37, "Up": 38, "Right": 39, "Down": 40, "Print": 44, "Insert": 45, "Delete": 46,
         "Super_L": 91, "Super_R": 92, "Menu": 93, "Num_Lock": 144, "Scroll_Lock": 145,
         "KP_Page_Up": 33, "KP_Page_Down": 34, "KP_End": 35, "KP_Home": 36, "KP_Left": 37, "KP_Up": 38, "KP_Right": 39,
         "KP_Down": 40, "KP_Insert": 45, "KP_Delete": 46}
NAMED.update({"F%d" % n: 111 + n for n in range(1, 25)})
PUNCTUATION = {";": 186, "=": 187, "+": 187, ",": 188, "-": 189, ".": 190, "/": 191, "`": 192, "[": 219, "\\": 220,
               "]": 221, "'": 222}


def key_code(name, char, shortcut):
    """The Windows key to hold for this key, or None when it should be typed as text. Plain text is sent as characters,
    so it comes out right whatever the two keyboard layouts are; shortcuts (Ctrl+C) need the key itself."""
    if name in NAMED:
        return NAMED[name]
    if shortcut and char:
        c = char.upper()
        if len(c) == 1 and (c.isdigit() or "A" <= c <= "Z") and c.isascii():
            return ord(c)
        return PUNCTUATION.get(char)
    return None


def text_lines(char):
    """Lines that type one character (two for an emoji: Windows takes UTF-16)."""
    raw = char.encode("utf-16-le", "surrogatepass")
    return ["T %d" % u for u in struct.unpack("<%dH" % (len(raw) // 2), raw)]


def fit(image, view):
    """x, y, width, height of the picture inside the window, shape kept."""
    scale = min(view[0] / image[0], view[1] / image[1])
    w, h = image[0] * scale, image[1] * scale
    return (view[0] - w) / 2, (view[1] - h) / 2, w, h


def to_remote(x, y, image, view):
    """A point in the window as Windows' 0..65535 screen position; None on the border."""
    if not image or min(image) < 1 or min(view) < 1:
        return None
    left, top, w, h = fit(image, view)
    fx, fy = (x - left) / w, (y - top) / h
    if not (0 <= fx < 1 and 0 <= fy < 1):
        return None
    return int(fx * 65535), int(fy * 65535)


class Client:
    """Keeps one connection, reconnecting by itself. Both callbacks run on the network thread:
    on_frame(width, height, [(x, y, jpeg bytes)]) and on_note(text), where "" means all is well."""

    def __init__(self, host, port, fetch_key, on_frame, on_note, retry=3):
        self.host, self.port, self.fetch_key = host, port, fetch_key
        self.on_frame, self.on_note, self.retry = on_frame, on_note, retry
        self.closing = threading.Event()
        self.sock = None
        self.sending = threading.Lock()
        self.thread = threading.Thread(target=self._loop, daemon=True)

    def start(self):
        self.thread.start()

    def send(self, line):
        sock = self.sock
        if sock is None:
            return
        try:
            with self.sending:
                sock.sendall((line + "\n").encode("ascii"))
        except OSError:
            pass

    def close(self):
        self.closing.set()
        sock = self.sock
        if sock is not None:
            try:
                sock.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass

    def _loop(self):
        key = None
        while not self.closing.is_set():
            frames = 0
            try:
                key = key or self.fetch_key()
                with socket.create_connection((self.host, self.port), 6) as sock:
                    sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
                    sock.sendall(("DL2 %s\n" % key).encode("ascii"))
                    sock.settimeout(15)  # a still screen sends something every 5 seconds: silence means it is gone
                    self.sock = sock
                    with sock.makefile("rb", 1 << 16) as f:
                        while not self.closing.is_set():
                            self._frame(f)
                            frames += 1
                            self.send("A")
            except RuntimeError as ex:  # the key could not be fetched
                problem = str(ex)
            except (OSError, EOFError, ValueError):
                problem = "The connection dropped." if frames else "Screen sharing is not answering there."
            else:
                return
            finally:
                self.sock = None
            if not frames:
                key = None  # it may have changed: ask again
            if not self.closing.is_set():
                self.on_note(problem + " Trying again...")
            self.closing.wait(self.retry)

    @staticmethod
    def _read(f, n):
        data = f.read(n)
        if len(data) != n:
            raise EOFError
        return data

    def _frame(self, f):
        w, h, count = struct.unpack(">3i", self._read(f, 12))
        if not (0 < w <= 10000 and 0 < h <= 10000 and 0 <= count <= 20000):
            raise ValueError("bad frame")
        if count == 0:
            self.on_note(LOCKED)
            return
        tiles = []
        for _ in range(count):
            x, y, n = struct.unpack(">3i", self._read(f, 12))
            if not (0 <= x < w and 0 <= y < h and 0 < n <= 8000000):
                raise ValueError("bad tile")
            tiles.append((x, y, self._read(f, n)))
        self.on_frame(w, h, tiles)
        self.on_note("")
