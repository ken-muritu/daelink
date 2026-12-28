import os
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from daelink import others  # noqa: E402


class Others(unittest.TestCase):
    def test_address(self):
        for good in ("100.64.0.5:5555", "phone.local:37123"):
            self.assertTrue(others.is_address(good), good)
        for bad in (None, "", "100.64.0.5", "-s:5555", "a b:5555", "host:0", "host:70000", "host:x", "[::1]:5555"):
            self.assertFalse(others.is_address(bad), bad)

    def test_add_replace_remove(self):
        with tempfile.TemporaryDirectory() as d:
            f = os.path.join(d, "phones.json")
            self.assertEqual(others.load(f), [])
            others.add("A", "h:5555", f)
            others.add("B", "h:5555", f)
            self.assertEqual(others.load(f), [{"name": "B", "address": "h:5555"}])
            others.remove("h:5555", f)
            self.assertEqual(others.load(f), [])

    def test_sound(self):
        phone = {"name": "B", "address": "h:5555"}
        self.assertIn("--no-audio", others.args("scrcpy", phone, "phone"))
        self.assertNotIn("--no-audio", others.args("scrcpy", phone, "pc"))


if __name__ == "__main__":
    unittest.main()
