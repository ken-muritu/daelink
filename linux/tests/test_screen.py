import os
import socket
import struct
import sys
import threading
import time
import unittest

sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
from daelink import screen  # noqa: E402


class FakeLaptop:
    """Speaks the sharing side of the protocol and records what it is sent."""

    def __init__(self, key="k" * 32, tiles=((0, 0, b"one"), (128, 0, b"two"))):
        self.key, self.tiles, self.lines, self.conns, self.live = key, tiles, [], 0, None
        self.listener = socket.create_server(("127.0.0.1", 0))
        self.port = self.listener.getsockname()[1]
        threading.Thread(target=self.serve, daemon=True).start()

    def serve(self):
        while True:
            try:
                c, _ = self.listener.accept()
            except OSError:
                return
            self.conns += 1
            f = c.makefile("rb")
            if f.readline() != ("DL2 %s\n" % self.key).encode():
                f.close()
                c.close()
                continue
            self.live = c
            self.frame(self.tiles)
            try:
                for line in f:
                    self.lines.append(line.decode().strip())
            except OSError:
                pass
            f.close()
            c.close()

    def frame(self, tiles, size=(1000, 600)):
        out = struct.pack(">3i", *size, len(tiles))
        for x, y, data in tiles:
            out += struct.pack(">3i", x, y, len(data)) + data
        self.live.sendall(out)

    def input(self):
        return [x for x in self.lines if x != "A"]


def wait(test, seconds=5):
    end = time.time() + seconds
    while time.time() < end:
        if test():
            return True
        time.sleep(0.02)
    return False


class ScreenTests(unittest.TestCase):
    def client(self, pc, key=None):
        self.frames, self.notes, self.asked = [], [], 0

        def fetch():
            self.asked += 1
            return key or pc.key
        c = screen.Client("127.0.0.1", pc.port, fetch, lambda *a: self.frames.append(a), self.notes.append, retry=0.1)
        self.addCleanup(pc.listener.close)
        self.addCleanup(c.close)
        c.start()
        return c

    def test_frames_acks_and_input(self):
        pc = FakeLaptop()
        c = self.client(pc)
        self.assertTrue(wait(lambda: "A" in pc.lines))
        self.assertEqual(self.frames, [(1000, 600, [(0, 0, b"one"), (128, 0, b"two")])])
        c.send("M 1 2")
        self.assertTrue(wait(lambda: pc.input() == ["M 1 2"]))
        pc.frame([])
        self.assertTrue(wait(lambda: self.notes[-1] == screen.LOCKED))

    def test_reconnects_and_keeps_the_key(self):
        pc = FakeLaptop()
        self.client(pc)
        self.assertTrue(wait(lambda: self.frames))
        pc.live.shutdown(socket.SHUT_RDWR)
        self.assertTrue(wait(lambda: len(self.frames) == 2))
        self.assertEqual(self.asked, 1)

    def test_wrong_key_is_asked_again(self):
        self.client(FakeLaptop(), key="x" * 32)
        self.assertTrue(wait(lambda: self.asked > 1))
        self.assertIn("not answering", self.notes[0])
        self.assertEqual(self.frames, [])

    def test_close_stops(self):
        pc = FakeLaptop()
        c = self.client(pc)
        self.assertTrue(wait(lambda: self.frames))
        c.close()
        c.thread.join(5)
        self.assertFalse(c.thread.is_alive())

    def test_keys(self):
        self.assertEqual(screen.key_code("c", "c", True), 67)
        self.assertEqual(screen.key_code("F4", "", True), 115)
        self.assertEqual(screen.key_code("minus", "-", True), 189)
        self.assertEqual(screen.key_code("Return", "\r", False), 13)
        self.assertIsNone(screen.key_code("c", "c", False))
        self.assertEqual(screen.text_lines("\u00e9"), ["T 233"])
        self.assertEqual(screen.text_lines("\U0001F600"), ["T 55357", "T 56832"])

    def test_positions(self):
        self.assertEqual(screen.to_remote(600, 300, (1000, 600), (1200, 600)), (32767, 32767))
        self.assertIsNone(screen.to_remote(50, 300, (1000, 600), (1200, 600)))
        self.assertIsNone(screen.to_remote(5, 5, None, (1200, 600)))


if __name__ == "__main__":
    unittest.main()
