"""Phone file listing, naming and transfer helpers for the Files window. No UI code here, so it can be tested."""
import datetime
import hashlib
import os
import urllib.parse

from . import adb

ROOT = "/storage/emulated/0"
HOURS6 = 6 * 3600 * 1000
THUMB_PX = 96
THUMB_MAX_BYTES = 40 * 1024 * 1024
PREVIEW_MAX_BYTES = 80 * 1024 * 1024
PRUNE = "\\( -path '*/Android/data' -o -path '*/Android/obb' -o -path '*/Media/*/Private' -o -name '.*' \\) -prune -o "
STAT_FMT = " -exec stat -c '%F|%Y|%s|%n' {} + 2>/dev/null"

PLACES = [
    ("Recent", "*recent"),
    ("Camera", "DCIM/Camera"),
    ("Screenshots", "DCIM/Screenshots"),
    ("Downloads", "Download"),
    ("Documents", "Documents"),
    ("WhatsApp images", "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Images"),
    ("WhatsApp video", "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Video"),
    ("WhatsApp documents", "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Documents"),
    ("Saved WhatsApp", "Pictures/WhatsApp"),
    ("Recordings", "Recordings"),
    ("Music", "Music"),
    ("Movies", "Movies"),
    ("Pictures", "Pictures"),
    ("Phone storage", ""),
]
SEND_PLACES = ["Download", "Documents", "Pictures/Daelink", "Movies", "Music"]

PHOTO = [".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".heic", ".heif"]
VIDEO = [".mp4", ".mkv", ".3gp", ".mov", ".webm", ".avi"]
AUDIO = [".mp3", ".m4a", ".aac", ".ogg", ".opus", ".wav", ".flac", ".amr"]
DOCS = [".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".csv", ".md", ".odt", ".rtf", ".epub", ".vcf"]
APK = [".apk"]
TEXT_EXT = [".txt", ".md", ".json", ".csv", ".log", ".xml", ".html", ".css", ".js", ".py", ".cs", ".java", ".kt",
            ".ini", ".cfg", ".yaml", ".yml", ".srt", ".vcf"]
TYPES = ["All types", "Photos", "Videos", "Audio", "Documents", "APKs"]


def type_exts(i):
    return {1: PHOTO, 2: VIDEO, 3: AUDIO, 4: DOCS, 5: APK}.get(i)


class Entry:
    """One file or folder on the phone."""
    __slots__ = ("path", "dir", "size", "secs", "ext")

    def __init__(self, path, is_dir, size, secs):
        self.path, self.dir, self.size, self.secs = path, is_dir, size, secs
        self.ext = "" if is_dir else os.path.splitext(leaf(path))[1].lower()

    @property
    def time_text(self):
        return when(self.secs)


def when(secs):
    try:
        d = datetime.datetime.fromtimestamp(secs)
    except (OverflowError, OSError, ValueError):
        return ""
    return "%d %s, %s" % (d.day, d.strftime("%b %Y"), d.strftime("%H:%M"))


def q(s):
    """Quote for the phone's shell."""
    return "'" + s.replace("'", "'\\''") + "'"


def leaf(path):
    return path.rstrip("/").rsplit("/", 1)[-1]


def parent_dir(path):
    i = path.rstrip("/").rfind("/")
    return path[:max(1, i)]


def ext_clause(exts):
    return "\\( " + " -o ".join("-iname '*" + x + "'" for x in exts) + " \\)"


def parse(output):
    """Entries from `stat -c '%F|%Y|%s|%n'` lines; hidden files and anything that is not a file or folder are left out."""
    out = []
    for line in output.split("\n"):
        p = line.rstrip("\r").split("|", 3)
        if len(p) < 4:
            continue
        name = leaf(p[3])
        if name.startswith("."):
            continue  # thumbnails, trash and other hidden files
        is_dir = p[0] == "directory"
        if not is_dir and not p[0].startswith("regular"):
            continue
        try:
            secs = int(p[1])
        except ValueError:
            secs = 0
        try:
            size = int(p[2])
        except ValueError:
            size = 0
        out.append(Entry(p[3], is_dir, 0 if is_dir else size, secs))
    return out


def plural(n):
    return "" if n == 1 else "s"


def size_text(b):
    if b < 1024:
        return "%d B" % b
    if b < 1024 * 1024:
        return "%.0f KB" % (b / 1024)
    if b < 1024 ** 3:
        return "%.1f MB" % (b / 1048576)
    return "%.2f GB" % (b / 1073741824)


def speed(done, seconds):
    return " · " + size_text(int(done / seconds)) + "/s" if done > 0 and seconds > 1 else ""


def thumb_key(e):
    return hashlib.sha1(("%s|%d|%d" % (e.path, e.size, e.secs)).encode("utf-8")).digest()[:10].hex()


def list_command(directory):
    return "find " + q(directory) + " -mindepth 1 -maxdepth 1" + STAT_FMT


def recent_command():
    return "find " + ROOT + " " + PRUNE + "-type f -mtime -21 " + ext_clause(PHOTO + VIDEO + AUDIO + DOCS + APK) + STAT_FMT


def search_command(scope, term, exts):
    name = ("-iname " + q("*" + term + "*") + " " if term else "") + ("-type f " + ext_clause(exts) if exts else "")
    return "find " + scope + " " + PRUNE + name + STAT_FMT


def remote_size(serial, path):
    """Size of a phone file in bytes, or -1 when it is not there."""
    try:
        return int(adb.shell(serial, "stat -c %s " + q(path) + " 2>/dev/null").strip())
    except ValueError:
        return -1


def remote_exists(serial, path):
    return "yes" in adb.shell(serial, "[ -e " + q(path) + " ] && echo yes")


def remote_total(serial, directory):
    """(file count, total bytes) under a phone folder."""
    o = adb.run_wait(120000, "-s", serial, "shell", "find " + q(directory) + " -type f -exec stat -c %s {} + 2>/dev/null")
    n = total = 0
    for line in o.split("\n"):
        try:
            total += int(line.strip())
            n += 1
        except ValueError:
            pass
    return n, total


def local_matches(directory, remote):
    """True when a pulled folder has the same file count and total size as the phone's."""
    if not os.path.isdir(directory):
        return False
    n = total = 0
    for base, _dirs, files in os.walk(directory):
        for f in files:
            try:
                total += os.path.getsize(os.path.join(base, f))
                n += 1
            except OSError:
                return False
    return (n, total) == tuple(remote)


def unique_local(path):
    if not os.path.lexists(path):
        return path
    stem, ext = os.path.splitext(path)
    i = 2
    while True:
        p = "%s (%d)%s" % (stem, i, ext)
        if not os.path.lexists(p):
            return p
        i += 1


def unique_remote(serial, path):
    if remote_size(serial, path) < 0:
        return path
    slash, dot = path.rfind("/"), path.rfind(".")
    if dot < slash:
        dot = len(path)
    i = 2
    while True:
        p = "%s (%d)%s" % (path[:dot], i, path[dot:])
        if remote_size(serial, p) < 0:
            return p
        i += 1


def scan(serial, path):
    """Tells the phone's media library about a new or removed file, so the Gallery and music apps update."""
    uri = "file://" + "/".join(urllib.parse.quote(part, safe="") for part in path.split("/"))
    adb.shell(serial, "am broadcast -a android.intent.action.MEDIA_SCANNER_SCAN_FILE -d " + q(uri) + " >/dev/null 2>&1")


def local_file_ok(path, size):
    try:
        return os.path.isfile(path) and os.path.getsize(path) == size
    except OSError:
        return False


def expand_local(paths):
    """[(file, sub-folder on the phone, size)] for files and, recursively, folders picked on the laptop."""
    out = []
    for p in paths:
        if os.path.isfile(p):
            out.append((p, "", os.path.getsize(p)))
        elif os.path.isdir(p):
            parent = os.path.dirname(p.rstrip("/"))
            for base, _dirs, files in os.walk(p):
                for f in sorted(files):
                    full = os.path.join(base, f)
                    if os.path.isfile(full):
                        out.append((full, os.path.relpath(base, parent).replace(os.sep, "/"), os.path.getsize(full)))
    return out
