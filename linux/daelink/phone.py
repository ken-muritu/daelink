"""Finding the phone, Wi-Fi control, tethering and the health line. All calls block; run them off the UI thread."""
import re
import secrets
import time

from . import adb, net


class Phone:
    def __init__(self, mirror, status):
        self.mirror, self.status = mirror, status
        self.on_unapproved = None  # called when the phone has not allowed this laptop and pairing is needed

    # Make sure Wi-Fi control is listening while the cable is in, so unplugging later keeps working.
    def _enable_wifi_control(self, usb):
        ident = adb.shell(usb.serial, "getprop ro.serialno").strip()
        for ip in net.phone_ips():
            if self._connect_gateway(ip, ident):
                return
        # "adb tcpip" restarts the phone's USB stack, which turns USB tethering off and drops the laptop's internet.
        # Only do it when adbd is not already listening on the port.
        if adb.shell(usb.serial, "getprop service.adb.tcp.port").strip() == str(adb.PORT):
            return
        self.status("Turning on Wi-Fi control (USB tethering may need turning on again)...")
        adb.run("-s", usb.serial, "tcpip", str(adb.PORT))
        time.sleep(3)
        adb.run_wait(30000, "-s", usb.serial, "wait-for-device")
        for ip in net.phone_ips():
            self._connect_gateway(ip, ident)

    def _connect_gateway(self, ip, ident=None):
        """
        The network's gateway is the phone only on the phone's own hotspot or tether; elsewhere it is a router.
        So it counts only when the debugging port answers there and the device is the remembered phone (or `ident`).
        """
        ident = ident or self.mirror.settings.phoneId
        if not adb.answers(ip):
            return False
        self.status("Looking for the phone at " + ip + "...")
        if not adb.connect(ip):
            return False
        target = "%s:%d" % (ip, adb.PORT)
        if not ident or adb.shell(target, "getprop ro.serialno").strip() == ident:
            return True
        adb.run("disconnect", target)
        return False

    def connect_cable(self):
        usb = [d for d in adb.devices() if not d.wifi]
        ok = next((d for d in usb if d.ready), None)
        if ok is not None:
            if not self.mirror.is_open:
                self._enable_wifi_control(ok)
            return self.mirror.start(ok.serial)
        if any(d.state == "unauthorized" for d in usb):
            self.status('Unlock the phone and tap Allow on "Allow USB debugging?", then click Connect by cable.')
            return False
        if any(d.state == "no permissions" or d.state.startswith("no permissions") for d in usb):
            self.status("This laptop is blocking the phone's USB port. Run install.sh once (it adds the USB rule), "
                        "replug the cable, then click again.")
            return False
        if any(d.state == "offline" for d in usb):
            adb.run("reconnect", "offline")
            time.sleep(3)
            ok = next((d for d in adb.devices() if not d.wifi and d.ready), None)
            if ok is not None:
                return self.mirror.start(ok.serial)
        # Once Wi-Fi control is on, Android can stop answering on the cable itself; the USB tether network still runs over it.
        tether = next(iter(net.phone_ips(tether_only=True)), None)
        if tether is not None and adb.connect(tether):
            return self.mirror.start("%s:%d" % (tether, adb.PORT))
        self.status("No phone on the cable. Check USB debugging is on, replug, then click again.")
        return False

    def connect_wifi(self):
        # Drop dead network entries, then try every phone address the laptop can see.
        for d in adb.devices():
            if d.wifi and not d.ready:
                adb.run("disconnect", d.serial)
        for ip in net.phone_ips():
            if self._connect_gateway(ip):
                return self.mirror.start("%s:%d" % (ip, adb.PORT))
        usb = next((d for d in adb.devices() if not d.wifi and d.ready), None)
        settings = self.mirror.settings
        if self._connect_tailscale():
            return True
        if usb is not None:
            self._enable_wifi_control(usb)
            wifi = next((d for d in adb.devices() if d.wifi and d.ready), None)
            if wifi is not None:
                return self.mirror.start(wifi.serial)
            # Phone and laptop on the same Wi-Fi (not the phone's hotspot): ask the phone for its own address.
            ident = adb.shell(usb.serial, "getprop ro.serialno").strip()
            for ip in self.own_addresses(usb.serial):
                self.status("Looking for the phone at " + ip + " (same Wi-Fi)...")
                if adb.connect(ip):
                    settings.phoneAddress, settings.phoneId = ip, ident
                    try:
                        settings.save()
                    except OSError:
                        pass
                    return self.mirror.start("%s:%d" % (ip, adb.PORT))
        elif self._connect_saved():
            return self.mirror.start("%s:%d" % (settings.phoneAddress, adb.PORT))
        if self._connect_wireless_debugging():
            return True
        if any(d.wifi and d.state == "unauthorized" for d in adb.devices()):
            return self._wait_for_allow()
        self.status("The phone is online but not accepting connections; a restart turns Wi-Fi control off. "
                    "Plug in the cable once, or use Connect by QR code."
                    if usb is not None or net.tailscale_phone_ips() else
                    "The phone was not found on this network. Join its hotspot or the same Wi-Fi, or plug in the cable once.")
        return False

    def _wait_for_allow(self):
        """
        The phone answers but has not allowed this laptop. It should be asking; but Android shows one question at a time
        and drops all later ones while an old one was never answered ("prompt currently pending, skipping" in its log),
        so asking again cannot help. Pairing does not need that question.
        """
        self.status('Unlock the phone and tap Allow on "Allow USB debugging?"...')
        for _ in range(8):
            time.sleep(1)
            ok = next((d for d in adb.devices() if d.wifi and d.ready), None)
            if ok is not None:
                return self.mirror.start(ok.serial)
        if self.on_unapproved is not None:
            self.status("The phone did not ask. Pair it once instead: follow the steps in the window that opened.")
            self.on_unapproved()
        else:
            self.status("The phone did not ask. Use Connect by QR code once.")
        return False

    @staticmethod
    def own_addresses(serial):
        """The phone's own addresses that this laptop can reach directly, e.g. when both are on the same Wi-Fi."""
        out = adb.shell(serial, "ip -f inet -o addr show")
        return [m.group(2) for m in re.finditer(r"^\d+:\s+(\S+)\s+inet\s+([\d.]+)/", out, re.MULTILINE)
                if m.group(1) != "lo" and net.on_link(m.group(2))]

    def _connect_saved(self):
        """Reconnects to where the phone was last seen on a shared Wi-Fi, and makes sure it is the same phone."""
        settings = self.mirror.settings
        ip, ident = settings.phoneAddress, settings.phoneId
        if not isinstance(ip, str) or not isinstance(ident, str) or not ident or not net.on_link(ip):
            return False
        self.status("Looking for the phone at " + ip + " (same Wi-Fi)...")
        if not adb.connect(ip):
            return False
        target = "%s:%d" % (ip, adb.PORT)
        if adb.shell(target, "getprop ro.serialno").strip() == ident:
            return True
        adb.run("disconnect", target)  # the address now belongs to some other device
        return False

    def connect_auto(self):
        self.status("Looking for the phone...")
        adb.run("start-server")
        usb = [d for d in adb.devices() if not d.wifi]
        if any(d.state != "unauthorized" for d in usb):
            if self.connect_cable():
                return
        elif any(d.state == "unauthorized" for d in usb):
            self.connect_cable()
            return
        self.connect_wifi()

    def reset(self):
        self.status("Restarting the phone connection...")
        adb.run("kill-server")
        adb.run("start-server")
        time.sleep(2)
        adb.run("reconnect", "offline")
        for ip in net.phone_ips():
            self._connect_gateway(ip)
        if not any(x.wifi and x.ready for x in adb.devices()):
            self._connect_saved()
        d = adb.devices()
        cable = any(not x.wifi and x.ready for x in d)
        wifi = any(x.wifi and x.ready for x in d)
        allow = any(x.state == "unauthorized" for x in d)
        self.status("Cable: " + ("ready" if cable else "tap Allow on the phone" if allow else "not found") +
                    "   Wi-Fi: " + ("ready" if wifi else "not available"))

    def turn_on_usb_tether(self):
        """
        Turns USB tethering on with the Settings switch (TETHER_SETTINGS + a tap on the switch).
        Never "svc usb setFunctions": it left adb stuck offline until the cable was replugged.
        """
        if net.phone_ips(tether_only=True):
            self.status("USB tethering is already on.")
            return
        serial = adb.any_ready(self.mirror.serial)
        if serial is None:
            self.status("Connect to the phone first.")
            return
        self.status("Opening the tethering settings on the phone...")
        adb.run("-s", serial, "shell", "am", "start", "-a", "android.settings.TETHER_SETTINGS")
        time.sleep(1.5)
        xml = adb.shell(serial, "uiautomator dump /sdcard/daelink-ui.xml >/dev/null && cat /sdcard/daelink-ui.xml; "
                                "rm -f /sdcard/daelink-ui.xml")
        nodes = re.findall(r"<node [^>]*>", xml)

        def attr(node, name):
            m = re.search(" " + name + '="([^"]*)"', node)
            return m.group(1) if m else ""

        def bounds(node):
            m = re.search(r"\[(\d+),(\d+)\]\[(\d+),(\d+)\]", attr(node, "bounds"))
            return [int(v) for v in m.groups()] if m else None

        switches = [n for n in nodes if attr(n, "class") == "android.widget.Switch" and bounds(n)]
        label = next((n for n in nodes if re.match(r"USB tether", attr(n, "text"), re.IGNORECASE)), None)
        sw = None
        if label is not None and bounds(label) and switches:
            lb = bounds(label)
            cy = (lb[1] + lb[3]) / 2
            sw = min(switches, key=lambda s: abs((bounds(s)[1] + bounds(s)[3]) / 2 - cy))
        # Fallback from the tested Samsung layout: hotspot, Bluetooth, USB, Ethernet.
        if sw is None and len(switches) >= 3:
            sw = switches[2]
        if sw is None:
            self.status("Could not find the USB tethering switch. Turn it on in the phone's Settings.")
            return
        if attr(sw, "enabled") == "false":
            self.status("USB tethering needs the cable. Plug it in, then try again.")
            return
        if attr(sw, "checked") != "true":
            b = bounds(sw)
            adb.shell(serial, "input tap %d %d" % ((b[0] + b[2]) // 2, (b[1] + b[3]) // 2))
        self.status("Waiting for the USB tether network...")
        for _ in range(20):
            time.sleep(0.5)
            if net.phone_ips(tether_only=True):
                adb.shell(serial, "input keyevent KEYCODE_BACK")
                self.status("USB tethering is on.")
                return
        self.status("The switch is on but this laptop has no USB tether network yet. Wait a moment, or replug the cable.")

    def health(self):
        """Battery, temperature and the data SIM's network, e.g. "Battery 35% · 47.0 °C (hot) · Data: Faiba 4G/LTE (LTE)"."""
        serial = adb.any_ready(self.mirror.serial)
        if serial is None:
            return "Phone: not connected"
        batt = adb.shell(serial, "dumpsys battery")
        parts = []
        level = re.search(r"level: (\d+)", batt)
        if level:
            charging = re.search(r"(AC|USB|Wireless) powered: true", batt)
            parts.append("Battery " + level.group(1) + "%" + (" (charging)" if charging else ""))
        temp = re.search(r"temperature: (\d+)", batt)
        if temp:
            c = int(temp.group(1)) / 10
            parts.append("%.1f °C" % c + (" (hot)" if c >= 45 else ""))

        info = adb.shell(serial, "getprop gsm.network.type; getprop gsm.operator.alpha; "
                                 "settings get global multi_sim_data_call; dumpsys isub | grep sSlotIndexToSubId")
        lines = [l.strip() for l in info.split("\n")]
        if len(lines) >= 3:
            types, names = lines[0].split(","), lines[1].split(",")
            slot = 0
            m = re.search(r"sSlotIndexToSubId\[(\d+)\]: subIds=\d+=\[" + re.escape(lines[2]) + r"\]", info)
            if m:
                slot = int(m.group(1))
            elif len(types) > 1 and types[0] == "Unknown":
                slot = 1
            kind = types[slot] if slot < len(types) else ""
            name = names[slot] if slot < len(names) else ""
            if kind or name:
                parts.append("Data: " + (name or "SIM %d" % (slot + 1)) + (" (" + kind + ")" if kind else ""))
        return " · ".join(parts) if parts else "Phone: no details"

    @staticmethod
    def is_hot(health):
        return "(hot)" in health

    def open_app(self, pkg):
        """Opens an app on the phone (shown in the mirror window)."""
        serial = adb.any_ready(self.mirror.serial)
        if serial is None:
            return
        if not self.mirror.is_open:
            self.mirror.start(serial)
        adb.run("-s", serial, "shell", "monkey", "-p", pkg, "-c", "android.intent.category.LAUNCHER", "1")

    def pair_wifi(self, host_port, code):
        """
        Android 11+ wireless debugging: pair once with the code from Settings, then connect over Wi-Fi with no cable,
        even after the phone restarts (while both are on the same Wi-Fi and wireless debugging is on).
        """
        self.status("Pairing with " + host_port + "...")
        r = adb.run("pair", host_port, code)
        if "Successfully paired" not in r:
            self.status("Pairing failed: " + r)
            return False
        host = host_port.rsplit(":", 1)[0]
        for _ in range(5):  # the phone takes a moment to announce itself after pairing
            time.sleep(1.5)
            if self._connect_wireless_debugging(host, adopt=True):
                return True
        self.status("Paired. Now click Connect by Wi-Fi.")
        return False

    @staticmethod
    def new_qr():
        """A one-off name and password, and the text of the QR code Android's "Pair device with QR code" reads."""
        name, password = "daelink-" + secrets.token_hex(4), secrets.token_hex(8)
        return name, password, "WIFI:T:ADB;S:%s;P:%s;;" % (name, password)

    def pair_qr(self, name, password, stop, wait=120):
        """Waits for the phone to scan the QR code, then pairs and connects. stop() is true once it is not wanted."""
        pattern = r"^%s\s+_adb-tls-pairing\._tcp\.?\s+([\d.]+:\d+)" % re.escape(name)
        deadline = time.monotonic() + wait
        while not stop() and time.monotonic() < deadline:
            found = re.search(pattern, adb.run("mdns", "services"), re.MULTILINE)
            if found:
                return self.pair_wifi(found.group(1), password)
            time.sleep(1)
        if not stop():
            self.status("The QR code was not scanned. Check the phone and laptop are on the same Wi-Fi.")
        return False

    def _connect_tailscale(self):
        """Reaches the phone over Tailscale from any network. Skips a device that is not the remembered phone."""
        ident = self.mirror.settings.phoneId
        for ip in net.tailscale_phone_ips():
            self.status("Looking for the phone at " + ip + " (Tailscale)...")
            if not adb.connect(ip):
                continue
            target = "%s:%d" % (ip, adb.PORT)
            if ident and adb.shell(target, "getprop ro.serialno").strip() != ident:
                adb.run("disconnect", target)
                continue
            return self.mirror.start(target)
        return False

    def _connect_wireless_debugging(self, host=None, adopt=False):
        """Finds phones that advertise wireless debugging on the network (mDNS) and connects to the first one."""
        for m in re.finditer(r"_adb-tls-connect\._tcp\.?\s+([\d.]+:\d+)", adb.run("mdns", "services")):
            target = m.group(1)
            if host and target.rsplit(":", 1)[0] != host:
                continue
            # The first attempt often fails while the phone is still checking this laptop's key; try again.
            if "connected to" in adb.run("connect", target) or "connected to" in adb.run("connect", target):
                if adopt:  # the person just paired this phone, so it is now the one to remember
                    self._remember(target)
                return self.mirror.start(self._reopen_port(target))
        return False

    def _remember(self, target):
        ident = adb.shell(target, "getprop ro.serialno").strip()
        if not ident:
            return
        settings = self.mirror.settings
        settings.phoneId, settings.phoneAddress = ident, target.rsplit(":", 1)[0]
        try:
            settings.save()
        except OSError:
            pass

    def _reopen_port(self, target):
        """A phone restart closes the fixed debugging port, which Tailscale needs: the wireless debugging port
        changes and is only announced on the local network. Opens it again and returns the address to use."""
        ident = self.mirror.settings.phoneId
        if ident and adb.shell(target, "getprop ro.serialno").strip() != ident:
            return target
        host = target.rsplit(":", 1)[0]
        # "adb tcpip" restarts adbd and can drop USB tethering, so only run it when the port is closed.
        if adb.shell(target, "getprop service.adb.tcp.port").strip() != str(adb.PORT):
            self.status("Turning on Wi-Fi control again...")
            adb.run("-s", target, "tcpip", str(adb.PORT))
        for _ in range(4):
            time.sleep(3)
            if adb.connect(host):
                adb.run("disconnect", target)
                return "%s:%d" % (host, adb.PORT)
        adb.run("connect", target)
        return target
