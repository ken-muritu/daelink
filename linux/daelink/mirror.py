"""The scrcpy window showing the phone."""
import os
import re
import subprocess
import sys
import tempfile
import threading
import time

from . import APP_ID, adb, net, phone_window, security

scrcpy_path = None  # set by the launcher
# Light settings so the phone stays cooler.
FLAGS = ["--max-size=1024", "--max-fps=30", "--video-bit-rate=4M"]
LOG = os.path.join(tempfile.gettempdir(), "daelink-scrcpy.log")
# No sound output: scrcpy then exits, although the picture would have worked.
NO_SPEAKER = re.compile(r"Could not (open audio device|initialize SDL audio)")
# scrcpy prints one of these once the phone's video is on screen.
STARTED = re.compile(r"INFO: (Initial texture|Texture): ")


def how(serial):
    if not adb.Device(serial, "").wifi:
        return "the cable"
    if ":" not in serial:
        return "Wi-Fi"
    ip = serial.split(":")[0]
    return "the cable (USB tether)" if ip in net.phone_ips(tether_only=True) else "Wi-Fi (" + ip + ")"


def phone_name(serial):
    """What the phone's maker calls it ("Galaxy A20s"), else maker and model number, else "Phone"."""
    # One "=answer" line each, so an empty answer keeps its place (adb.shell trims blank lines).
    out = adb.shell(serial, "echo =$(settings get global default_device_name); " + "; ".join(
        "echo =$(getprop %s)" % p for p in ("ro.product.marketname", "ro.vendor.oplus.market.name",
                                            "ro.product.manufacturer", "ro.product.model")))
    found = ["".join(c for c in l[1:] if c.isprintable()).strip() for l in out.split("\n") if l.startswith("=")]
    if len(found) != 5:  # adb gave an error instead
        return "Phone"
    *names, maker, model = ("" if v == "null" else v for v in found)
    name = next((n for n in names if n), "")
    if not name:
        name = model if model.lower().startswith(maker.lower()) else maker[:1].upper() + maker[1:] + " " + model
    return name.strip()[:60] or "Phone"


class Mirror:
    def __init__(self, settings, status, px_per_mm):
        """px_per_mm() returns the screen's (x, y) window units per millimetre, or None when unknown."""
        self.settings, self.status, self.px_per_mm = settings, status, px_per_mm
        self.proc = None
        self.serial = None
        self.life_size = None
        self.one_to_one = lambda: False  # True when one window unit is one screen pixel
        self.on_exit = None  # called (from a reader thread) when the phone window closes

    @property
    def is_open(self):
        p = self.proc
        return p is not None and p.poll() is None

    def remember(self, serial):
        """A phone linked by fingerprint is the user's: from then on other devices are not taken for it."""
        if self.settings.phoneId or not self.settings.phoneKeys or self.settings.noFingerprint:
            return
        ident = adb.shell(serial, "getprop ro.serialno").strip()
        if not re.fullmatch(r"[A-Za-z0-9._-]+", ident):
            return
        self.settings.phoneId = ident
        try:
            self.settings.save()
        except OSError:
            pass

    def start(self, serial, audio=True):
        if self.is_open:
            self.status("The phone window is already open.")
            return True
        # audio=False is the second try of a start that was already confirmed.
        if audio and not security.confirm(serial, self.settings, self.status):
            return False
        self.remember(serial)
        # Lets the phone app keep Wireless debugging on after a restart, if the user switches that on there.
        # Does nothing when the app is not installed.
        adb.run("-s", serial, "shell", "pm", "grant", "tech.daelus.daelink", "android.permission.WRITE_SECURE_SETTINGS")
        via = how(serial)
        self.status("Opening the phone screen over " + via + "...")
        self.serial = serial

        args = [scrcpy_path, "--serial=" + serial, *FLAGS, "--window-title=" + self.title(serial),
                *self.life_size_args(serial)]
        if self.settings.sound == "phone" or not audio:
            args.append("--no-audio")
        # Phone screen off while mirroring: cooler, saves battery, nobody reads it over your shoulder.
        if not self.settings.keepPhoneScreenOn:
            args += ["--turn-screen-off", "--stay-awake"]

        env = dict(os.environ, ADB=adb.path)  # scrcpy must use the same adb as Daelink
        # Name the phone window as part of Daelink, so the dock groups it under Daelink's icon
        # instead of showing a separate "scrcpy" app.
        env["SDL_APP_ID"] = APP_ID
        # The desktop may give a new window another size; phone_window.py puts the real one back.
        real_size = bool(self.life_size) and self.one_to_one() and phone_window.available()
        if real_size:
            env["SDL_VIDEO_DRIVER"] = "x11"
        # A pseudo-terminal, not a pipe: scrcpy buffers its log when writing to a pipe, so its lines would
        # only arrive when it exits and Daelink could not tell that the phone's video has started.
        master, slave = os.openpty()
        try:
            p = subprocess.Popen(args, stdout=slave, stderr=slave, stdin=subprocess.DEVNULL,
                                 cwd=os.path.dirname(scrcpy_path), env=env, start_new_session=True)
        except OSError as ex:
            os.close(master)
            os.close(slave)
            self.status("Could not start scrcpy: " + str(ex))
            return False
        os.close(slave)
        if real_size:
            size = [a.split("=")[1] for a in self.life_size]
            helper = subprocess.Popen([sys.executable, "-m", "daelink.phone_window", str(p.pid), *size],
                                      cwd=os.path.dirname(os.path.dirname(os.path.abspath(__file__))),
                                      stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            threading.Thread(target=helper.wait, daemon=True).start()
        log, lock = [], threading.Lock()

        def collect():
            pending = b""
            while True:
                try:
                    chunk = os.read(master, 4096)
                except OSError:  # EIO: scrcpy closed its end
                    chunk = b""
                if not chunk:
                    break
                pending += chunk
                *lines, pending = pending.split(b"\n")
                with lock:
                    log.extend(l.decode("utf-8", "replace").rstrip("\r") for l in lines)
            if pending:
                with lock:
                    log.append(pending.decode("utf-8", "replace").rstrip("\r"))
            os.close(master)
            p.wait()
            cb = self.on_exit
            if cb is not None and self.proc is p:
                cb()

        threading.Thread(target=collect, daemon=True).start()
        self.proc = p

        # scrcpy exits within a few seconds when it cannot connect; wait for its video instead.
        settled = not audio
        for _ in range(30):
            time.sleep(0.3)
            with lock:
                lines = list(log)
            if p.poll() is not None:
                time.sleep(0.2)  # let the reader take the last lines
                with lock:
                    lines = list(log)
                try:
                    with open(LOG, "w", encoding="utf-8") as f:
                        f.write("\n".join(lines) + "\n")
                except OSError:
                    pass
                if audio and any(NO_SPEAKER.search(l) for l in lines):
                    return self.start(serial, audio=False)
                err = next((l for l in reversed(lines) if "ERROR" in l), "")
                self.status(("Could not open the screen. " + err).strip())
                return False
            if any(STARTED.search(l) for l in lines):
                if not settled:  # a missing sound output can stop scrcpy just after the picture appears
                    settled = True
                    time.sleep(0.7)
                    continue
                self.status("Connected over " + via + ("" if audio else ", without sound: this laptop has no sound output") +
                            ". Close the phone window to stop.")
                return True
        self.status("Connected; the phone window is opening.")
        return True

    def title(self, serial):
        """The phone's model, unless the user chose a name of their own in settings.json."""
        return self.settings.title if self.settings.title != "Phone" else phone_name(serial)

    def stop(self):
        p = self.proc
        if p is None or p.poll() is not None:
            return
        try:
            p.terminate()
            p.wait(3)
        except subprocess.TimeoutExpired:
            p.kill()
        except OSError:
            pass

    def life_size_args(self, serial):
        """
        Window size for the phone's real-world size: phone pixels / phone DPI = mm, times the screen's
        window units per mm (monitor size from EDID). Empty if either side is unknown; the window stays resizable.
        """
        if self.life_size is not None:
            return self.life_size
        try:
            per_mm = self.px_per_mm()
            if not per_mm:
                return []
            size = re.search(r"(\d+)x(\d+)", adb.shell(serial, "wm size"))
            dpi = re.search(r"([\d.]+) x ([\d.]+) dpi", adb.run("-s", serial, "shell", "dumpsys", "display"))
            if not size or not dpi:
                return []
            w, h = int(size.group(1)), int(size.group(2))
            dx, dy = float(dpi.group(1)), float(dpi.group(2))
            if dx <= 0 or dy <= 0:
                return []
            W, H = round(w / dx * 25.4 * per_mm[0]), round(h / dy * 25.4 * per_mm[1])
            if W > 100 and H > 100:
                self.life_size = ["--window-width=%d" % W, "--window-height=%d" % H]
        except (ValueError, OSError):
            pass
        return self.life_size or []
