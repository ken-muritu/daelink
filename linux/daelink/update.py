"""Finds newer Daelink releases on GitHub and installs them: this laptop app, and the companion app on the phone.

The only request made is to GitHub's public "latest release" page of this project; nothing about you is sent."""
import hashlib
import json
import os
import re
import shutil
import subprocess
import tarfile
import tempfile
import urllib.request

from . import __version__, adb

REPO = "ken-muritu/daelink"
API = "https://api.github.com/repos/%s/releases/latest" % REPO
DOWNLOADS = "https://github.com/%s/releases/download/" % REPO
LINUX_ASSET = "Daelink-linux-x86_64.tar.gz"
APK_ASSET = "Daelink-companion.apk"
PACKAGE = "tech.daelus.daelink"


class UpdateError(Exception):
    pass


def number(version):
    """"v0.7.0" -> (0, 7, 0); None for anything else."""
    m = re.fullmatch(r"v?(\d+)\.(\d+)\.(\d+)", (version or "").strip())
    return tuple(int(x) for x in m.groups()) if m else None


def newer(a, b):
    a, b = number(a), number(b)
    return a is not None and b is not None and a > b


def parse(data):
    """The parts of GitHub's answer Daelink uses. Files without a checksum, or from elsewhere, are ignored."""
    if not isinstance(data, dict) or number(data.get("tag_name")) is None:
        return None
    assets = {}
    for a in data.get("assets") or []:
        url, digest = a.get("browser_download_url") or "", a.get("digest") or ""
        if url.startswith(DOWNLOADS) and digest.startswith("sha256:"):
            assets[a.get("name")] = (url, digest[7:].lower())
    return {"version": data["tag_name"].lstrip("v"), "assets": assets}


def _open(url):
    request = urllib.request.Request(url, headers={"User-Agent": "Daelink/" + __version__})
    return urllib.request.urlopen(request, timeout=20)


def latest():
    """The newest release, or None when it cannot be asked (offline, GitHub busy)."""
    try:
        with _open(API) as r:
            return parse(json.load(r))
    except (OSError, ValueError):
        return None


def download(release, name, folder):
    """Saves one release file into folder, and refuses it unless it matches the checksum GitHub lists."""
    if name not in release["assets"]:
        raise UpdateError("This release has no %s yet. Try again in a few minutes." % name)
    url, expected = release["assets"][name]
    path, digest = os.path.join(folder, name), hashlib.sha256()
    try:
        with _open(url) as r, open(path, "wb") as f:
            while True:
                block = r.read(1 << 20)
                if not block:
                    break
                digest.update(block)
                f.write(block)
    except OSError as ex:
        raise UpdateError("The download failed: %s" % ex) from ex
    if digest.hexdigest() != expected:
        os.remove(path)
        raise UpdateError("The download did not match its checksum, so it was not installed. Try again.")
    return path


def install_laptop(release):
    """Downloads the Linux package and runs its install.sh. Returns the launcher to restart with."""
    if not hasattr(tarfile, "data_filter"):
        raise UpdateError("This Python is too old to update by itself. Download the new version from the website.")
    work = tempfile.mkdtemp(prefix="daelink-update-")
    try:
        package = download(release, LINUX_ASSET, work)
        with tarfile.open(package) as tar:
            tar.extractall(work, filter="data")
        done = subprocess.run([os.path.join(work, "Daelink", "install.sh")], capture_output=True, text=True,
                              timeout=180)
        if done.returncode != 0:
            raise UpdateError("The installer failed: " + (done.stderr or done.stdout).strip()[-300:])
    except (OSError, tarfile.TarError, subprocess.TimeoutExpired) as ex:
        raise UpdateError("The update could not be installed: %s" % ex) from ex
    finally:
        shutil.rmtree(work, ignore_errors=True)
    data = os.environ.get("XDG_DATA_HOME") or os.path.expanduser("~/.local/share")
    return os.path.join(data, "daelink", "daelink")


def restart(launcher):
    """Starts the new copy once this one has exited. Call just before quitting."""
    subprocess.Popen(["sh", "-c", 'while kill -0 "$1" 2>/dev/null; do sleep 0.2; done; exec "$2"', "sh",
                      str(os.getpid()), launcher], start_new_session=True,
                     stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


def phone_version(serial):
    """The companion app's version on that phone, or None when it is not installed."""
    m = re.search(r"versionName=([\d.]+)", adb.shell(serial, "dumpsys package " + PACKAGE))
    return m.group(1) if m else None


def update_phone(serial, release):
    """Installs the release's companion app over the one on the phone, keeping its settings."""
    work = tempfile.mkdtemp(prefix="daelink-update-")
    try:
        apk = download(release, APK_ASSET, work)
        out = adb.run_wait(180000, "-s", serial, "install", "-r", apk)
    finally:
        shutil.rmtree(work, ignore_errors=True)
    if "Success" not in out:
        reason = out.strip().split("\n")[-1][:200] or "no answer from the phone"
        raise UpdateError("The phone did not accept the update: " + reason)
