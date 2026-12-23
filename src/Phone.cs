using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;

namespace Daelink
{
    /// <summary>Finding the phone, Wi-Fi control, tethering and the health line. All calls block; run them off the UI thread.</summary>
    sealed class Phone
    {
        readonly Mirror mirror;
        readonly Action<string> status;

        public Phone(Mirror mirror, Action<string> status) { this.mirror = mirror; this.status = status; }

        // Make sure Wi-Fi control is listening while the cable is in, so unplugging later keeps working.
        void EnableWifiControl(Device usb)
        {
            Remember(usb);
            foreach (var ip in Net.PhoneIPs()) if (ConnectGateway(ip)) return;
            // "adb tcpip" restarts the phone's USB stack, which turns USB tethering off and drops the PC's internet.
            // Only do it when adbd is not already listening on the port.
            if (Adb.Shell(usb.Serial, "getprop service.adb.tcp.port").Trim() == Adb.Port.ToString()) return;
            status("Turning on Wi-Fi control (USB tethering may need turning on again)...");
            Adb.Run("-s", usb.Serial, "tcpip", Adb.Port.ToString());
            Thread.Sleep(3000);
            Adb.RunWait(30000, "-s", usb.Serial, "wait-for-device");
            foreach (var ip in Net.PhoneIPs()) ConnectGateway(ip);
        }

        void Remember(Device usb)
        {
            var ident = Adb.Shell(usb.Serial, "getprop ro.serialno").Trim();
            if (ident.Length == 0 || ident == mirror.Settings.PhoneId) return;
            mirror.Settings.PhoneId = ident;
            try { mirror.Settings.Save(); } catch { }
        }

        // True when the device is the remembered phone, or none has been remembered yet.
        bool IsOurs(string serial)
        {
            var ident = mirror.Settings.PhoneId;
            return string.IsNullOrEmpty(ident) || Adb.Shell(serial, "getprop ro.serialno").Trim() == ident;
        }

        // The network's gateway is the phone only on the phone's own hotspot or tether; elsewhere it is a router. So it
        // counts only when the debugging port answers there and the device is the remembered phone.
        bool ConnectGateway(string ip)
        {
            if (!Adb.Answers(ip)) return false;
            status("Looking for the phone at " + ip + "...");
            if (!Adb.Connect(ip)) return false;
            var target = ip + ":" + Adb.Port;
            if (IsOurs(target)) return true;
            Adb.Run("disconnect", target);
            return false;
        }

        // The phone on another network: Tailscale reaches it wherever both are, while port 5555 is open.
        bool ConnectTailscale()
        {
            foreach (var ip in Net.TailscalePhoneIPs())
            {
                status("Looking for the phone over Tailscale...");
                if (!Adb.Connect(ip)) continue;
                var target = ip + ":" + Adb.Port;
                if (IsOurs(target)) return mirror.Start(target);
                Adb.Run("disconnect", target);
            }
            return false;
        }

        // A phone restart closes the fixed debugging port, which Tailscale needs: the wireless debugging port
        // changes and is only announced on the local network. Opens it again and returns the address to use.
        string ReopenPort(string target)
        {
            if (!IsOurs(target)) return target;
            var host = target.Substring(0, target.LastIndexOf(':'));
            // "adb tcpip" restarts adbd and can drop USB tethering, so only run it when the port is closed.
            if (Adb.Shell(target, "getprop service.adb.tcp.port").Trim() != Adb.Port.ToString())
            {
                status("Turning on Wi-Fi control again...");
                Adb.Run("-s", target, "tcpip", Adb.Port.ToString());
            }
            for (var i = 0; i < 4; i++)
            {
                Thread.Sleep(3000);
                if (!Adb.Connect(host)) continue;
                Adb.Run("disconnect", target);
                return host + ":" + Adb.Port;
            }
            Adb.Run("connect", target);
            return target;
        }

        /// <summary>Opens the pairing window; set by the panel.</summary>
        public Action NeedPairing;

        public bool ConnectCable()
        {
            var usb = Adb.Devices().Where(d => !d.Wifi).ToList();
            var ok = usb.FirstOrDefault(d => d.Ready);
            if (ok != null)
            {
                if (!mirror.IsOpen) EnableWifiControl(ok);
                return mirror.Start(ok.Serial);
            }
            if (usb.Any(d => d.State == "unauthorized"))
            {
                status("Unlock the phone and tap Allow on \"Allow USB debugging?\", then click Connect by cable.");
                return false;
            }
            if (usb.Any(d => d.State == "offline"))
            {
                Adb.Run("reconnect", "offline");
                Thread.Sleep(3000);
                ok = Adb.Devices().FirstOrDefault(d => !d.Wifi && d.Ready);
                if (ok != null) return mirror.Start(ok.Serial);
            }
            // Once Wi-Fi control is on, Android stops answering on the cable itself; the USB tether network still runs over it.
            var tether = Net.PhoneIPs(tetherOnly: true).FirstOrDefault();
            if (tether != null && Adb.Connect(tether)) return mirror.Start(tether + ":" + Adb.Port);
            status("No phone on the cable. Check USB debugging is on, replug, then click again.");
            return false;
        }

        public bool ConnectWifi()
        {
            // Drop dead network entries, then try every phone address the laptop can see.
            foreach (var d in Adb.Devices().Where(d => d.Wifi && !d.Ready)) Adb.Run("disconnect", d.Serial);
            foreach (var ip in Net.PhoneIPs())
                if (ConnectGateway(ip)) return mirror.Start(ip + ":" + Adb.Port);
            if (ConnectTailscale()) return true;
            var usb = Adb.Devices().FirstOrDefault(d => !d.Wifi && d.Ready);
            if (usb != null)
            {
                EnableWifiControl(usb);
                var net = Adb.Devices().FirstOrDefault(d => d.Wifi && d.Ready);
                if (net != null) return mirror.Start(net.Serial);
            }
            if (ConnectWirelessDebugging()) return true;
            // A phone that has not yet allowed this computer shows up here, not under "Wi-Fi control is off".
            if (Adb.Devices().Any(d => d.Wifi && d.State == "unauthorized"))
            {
                status("Unlock the phone and tap Allow on \"Allow USB debugging?\".");
                for (var i = 0; i < 8; i++)
                {
                    Thread.Sleep(1000);
                    var allowed = Adb.Devices().FirstOrDefault(d => d.Wifi && d.Ready);
                    if (allowed != null) return mirror.Start(allowed.Serial);
                }
                // An unanswered prompt can block every later one, so go to pairing, which does not need it.
                status("No Allow on the phone. Pair with the QR code or a pairing code instead.");
                NeedPairing?.Invoke();
                return false;
            }
            status(usb != null || Net.TailscalePhoneIPs().Count > 0
                ? "The phone is online but not accepting connections; a restart turns Wi-Fi control off. Plug in the cable once, or use Connect by QR code."
                : "The phone was not found. Join its hotspot or the same Wi-Fi, or plug in the cable once.");
            return false;
        }

        public void ConnectAuto()
        {
            status("Looking for the phone...");
            Adb.Run("start-server");
            var usb = Adb.Devices().Where(d => !d.Wifi).ToList();
            if (usb.Any(d => d.State != "unauthorized")) { if (ConnectCable()) return; }
            else if (usb.Any(d => d.State == "unauthorized")) { ConnectCable(); return; }
            ConnectWifi();
        }

        public void Reset()
        {
            status("Restarting the phone connection...");
            Adb.Run("kill-server");
            Adb.Run("start-server");
            Thread.Sleep(2000);
            Adb.Run("reconnect", "offline");
            foreach (var ip in Net.PhoneIPs()) ConnectGateway(ip);
            var d = Adb.Devices();
            bool cable = d.Any(x => !x.Wifi && x.Ready), wifi = d.Any(x => x.Wifi && x.Ready);
            bool allow = d.Any(x => x.State == "unauthorized");
            status("Cable: " + (cable ? "ready" : allow ? "tap Allow on the phone" : "not found") +
                   "   Wi-Fi: " + (wifi ? "ready" : "not available"));
        }

        /// <summary>
        /// Turns USB tethering on with the Settings switch (TETHER_SETTINGS + a tap on the switch).
        /// Never "svc usb setFunctions": it left adb stuck offline until the cable was replugged.
        /// </summary>
        public void TurnOnUsbTether()
        {
            if (Net.PhoneIPs(tetherOnly: true).Count > 0) { status("USB tethering is already on."); return; }
            var serial = Adb.AnyReady(mirror.Serial);
            if (serial == null) { status("Connect to the phone first."); return; }
            status("Opening the tethering settings on the phone...");
            Adb.Run("-s", serial, "shell", "am", "start", "-a", "android.settings.TETHER_SETTINGS");
            Thread.Sleep(1500);
            var xml = Adb.Shell(serial, "uiautomator dump /sdcard/daelink-ui.xml >/dev/null && cat /sdcard/daelink-ui.xml; rm -f /sdcard/daelink-ui.xml");
            var nodes = Regex.Matches(xml, @"<node [^>]*>").Cast<Match>().Select(m => m.Value).ToList();

            string Attr(string node, string name)
            {
                var m = Regex.Match(node, " " + name + "=\"([^\"]*)\"");
                return m.Success ? m.Groups[1].Value : "";
            }
            int[] Bounds(string node)
            {
                var m = Regex.Match(Attr(node, "bounds"), @"\[(\d+),(\d+)\]\[(\d+),(\d+)\]");
                return m.Success ? Enumerable.Range(1, 4).Select(i => int.Parse(m.Groups[i].Value)).ToArray() : null;
            }

            var switches = nodes.Where(n => Attr(n, "class") == "android.widget.Switch" && Bounds(n) != null).ToList();
            var label = nodes.FirstOrDefault(n => Regex.IsMatch(Attr(n, "text"), @"^USB tether", RegexOptions.IgnoreCase));
            string sw = null;
            if (label != null && switches.Count > 0)
            {
                var lb = Bounds(label);
                double cy = (lb[1] + lb[3]) / 2.0;
                sw = switches.OrderBy(s => Math.Abs((Bounds(s)[1] + Bounds(s)[3]) / 2.0 - cy)).First();
            }
            // Fallback from the tested Samsung layout: hotspot, Bluetooth, USB, Ethernet.
            if (sw == null && switches.Count >= 3) sw = switches[2];
            if (sw == null) { status("Could not find the USB tethering switch. Turn it on in the phone's Settings."); return; }
            if (Attr(sw, "enabled") == "false") { status("USB tethering needs the cable. Plug it in, then try again."); return; }
            if (Attr(sw, "checked") != "true")
            {
                var b = Bounds(sw);
                Adb.Shell(serial, "input tap " + (b[0] + b[2]) / 2 + " " + (b[1] + b[3]) / 2);
            }
            status("Waiting for the USB tether network...");
            for (int i = 0; i < 20; i++)
            {
                Thread.Sleep(500);
                if (Net.PhoneIPs(tetherOnly: true).Count > 0)
                {
                    Adb.Shell(serial, "input keyevent KEYCODE_BACK");
                    status("USB tethering is on.");
                    return;
                }
            }
            status("The switch is on but Windows has no USB tether network yet. Wait a moment, or replug the cable.");
        }

        /// <summary>Battery, temperature and the data SIM's network, e.g. "Battery 35% · 47.0 °C (hot) · Data: Faiba 4G/LTE (LTE)".</summary>
        public string Health()
        {
            var serial = Adb.AnyReady(mirror.Serial);
            if (serial == null) return "Phone: not connected";
            var batt = Adb.Shell(serial, "dumpsys battery");
            var parts = new List<string>();
            var level = Regex.Match(batt, @"level: (\d+)");
            if (level.Success) parts.Add("Battery " + level.Groups[1].Value + "%" + (Regex.IsMatch(batt, @"(AC|USB|Wireless) powered: true") ? " (charging)" : ""));
            var temp = Regex.Match(batt, @"temperature: (\d+)");
            if (temp.Success)
            {
                double c = int.Parse(temp.Groups[1].Value) / 10.0;
                parts.Add(c.ToString("0.0", CultureInfo.InvariantCulture) + " °C" + (c >= 45 ? " (hot)" : ""));
            }

            var info = Adb.Shell(serial,
                "getprop gsm.network.type; getprop gsm.operator.alpha; settings get global multi_sim_data_call; dumpsys isub | grep sSlotIndexToSubId");
            var lines = info.Split('\n').Select(l => l.Trim()).ToList();
            if (lines.Count >= 3)
            {
                var types = lines[0].Split(',');
                var names = lines[1].Split(',');
                int slot = 0;
                var map = Regex.Match(info, @"sSlotIndexToSubId\[(\d+)\]: subIds=\d+=\[" + Regex.Escape(lines[2]) + @"\]");
                if (map.Success) slot = int.Parse(map.Groups[1].Value);
                else if (types.Length > 1 && types[0] == "Unknown") slot = 1;
                string type = slot < types.Length ? types[slot] : "", name = slot < names.Length ? names[slot] : "";
                if (type != "" || name != "") parts.Add("Data: " + (name != "" ? name : "SIM " + (slot + 1)) + (type != "" ? " (" + type + ")" : ""));
            }
            return parts.Count > 0 ? string.Join(" · ", parts) : "Phone: no details";
        }

        public static bool IsHot(string health) => health.Contains("(hot)");

        /// <summary>Opens an app on the phone (shown in the mirror window).</summary>
        public void OpenApp(string pkg)
        {
            var serial = Adb.AnyReady(mirror.Serial);
            if (serial == null) return;
            if (!mirror.IsOpen) mirror.Start(serial);
            Adb.Run("-s", serial, "shell", "monkey", "-p", pkg, "-c", "android.intent.category.LAUNCHER", "1");
        }

        /// <summary>
        /// Android 11+ wireless debugging: pair once with the code from Settings, then connect over Wi-Fi with no cable,
        /// even after the phone restarts (while both are on the same Wi-Fi and wireless debugging is on).
        /// </summary>
        public bool PairWifi(string hostPort, string code)
        {
            status("Pairing with " + hostPort + "...");
            var r = Adb.Run("pair", hostPort, code);
            if (!r.Contains("Successfully paired")) { status("Pairing failed: " + r); return false; }
            var host = hostPort.Substring(0, hostPort.LastIndexOf(':'));
            for (var i = 0; i < 5; i++) // the phone takes a moment to announce itself after pairing
            {
                Thread.Sleep(1500);
                if (ConnectWirelessDebugging(host, adopt: true)) return true;
            }
            status("Paired. Now click Connect by Wi-Fi.");
            return false;
        }

        /// <summary>A one-off name and password, and the text of the QR code Android's "Pair device with QR code" reads.</summary>
        public static (string Name, string Password, string Text) NewQr()
        {
            string Hex(int bytes)
            {
                var b = new byte[bytes];
                using (var random = RandomNumberGenerator.Create()) random.GetBytes(b);
                return BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
            }
            string name = "daelink-" + Hex(4), password = Hex(8);
            return (name, password, "WIFI:T:ADB;S:" + name + ";P:" + password + ";;");
        }

        /// <summary>Waits for the phone to scan the QR code, then pairs and connects. stop() is true once it is not wanted.</summary>
        public bool PairQr(string name, string password, Func<bool> stop, int waitSeconds = 120)
        {
            var pattern = "^" + Regex.Escape(name) + @"\s+_adb-tls-pairing\._tcp\.?\s+([\d.]+:\d+)";
            var deadline = DateTime.UtcNow.AddSeconds(waitSeconds);
            while (!stop() && DateTime.UtcNow < deadline)
            {
                var found = Regex.Match(Adb.Run("mdns", "services"), pattern, RegexOptions.Multiline);
                if (found.Success) return PairWifi(found.Groups[1].Value, password);
                Thread.Sleep(1000);
            }
            if (!stop()) status("The QR code was not scanned. Check the phone and PC are on the same Wi-Fi.");
            return false;
        }

        /// <summary>Finds phones that advertise wireless debugging on the network (mDNS) and connects to the first one.</summary>
        bool ConnectWirelessDebugging(string host = null, bool adopt = false)
        {
            foreach (Match m in Regex.Matches(Adb.Run("mdns", "services"), @"_adb-tls-connect\._tcp\.?\s+([\d.]+:\d+)"))
            {
                var target = m.Groups[1].Value;
                if (host != null && !target.StartsWith(host + ":", StringComparison.Ordinal)) continue;
                // The first attempt often fails while the phone is still checking this PC's key; try again.
                if (Adb.Run("connect", target).Contains("connected to") || Adb.Run("connect", target).Contains("connected to"))
                {
                    if (adopt) // the person just paired this phone, so it is now the one to remember
                        Remember(new Device { Serial = target });
                    return mirror.Start(ReopenPort(target));
                }
            }
            return false;
        }
    }
}
