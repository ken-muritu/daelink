"""Runs scrcpy's bundled adb so the client and server versions always match."""
import os
import socket
import subprocess

PORT = 5555
path = None  # set by the launcher


class Device:
    def __init__(self, serial, state):
        self.serial, self.state = serial, state

    @property
    def wifi(self):
        # "10.0.0.5:5555", or the name adb gives a phone it found by itself: "adb-ABC-x1y2z3._adb-tls-connect._tcp".
        return ":" in self.serial or "._tcp" in self.serial

    @property
    def ready(self):
        return self.state == "device"


def run_wait(timeout_ms, *args):
    """adb output (stdout + stderr, trimmed); "" when it times out, like the Windows app."""
    try:
        p = subprocess.Popen([path, *args], stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                             stdin=subprocess.DEVNULL, cwd=os.path.dirname(path), start_new_session=True)
    except OSError:
        return ""
    try:
        out, err = p.communicate(timeout=timeout_ms / 1000)
    except subprocess.TimeoutExpired:
        p.kill()
        # "adb start-server" leaves a daemon that can hold the pipes open; don't wait for it.
        try:
            p.communicate(timeout=2)
        except subprocess.TimeoutExpired:
            pass
        return ""
    return (out.decode("utf-8", "replace") + err.decode("utf-8", "replace")).strip()


def run(*args):
    return run_wait(20000, *args)


def devices():
    from . import others
    skip = {p["address"] for p in others.load()}  # other phones are never "your phone"
    out = []
    for line in run("devices").split("\n"):
        line = line.strip()
        if "\t" in line:
            serial, state = line.split("\t", 1)
            if serial.strip() not in skip:
                out.append(Device(serial.strip(), state.strip()))
    return out


def connect(ip):
    return "connected to" in run("connect", "%s:%d" % (ip, PORT))


def answers(ip, seconds=1.5):
    """True when something listens on the phone's debugging port there. A router does not, so it is never tried."""
    try:
        with socket.create_connection((ip, PORT), seconds):
            return True
    except OSError:
        return False


def shell(serial, command):
    return run("-s", serial, "shell", command)


def any_ready(preferred=None):
    """Any device adb can talk to, preferring the one already mirrored."""
    ready = [d for d in devices() if d.ready]
    if preferred is not None and any(d.serial == preferred for d in ready):
        return preferred
    return ready[0].serial if ready else None
