"""Other laptops: pair a Windows laptop once, then open its terminal or full desktop from here.

Everything goes over Tailscale (a private link, nothing exposed to the internet) with key-only SSH and Remote Desktop.
No GTK in this module, so it can be tested and used from the command line (`daelink laptop ...`).
"""
import base64
import http.server
import json
import os
import re
import shutil
import socket
import subprocess
import sys
import threading

from . import screen

CONFIG = os.path.join(os.environ.get("XDG_CONFIG_HOME") or os.path.expanduser("~/.config"), "Daelink")
FILE = os.path.join(CONFIG, "laptops.json")
KEY = os.path.join(CONFIG, "laptop_key")
SETUP_SCRIPT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "data", "setup.ps1")
RDP_PORTS = (3389, 3390)
HOST_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9.\-]{0,252}$")
USER_RE = re.compile(r"^[^\s\"'`;&|<>$\\/:*?]{1,64}$")
SHARE_KEY_RE = re.compile(r"^[0-9a-f]{32}$")
PUBKEY_RE = re.compile(r"^ssh-ed25519 [A-Za-z0-9+/=]+( [\w.@\-]+)?$")


def _run(cmd, timeout=10):
    try:
        return subprocess.run(cmd, capture_output=True, text=True, timeout=timeout)
    except (OSError, subprocess.TimeoutExpired):
        return None


# ---- Tailscale ----------------------------------------------------------------------------------------------

def parse_tailscale(status_json):
    """What Daelink needs from `tailscale status --json`: our own address and the other devices."""
    try:
        data = json.loads(status_json)
    except (TypeError, ValueError):
        return {"signed_in": False, "ip": None, "peers": []}
    ips = [i for i in (data.get("Self") or {}).get("TailscaleIPs", []) if "." in i]
    peers = []
    for p in (data.get("Peer") or {}).values():
        v4 = [i for i in p.get("TailscaleIPs", []) if "." in i]
        if v4:
            peers.append({"name": (p.get("HostName") or p.get("DNSName") or v4[0]).split(".")[0], "ip": v4[0],
                          "os": (p.get("OS") or "").lower(), "online": bool(p.get("Online"))})
    return {"signed_in": data.get("BackendState") == "Running" and bool(ips), "ip": ips[0] if ips else None,
            "peers": peers}


def tailscale():
    """{"installed", "signed_in", "ip", "peers"} for this laptop."""
    if not shutil.which("tailscale"):
        return {"installed": False, "signed_in": False, "ip": None, "peers": []}
    r = _run(["tailscale", "status", "--json"], 6)
    out = parse_tailscale(r.stdout if r else "")
    out["installed"] = True
    return out


def windows_peers(ts):
    return [p for p in ts["peers"] if p["os"] == "windows"]


# ---- saved laptops ------------------------------------------------------------------------------------------

def load(file=None):
    try:
        with open(file or FILE, encoding="utf-8") as f:
            data = json.load(f)
        return [x for x in data if isinstance(x, dict) and HOST_RE.match(str(x.get("host", "")))
                and USER_RE.match(str(x.get("user", ""))) and x.get("name")]
    except (OSError, ValueError, TypeError):
        return []


def save(items, file=None):
    file = file or FILE
    os.makedirs(os.path.dirname(file), mode=0o700, exist_ok=True)
    tmp = file + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(items, f, indent=1)
    os.replace(tmp, file)


def add(name, user, host, file=None):
    if not HOST_RE.match(host or ""):
        raise ValueError("That address does not look right.")
    if not USER_RE.match(user or ""):
        raise ValueError("Type the Windows user name exactly as it appears on that laptop.")
    old = next((x for x in load(file) if x["name"] == name), {})
    items = [x for x in load(file) if x["name"] != name]
    items.append({**old, "name": name or host, "user": user, "host": host})  # setting up again keeps the choices
    save(items, file)


SOUND = {"auto": "Auto", "here": "This laptop", "there": "That laptop"}  # where Desktop plays sound


def sound_of(item):
    return item.get("sound") if item.get("sound") in SOUND else "auto"


def next_sound(item):
    keys = list(SOUND)
    return keys[(keys.index(sound_of(item)) + 1) % len(keys)]


def set_option(name, key, value, file=None):
    save([{**x, key: value} if x["name"] == name else x for x in load(file)], file)


def remove(name, file=None):
    save([x for x in load(file) if x["name"] != name], file)


# ---- key + setup line ---------------------------------------------------------------------------------------

def ensure_key():
    """This laptop's public key for controlling others (made once, private half never leaves ~/.config/Daelink)."""
    os.makedirs(CONFIG, mode=0o700, exist_ok=True)
    if not os.path.exists(KEY):
        r = _run(["ssh-keygen", "-t", "ed25519", "-N", "", "-C", "daelink-" + socket.gethostname(), "-f", KEY], 20)
        if not r or r.returncode != 0:
            raise RuntimeError("Could not make a key: is OpenSSH installed? (sudo apt install openssh-client)")
    with open(KEY + ".pub", encoding="utf-8") as f:
        pub = f.read().strip()
    if not PUBKEY_RE.match(pub):
        raise RuntimeError("The saved key looks wrong. Delete " + KEY + " and try again.")
    return pub


def setup_script(pubkey):
    """The bundled Windows setup script with this laptop's key already filled in."""
    if not PUBKEY_RE.match(pubkey):
        raise ValueError("bad public key")
    with open(SETUP_SCRIPT, encoding="utf-8") as f:
        text = f.read()
    marker = "[string]$PublicKey"
    if text.count(marker) != 1:
        raise RuntimeError("setup script changed shape")
    return text.replace(marker, "[string]$PublicKey='" + pubkey + "'")


class SetupServer:
    """Serves the setup script for a few minutes, on this laptop's Tailscale address only, so the Windows laptop
    can fetch it with one pasted line. Nothing else is served."""

    def __init__(self, ip, pubkey):
        script = setup_script(pubkey).encode("utf-8")
        self.fetched = threading.Event()
        outer = self

        class H(http.server.BaseHTTPRequestHandler):
            def do_GET(self):  # noqa: N802
                if self.path != "/s":
                    self.send_error(404)
                    return
                self.send_response(200)
                self.send_header("Content-Type", "text/plain; charset=utf-8")
                self.send_header("Content-Length", str(len(script)))
                self.end_headers()
                self.wfile.write(script)
                outer.fetched.set()

            def log_message(self, *_a):
                pass

        self.httpd = http.server.ThreadingHTTPServer((ip, 0), H)
        self.port = self.httpd.server_address[1]
        self.ip = ip
        threading.Thread(target=self.httpd.serve_forever, daemon=True).start()
        self.timer = threading.Timer(900, self.stop)
        self.timer.daemon = True
        self.timer.start()

    def line(self):
        return ("& ([scriptblock]::Create((irm http://%s:%d/s)))" % (self.ip, self.port))

    def stop(self):
        self.timer.cancel()
        try:
            self.httpd.shutdown()
            self.httpd.server_close()
        except OSError:
            pass


# ---- checks and actions -------------------------------------------------------------------------------------

def port_open(host, port, timeout=3):
    try:
        with socket.create_connection((host, port), timeout):
            return True
    except OSError:
        return False


def ssh_args(item, extra=()):
    return ["ssh", "-i", KEY, "-o", "IdentitiesOnly=yes", "-o", "StrictHostKeyChecking=accept-new",
            "-o", "ServerAliveInterval=30", *extra, "%s@%s" % (item["user"], item["host"])]


REFUSED = "Login refused: run the setup line on that laptop again"
LOGIN_SECONDS = 30  # a good sign-in took 18 s on busy Wi-Fi


def login_problem(item):
    """None when signing in works, else what happened. REFUSED only when that laptop really said no."""
    try:
        r = subprocess.run(ssh_args(item, ("-o", "BatchMode=yes", "-o", "ConnectTimeout=8")) + ["echo ok"],
                           capture_output=True, text=True, timeout=LOGIN_SECONDS)
    except subprocess.TimeoutExpired:
        return "Signing in took longer than %d seconds. The network may be slow: try again." % LOGIN_SECONDS
    except OSError as ex:
        return "Could not start ssh: %s" % ex
    if r.returncode == 0 and "ok" in r.stdout:
        return None
    if "Permission denied" in r.stderr:
        return REFUSED
    said = [x.strip() for x in r.stderr.splitlines() if x.strip() and not x.startswith("**")]
    return "Could not sign in: " + (said[-1] if said else "ssh ended with code %d" % r.returncode)


def can_login(item):
    return login_problem(item) is None


def rdp_port(host):
    return next((p for p in RDP_PORTS if port_open(host, p, 2)), None)


def check(item):
    """[(ok, text)] one line per link, with what to do when it is broken."""
    h, out = item["host"], []
    if not port_open(h, 22, 4):
        out.append((False, "Cannot reach %s. Is it on, online, and signed in to the same Tailscale account?" % item["name"]))
        return out
    out.append((True, "Reachable over Tailscale"))
    problem = login_problem(item)
    out.append((problem is None, problem or "Terminal login works"))
    p = rdp_port(h)
    out.append((bool(p), "Remote Desktop ready" if p else "Remote Desktop is off (Windows Home cannot host it)"))
    shares = port_open(h, screen.PORT, 2)
    out.append((shares, "Screen sharing ready" if shares else "Screen sharing is off: click Share this screen there"))
    return out


def share_key(item):
    """The other laptop's screen sharing key, read over the paired SSH link so nobody has to copy it."""
    r = _run(ssh_args(item, ("-o", "BatchMode=yes", "-o", "ConnectTimeout=8")) + ["cmd /c type %APPDATA%\\Daelink\\share.key"], LOGIN_SECONDS)
    key = r.stdout.strip() if r and r.returncode == 0 else ""
    if not SHARE_KEY_RE.match(key):
        raise RuntimeError("Could not get the sharing key from %s." % item["name"])
    return key


def open_screen(item):
    """The other laptop's screen in its own window (and its own process, like the Windows app)."""
    subprocess.Popen([sys.executable, "-m", "daelink", "laptop", "screen", item["name"]], start_new_session=True)


TERMINALS = (("ptyxis", ["--"]), ("gnome-terminal", ["--"]), ("kgx", ["-e"]), ("konsole", ["-e"]), ("xfce4-terminal", ["-x"]),
             ("tilix", ["-e"]), ("wezterm", ["start", "--"]), ("foot", []), ("alacritty", ["-e"]), ("kitty", []), ("xterm", ["-e"]), ("x-terminal-emulator", ["-e"]))


def in_terminal(cmd):
    for name, flag in TERMINALS:
        if shutil.which(name):
            subprocess.Popen([name, *flag, *cmd], start_new_session=True)
            return True
    return False


def open_terminal(item):
    if not in_terminal(ssh_args(item)):
        raise RuntimeError("No terminal program found. Install one, e.g. sudo apt install gnome-terminal.")


DESKTOP_ID = "tech.daelus.Daelink.Desktop"


# Prints whether a Bluetooth headset or speaker is connected there, then the SHA-256 of the certificate Remote
# Desktop is using right now.
DESKTOP_SCRIPT = ("$ProgressPreference='SilentlyContinue';"
               "$a=Get-ChildItem 'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\MMDevices\\Audio\\Render' | "
               "Where-Object { (Get-ItemProperty $_.PSPath).DeviceState -eq 1 -and "
               "(Get-ItemProperty ($_.PSPath + '\\Properties')).'{a45c254e-df1c-4efd-8020-67d146a850e0},24' -like 'BTH*' };"
               "'bluetooth=' + [int][bool]$a;"
               "$t=(Get-CimInstance -Namespace root/cimv2/TerminalServices Win32_TSGeneralSetting).SSLCertificateSHA1Hash;"
               "$c=Get-ChildItem 'Cert:\\LocalMachine\\Remote Desktop','Cert:\\LocalMachine\\My' | "
               "Where-Object Thumbprint -eq $t | Select-Object -First 1;"
               "'cert=' + [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($c.RawData))")


def desktop_facts(item):
    """(certificate, headset): the other computer's Remote Desktop certificate or None, and whether it has a Bluetooth
    headset or speaker connected. Read over the paired SSH link. Windows makes a new certificate about twice a year, so
    remembering the first one would lock the user out."""
    script = base64.b64encode(DESKTOP_SCRIPT.encode("utf-16-le")).decode()
    r = _run(ssh_args(item, ("-o", "BatchMode=yes", "-o", "ConnectTimeout=8")) +
             ["powershell -NoProfile -OutputFormat Text -EncodedCommand " + script], 20)
    m = re.search(r"cert=((?:[0-9A-F]{2}-){31}[0-9A-F]{2})\b", r.stdout) if r and r.returncode == 0 else None
    headset = bool(r and re.search(r"^bluetooth=1\s*$", r.stdout, re.M))
    return (m.group(1).replace("-", ":").lower() if m else None), headset


def desktop_args(tool, item, port, fingerprint=None, headset=False):
    """The Remote Desktop command: the other computer fills this screen with nothing around it (Ctrl+Alt+Enter leaves)."""
    # On Auto, sound follows a headset connected to that computer; otherwise it comes here.
    choice = sound_of(item)
    there = choice == "there" or (choice == "auto" and headset)
    sound = "/audio-mode:1" if there else "/sound"
    # Only the certificate read over SSH; without that, trust the first one and refuse if it later changes.
    cert = "/cert:deny,fingerprint:sha256:" + fingerprint if fingerprint else "/cert:tofu"
    args = [tool, "/v:%s:%d" % (item["host"], port), "/u:" + item["user"], "/f", "/dynamic-resolution",
            "+fonts", "+wallpaper", "+clipboard", sound, "+auto-reconnect", "/network:auto", cert,
            "/wm-class:" + DESKTOP_ID, "/t:%s - Daelink" % item["name"]]
    if "\\" not in item["user"]:
        args.append("/d:")  # otherwise FreeRDP stops to ask for a domain
    if item.get("mic") is True and not there:  # with sound there, that computer uses its own microphone
        args.append("/microphone")
    return args


def open_desktop(item, password=None, failed=None, here=False):
    """With a password it starts straight away (sent on stdin, never on the command line).
    Without one, FreeRDP asks in a terminal (here=True: this one). failed(message) is called if it cannot connect.
    Takes a few seconds (it asks the other computer for its certificate), so call it off the window's thread."""
    port = rdp_port(item["host"]) or 3389
    for tool in ("xfreerdp3", "xfreerdp", "wlfreerdp"):
        if not shutil.which(tool):
            continue
        cmd = desktop_args(tool, item, port, *desktop_facts(item))
        if password is None and here:
            subprocess.call(cmd)  # typed in the terminal this was run from, errors shown there
            return
        if password is None:
            if not in_terminal(cmd):
                raise RuntimeError("No terminal program found to ask for the Windows password.")
            return
        proc = subprocess.Popen(cmd + ["/from-stdin:force"], stdin=subprocess.PIPE, stdout=subprocess.DEVNULL,
                                stderr=subprocess.DEVNULL, start_new_session=True)
        try:
            proc.stdin.write((password + "\n").encode())
            proc.stdin.close()
        except OSError:
            pass  # it already stopped; the watcher reports that
        threading.Thread(target=_watch_desktop, args=(proc, failed), daemon=True).start()
        return
    if shutil.which("remmina"):
        subprocess.Popen(["remmina", "-c", "rdp://%s@%s:%d" % (item["user"], item["host"], port)], start_new_session=True)
        return
    raise RuntimeError("No Remote Desktop program. Install one: sudo apt install freerdp3-x11")


def desktop_problem(code):
    """What a FreeRDP exit code means (client/X11/xfreerdp.h), or None when the session just ended."""
    if code < 128:
        return None
    if code in (132, 134, 154, 159):
        return "Check the Windows password (not the PIN)."
    if code == 135:
        return "Windows locked the account after too many wrong passwords. Wait a while, then try again."
    if code in (148, 149, 152):
        return "The Windows password has expired. Change it on that computer first."
    if code in (139, 140, 141, 147):
        return "Could not reach that computer."
    if code == 143:
        return "The secure connection was refused: its certificate is not the expected one."
    return "Check that the computer is on and Remote Desktop is allowed there."


def _watch_desktop(proc, failed):
    """Waits for the window to close, so no dead process is left behind, and reports a failed connection."""
    code = proc.wait()
    problem = desktop_problem(code)
    if problem and failed:
        failed("Remote Desktop could not connect (code %d). %s" % (code, problem))


def setup_link():
    """Open a terminal that installs Tailscale (if missing) and signs in. The user sees every command run."""
    steps = []
    if not shutil.which("tailscale"):
        steps.append("curl -fsSL https://tailscale.com/install.sh | sh")
    steps.append("sudo tailscale up --operator=\"$USER\"")
    script = "set -e; echo 'Daelink: setting up the private link. Follow the sign-in link it prints.'; " + "; ".join(steps) + \
             "; echo; echo 'Done. You can close this window and go back to Daelink.'; read -r -p 'Press Enter to close. ' _"
    return in_terminal(["bash", "-c", script])


# ---- command line: daelink laptop ... -----------------------------------------------------------------------

def cli(argv):
    usage = ("daelink laptop add <name> <windows-user> <address>   save a laptop\n"
             "daelink laptop setup                                 print the one line to paste on the Windows laptop\n"
             "daelink laptop list | check <name> | screen <name> | terminal <name> | desktop <name> | remove <name>")
    if not argv:
        print(usage)
        return 0
    cmd, args = argv[0], argv[1:]
    items = {x["name"]: x for x in load()}
    try:
        if cmd == "add" and len(args) == 3:
            add(*args)
            ensure_key()
            print("Saved. Now run: daelink laptop setup")
        elif cmd == "setup":
            ts = tailscale()
            if not ts["ip"]:
                print("Tailscale is not running on this laptop. Install and sign in first: https://tailscale.com/download")
                return 1
            srv = SetupServer(ts["ip"], ensure_key())
            print("On the Windows laptop: open PowerShell AS ADMINISTRATOR, paste this line, press Enter:\n\n  %s\n" % srv.line())
            print("Waiting (15 minutes at most)... press Ctrl+C to stop.")
            srv.fetched.wait(900)
            print("Fetched." if srv.fetched.is_set() else "Timed out.")
            srv.stop()
        elif cmd == "list":
            for x in items.values():
                print("%-16s %s@%s" % (x["name"], x["user"], x["host"]))
        elif cmd in ("check", "screen", "terminal", "desktop", "remove") and len(args) == 1:
            if args[0] not in items:
                print("No laptop called %r. Saved: %s" % (args[0], ", ".join(items) or "none"))
                return 1
            item = items[args[0]]
            if cmd == "check":
                res = check(item)
                for ok, text in res:
                    print(("  OK   " if ok else "  FAIL ") + text)
                # Either way of seeing the screen will do: Windows Home has no Remote Desktop.
                return 0 if len(res) == 4 and res[1][0] and (res[2][0] or res[3][0]) else 1
            if cmd == "screen":
                try:
                    from .screen_window import run
                except (ImportError, ValueError):
                    print("This needs GTK 4 for Python. Run ./install.sh in the Daelink folder: it prints the exact command.")
                    return 1
                return run(item["name"], item["host"], screen.PORT, lambda: share_key(item))
            if cmd == "terminal":
                open_terminal(item)
            elif cmd == "desktop":
                open_desktop(item, here=sys.stdin.isatty())
            else:
                remove(args[0])
        else:
            print(usage)
            return 1
    except (ValueError, RuntimeError) as ex:
        print(str(ex))
        return 1
    except KeyboardInterrupt:
        return 130
    return 0
