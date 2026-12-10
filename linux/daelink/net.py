"""
The phone is the default gateway on its USB tether and Wi-Fi hotspot networks.
Read straight from the kernel (/sys/class/net and /proc/net/route): no NetworkManager needed.
"""
import json
import subprocess
import os
import socket
import struct

SYS = "/sys/class/net"
ROUTES = "/proc/net/route"
# Kernel drivers Android USB tethering shows up as (RNDIS on most phones, NCM on newer ones).
TETHER_DRIVERS = {"rndis_host", "cdc_ether", "cdc_ncm", "cdc_eem", "cdc_subset", "ipheth"}


def _driver(name):
    try:
        return os.path.basename(os.readlink(os.path.join(SYS, name, "device", "driver")))
    except OSError:
        return ""


def _usb(name):
    try:
        return "/usb" in os.path.realpath(os.path.join(SYS, name, "device"))
    except OSError:
        return False


def is_tether(name):
    return _driver(name) in TETHER_DRIVERS and _usb(name)


def is_wifi(name):
    return os.path.isdir(os.path.join(SYS, name, "wireless")) or os.path.isdir(os.path.join(SYS, name, "phy80211"))


def is_bluetooth(name):
    return name.startswith("bnep") or _driver(name) == "bnep"


def _up(name):
    try:
        with open(os.path.join(SYS, name, "operstate")) as f:
            state = f.read().strip()
    except OSError:
        return False
    # USB network gadgets often report "unknown" while carrying traffic.
    return state in ("up", "unknown")


def gateways(routes_text=None):
    """{interface: [gateway ip, ...]} for IPv4 routes that have a gateway."""
    if routes_text is None:
        try:
            with open(ROUTES) as f:
                routes_text = f.read()
        except OSError:
            return {}
    out = {}
    for line in routes_text.split("\n")[1:]:
        p = line.split()
        if len(p) < 4:
            continue
        try:
            flags, gw = int(p[3], 16), int(p[2], 16)
        except ValueError:
            continue
        if not flags & 0x2 or gw == 0:  # RTF_GATEWAY
            continue
        ip = socket.inet_ntoa(struct.pack("<L", gw))
        if ip not in out.setdefault(p[0], []):
            out[p[0]].append(ip)
    return out


def on_link(ip, routes_text=None):
    """True when ip is on a network this laptop is directly connected to (same Wi-Fi, hotspot or tether)."""
    try:
        target = struct.unpack(">L", socket.inet_aton(ip))[0]
    except (OSError, struct.error):
        return False
    if routes_text is None:
        try:
            with open(ROUTES) as f:
                routes_text = f.read()
        except OSError:
            return False
    for line in routes_text.split("\n")[1:]:
        p = line.split()
        if len(p) < 8:
            continue
        try:
            dest, gw, flags, mask = int(p[1], 16), int(p[2], 16), int(p[3], 16), int(p[7], 16)
        except ValueError:
            continue
        if gw != 0 or mask == 0 or not flags & 0x1:  # only routes that are up and need no gateway
            continue
        # /proc/net/route prints addresses byte-swapped; turn them into ordinary numbers first.
        dest, mask = (struct.unpack(">L", struct.pack("<L", v))[0] for v in (dest, mask))
        if target & mask == dest & mask:
            return True
    return False


def _interfaces():
    try:
        return [n for n in sorted(os.listdir(SYS)) if n != "lo" and _up(n)]
    except OSError:
        return []


def tailscale_phone_ips(status_json=None):
    """IPv4 addresses of the Android devices that are online in this laptop's Tailscale network."""
    try:
        if status_json is None:
            status_json = subprocess.run(["tailscale", "status", "--json"], capture_output=True,
                                         text=True, timeout=5).stdout
        peers = (json.loads(status_json).get("Peer") or {}).values()
    except (OSError, ValueError, subprocess.TimeoutExpired):
        return []
    return [ip for p in peers if p.get("OS") == "android" and p.get("Online")
            for ip in p.get("TailscaleIPs", []) if "." in ip]


def phone_ips(tether_only=False):
    """Phone addresses the laptop can reach, USB tether first."""
    gw = gateways()
    tether, wifi = [], []
    for n in _interfaces():
        if is_tether(n):
            tether += gw.get(n, [])
        elif not tether_only and is_wifi(n):
            wifi += gw.get(n, [])
    seen, out = set(), []
    for ip in tether + wifi:
        if ip not in seen:
            seen.add(ip)
            out.append(ip)
    return out


def links():
    """One line describing which links to the phone are up."""
    gw = gateways()
    names = _interfaces()

    def show(label, match):
        return label + ": " + ("on" if any(gw.get(n) for n in names if match(n)) else "off")

    return show("USB tether", is_tether) + "   " + show("Wi-Fi", is_wifi) + "   " + show("Bluetooth", is_bluetooth)
