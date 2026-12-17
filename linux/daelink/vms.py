"""Azure VMs: talks to the VM control service on the laptop that holds the Remote Desktop windows.

The service (see docs/vms.md) answers on that laptop's Tailscale address and wants a secret token in every request.
Daelink keeps one link, "http://100.x.y.z:8765/?t=TOKEN", in settings and uses it for status, open and reconnect.
"""
import json
import re
import urllib.error
import urllib.parse
import urllib.request

# Tailscale addresses (100.64.0.0/10) or a plain host name, an optional port, and a hex-ish token.
LINK_RE = re.compile(r"^http://([A-Za-z0-9][A-Za-z0-9.\-]{0,252})(?::(\d{2,5}))?/?\?t=([A-Za-z0-9]{16,128})$")
TIMEOUT = 8


def parse(link):
    """(base url, token) from a pasted link, or None when it does not look like one."""
    m = LINK_RE.match((link or "").strip())
    if not m:
        return None
    host, port, token = m.groups()
    if port and not 1 <= int(port) <= 65535:
        return None
    return "http://%s%s" % (host, ":" + port if port else ""), token


def _call(link, path, extra=None):
    parsed = parse(link)
    if not parsed:
        raise RuntimeError("That is not a VM control link.")
    base, token = parsed
    query = urllib.parse.urlencode(dict({"t": token}, **(extra or {})))
    try:
        with urllib.request.urlopen("%s/api/%s?%s" % (base, path, query), timeout=TIMEOUT) as r:
            return json.loads(r.read().decode("utf-8"))
    except urllib.error.HTTPError as ex:
        raise RuntimeError("The VM service refused the link (wrong or old token)." if ex.code == 403
                           else "The VM service answered %d." % ex.code)
    except (urllib.error.URLError, OSError, ValueError):
        raise RuntimeError("Cannot reach the VM service. Is that laptop on and on Tailscale?")


def status(link):
    """{'vms': [{'name', 'up'}], 'paused': bool}"""
    return _call(link, "status")


def summary(st):
    up = sum(1 for v in st.get("vms", []) if v.get("up"))
    total = len(st.get("vms", []))
    down = [v["name"] for v in st.get("vms", []) if not v.get("up")]
    text = "%d of %d connected" % (up, total)
    if down:
        text += " (down: %s)" % ", ".join(down)
    if st.get("paused"):
        text += ". Watchdog paused"
    return text


def open_all(link):
    _call(link, "open")


def reconnect(link, name):
    _call(link, "reconnect", {"vm": name})


def set_paused(link, paused):
    _call(link, "pause" if paused else "resume")


def page_url(link):
    parsed = parse(link)
    return "%s/?t=%s" % parsed if parsed else None
