using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace Daelink
{
    /// <summary>The phone window: scrcpy's own, so input works natively, under the phone's name and Daelink's icon.</summary>
    sealed class Mirror
    {
        public static string ScrcpyPath;
        // Light settings so the phone stays cooler.
        static readonly string[] Flags = { "--max-size=1024", "--max-fps=30", "--video-bit-rate=4M" };
        static readonly string LogPath = Path.Combine(Path.GetTempPath(), "daelink-scrcpy.log");

        readonly Settings settings;
        readonly Action<string> status;
        Process proc;

        public string Serial { get; private set; }
        public bool IsOpen { get { try { return proc != null && !proc.HasExited; } catch { return false; } } }

        public Settings Settings => settings;

        public Mirror(Settings settings, Action<string> status) { this.settings = settings; this.status = status; }

        static string How(string serial)
        {
            if (serial.Contains("._tcp")) return "Wi-Fi";
            if (!serial.Contains(":")) return "the cable";
            var ip = serial.Split(':')[0];
            return Net.PhoneIPs(tetherOnly: true).Contains(ip) ? "the cable (USB tether)" : "Wi-Fi (" + ip + ")";
        }

        // Playback devices Windows has right now. A Remote Desktop session without sound has none.
        [DllImport("winmm.dll")]
        static extern int waveOutGetNumDevs();

        // A phone linked by fingerprint is the user's: from then on other devices are not taken for it.
        void Remember(string serial)
        {
            if (!string.IsNullOrEmpty(settings.PhoneId) || settings.NoFingerprint || settings.PhoneKeys == null || settings.PhoneKeys.Count == 0) return;
            var ident = Adb.Shell(serial, "getprop ro.serialno").Trim();
            if (!System.Text.RegularExpressions.Regex.IsMatch(ident, "^[A-Za-z0-9._-]+$")) return;
            settings.PhoneId = ident;
            try { settings.Save(); } catch { }
        }

        public bool Start(string serial)
        {
            if (IsOpen) { status("The phone window is already open."); return true; }
            if (!Security.Confirm(serial, settings, status)) return false;
            Remember(serial);
            // Lets the phone app keep Wireless debugging on after a restart, if the user switches that on there.
            // Does nothing when the app is not installed.
            Adb.Run("-s", serial, "shell", "pm", "grant", "tech.daelus.daelink", "android.permission.WRITE_SECURE_SETTINGS");
            var how = How(serial);
            status("Opening the phone screen over " + how + "...");
            Serial = serial;

            var args = new List<string> { "--serial=" + serial };
            args.AddRange(Flags);
            var title = WindowTitle(settings.Title, Adb.Shell(serial, NameQuery));
            args.Add("--window-title=" + title);
            args.AddRange(LifeSizeArgs(serial));
            // scrcpy closes again straight away if it cannot open a speaker here.
            bool noSpeaker = settings.Sound != "phone" && waveOutGetNumDevs() == 0;
            if (settings.Sound == "phone" || noSpeaker) args.Add("--no-audio");
            var note = noSpeaker ? " Sound stays on the phone: this computer has no speaker right now." : "";
            // Phone screen off while mirroring: cooler, saves battery, nobody reads it over your shoulder.
            if (!settings.KeepPhoneScreenOn) { args.Add("--turn-screen-off"); args.Add("--stay-awake"); }

            var log = new List<string>();
            var psi = new ProcessStartInfo(ScrcpyPath, Adb.Quote(args))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(ScrcpyPath),
            };
            var icons = IconDir();
            if (icons != null) psi.EnvironmentVariables["SCRCPY_ICON_DIR"] = icons;
            var p = new Process { StartInfo = psi };
            DataReceivedEventHandler collect = (s, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
            p.OutputDataReceived += collect;
            p.ErrorDataReceived += collect;
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            proc = p;

            // scrcpy exits within a few seconds when it cannot connect; wait for its window instead.
            for (int i = 0; i < 30; i++)
            {
                Thread.Sleep(300);
                if (p.HasExited)
                {
                    p.WaitForExit(); // flush the async readers
                    string err;
                    lock (log)
                    {
                        TryWriteLog(log);
                        err = log.LastOrDefault(l => l.Contains("ERROR")) ?? "";
                    }
                    status(("Could not open the screen. " + err).Trim());
                    return false;
                }
                p.Refresh();
                if (p.MainWindowTitle == title)
                {
                    status("Connected over " + how + ". Close the phone window to stop." + note);
                    return true;
                }
            }
            status("Connected; the phone window is opening." + note);
            return true;
        }

        // One "=value" line each, so that an empty answer keeps its place.
        const string NameQuery = "echo =$(settings get global default_device_name); echo =$(getprop ro.product.marketname); " +
            "echo =$(getprop ro.vendor.oplus.market.name); echo =$(getprop ro.product.manufacturer); echo =$(getprop ro.product.model)";

        /// <summary>The user's own title if they set one, else the phone's name from the answers to NameQuery.</summary>
        public static string WindowTitle(string custom, string answers)
        {
            if (custom != "Phone") return custom;
            var v = (answers ?? "").Split('\n')
                .Where(l => l.StartsWith("=", StringComparison.Ordinal))
                .Select(l => new string(l.Substring(1).Where(c => !char.IsControl(c) && c != '"' && c != '\\').ToArray()).Trim())
                .Select(t => t == "null" ? "" : t)
                .ToList();
            while (v.Count < 5) v.Add("");
            var maker = v[3].Length > 0 ? char.ToUpperInvariant(v[3][0]) + v[3].Substring(1) : "";
            var model = v[4].StartsWith(maker, StringComparison.OrdinalIgnoreCase) && maker.Length > 0 ? v[4] : (maker + " " + v[4]).Trim();
            var name = v.Take(3).FirstOrDefault(t => t.Length > 0) ?? model;
            return name.Length > 0 ? name : "Phone";
        }

        /// <summary>A folder holding Daelink's mark under the file names scrcpy looks for, or null.</summary>
        internal static string IconDir()
        {
            try
            {
                var dir = Path.Combine(Path.GetTempPath(), "daelink-icon");
                Directory.CreateDirectory(dir);
                using (var icon = new System.Drawing.Icon(Program.AppIcon, 256, 256))
                using (var mark = icon.ToBitmap())
                {
                    mark.Save(Path.Combine(dir, "scrcpy.png"));
                    mark.Save(Path.Combine(dir, "disconnected.png"));
                }
                return dir;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.InteropServices.ExternalException) { return null; }
        }

        /// <summary>The scrcpy window handle, or zero.</summary>
        public IntPtr Window { get { try { if (!IsOpen) return IntPtr.Zero; proc.Refresh(); return proc.MainWindowHandle; } catch { return IntPtr.Zero; } } }

        public void Stop()
        {
            if (!IsOpen) return;
            try { proc.Kill(); proc.WaitForExit(3000); } catch { }
        }

        static void TryWriteLog(List<string> lines)
        {
            try { File.WriteAllLines(LogPath, lines); } catch { }
        }

        /// <summary>
        /// Window size for the phone's real-world size: phone pixels / phone DPI = mm, times the monitor's
        /// pixels per mm (monitor size from EDID). Worked out on every open, because a Remote Desktop session
        /// changes the screen under us. Empty if either side is unknown; the window stays resizable.
        /// </summary>
        string[] LifeSizeArgs(string serial)
        {
            try
            {
                double cmW = 0, cmH = 0;
                using (var q = new ManagementObjectSearcher(@"root\wmi",
                    "SELECT MaxHorizontalImageSize, MaxVerticalImageSize FROM WmiMonitorBasicDisplayParams"))
                    foreach (ManagementObject m in q.Get())
                    {
                        cmW = Convert.ToDouble(m["MaxHorizontalImageSize"]);
                        cmH = Convert.ToDouble(m["MaxVerticalImageSize"]);
                        break;
                    }
                if (cmW <= 0 || cmH <= 0) return new string[0];
                var scr = Screen.PrimaryScreen.Bounds;

                var size = Regex.Match(Adb.Shell(serial, "wm size"), @"(\d+)x(\d+)");
                var dpi = Regex.Match(Adb.Run("-s", serial, "shell", "dumpsys", "display"), @"([\d.]+) x ([\d.]+) dpi");
                if (!size.Success || !dpi.Success) return new string[0];
                double w = int.Parse(size.Groups[1].Value), h = int.Parse(size.Groups[2].Value);
                double dx = double.Parse(dpi.Groups[1].Value, CultureInfo.InvariantCulture);
                double dy = double.Parse(dpi.Groups[2].Value, CultureInfo.InvariantCulture);
                var area = Screen.PrimaryScreen.WorkingArea;
                var fit = FitWindow(w / dx * 25.4, h / dy * 25.4, scr.Width / (cmW * 10), scr.Height / (cmH * 10),
                    area.Width - 2 * SystemInformation.FrameBorderSize.Width,
                    area.Height - SystemInformation.CaptionHeight - 2 * SystemInformation.FrameBorderSize.Height);
                if (fit.Width > 100 && fit.Height > 100)
                    return new[] { "--window-width=" + fit.Width, "--window-height=" + fit.Height };
            }
            catch { }
            return new string[0];
        }

        /// <summary>
        /// The phone at life size in pixels, shrunk if needed to fit the space. One scale for both directions:
        /// a screen whose shape differs from the monitor's would otherwise stretch the window and add bars.
        /// </summary>
        public static System.Drawing.Size FitWindow(double mmW, double mmH, double pxPerMmX, double pxPerMmY, int maxW, int maxH)
        {
            var scale = Math.Min(pxPerMmX, pxPerMmY);
            scale = Math.Min(scale, Math.Min(maxW / mmW, maxH / mmH));
            return new System.Drawing.Size((int)Math.Round(mmW * scale), (int)Math.Round(mmH * scale));
        }
    }
}
