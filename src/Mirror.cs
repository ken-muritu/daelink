using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace Daelink
{
    /// <summary>The phone screen: scrcpy, shown inside a Daelink window.</summary>
    sealed class Mirror
    {
        public static string ScrcpyPath;
        // Light settings so the phone stays cooler.
        static readonly string[] Flags = { "--max-size=1024", "--max-fps=30", "--video-bit-rate=4M" };
        static readonly string LogPath = Path.Combine(Path.GetTempPath(), "daelink-scrcpy.log");

        readonly Settings settings;
        readonly Action<string> status;
        Process proc;
        PhoneWindow window;
        // Made on the UI thread; phone work runs on background threads.
        readonly SynchronizationContext ui = SynchronizationContext.Current;
        string[] lifeSize;

        public string Serial { get; private set; }
        public bool IsOpen { get { try { return proc != null && !proc.HasExited; } catch { return false; } } }

        public Settings Settings => settings;

        public Mirror(Settings settings, Action<string> status) { this.settings = settings; this.status = status; }

        static string How(string serial)
        {
            if (!serial.Contains(":")) return "the cable";
            var ip = serial.Split(':')[0];
            return Net.PhoneIPs(tetherOnly: true).Contains(ip) ? "the cable (USB tether)" : "Wi-Fi (" + ip + ")";
        }

        public bool Start(string serial)
        {
            if (IsOpen) { status("The phone window is already open."); return true; }
            if (!Security.Confirm(serial, settings, status)) return false;
            // Lets the phone app keep Wireless debugging on after a restart, if the user switches that on there.
            // Does nothing when the app is not installed.
            Adb.Run("-s", serial, "shell", "pm", "grant", "tech.daelus.daelink", "android.permission.WRITE_SECURE_SETTINGS");
            var how = How(serial);
            status("Opening the phone screen over " + how + "...");
            Serial = serial;

            var args = new List<string> { "--serial=" + serial };
            args.AddRange(Flags);
            args.Add("--window-title=" + settings.Title);
            // Opens off the visible desktop without a frame, then moves into Daelink's window.
            args.Add("--window-borderless");
            args.Add("--window-x=-30000");
            args.Add("--window-y=0");
            args.AddRange(LifeSizeArgs(serial));
            if (settings.Sound == "phone") args.Add("--no-audio");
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
            var p = new Process { StartInfo = psi };
            DataReceivedEventHandler collect = (s, e) => { if (e.Data != null) lock (log) log.Add(e.Data); };
            p.OutputDataReceived += collect;
            p.ErrorDataReceived += collect;
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            proc = p;

            // scrcpy exits within a few seconds when it cannot connect; wait for its window instead.
            for (int i = 0; i < 100; i++) // up to 30 s: Wi-Fi can be slow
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
                if (p.MainWindowTitle == settings.Title)
                {
                    Wrap(p, p.MainWindowHandle);
                    status("Connected over " + how + ". Close the phone window to stop.");
                    return true;
                }
            }
            try { p.Kill(); } catch (InvalidOperationException) { }
            status("Could not open the screen. The phone window did not appear.");
            return false;
        }

        /// <summary>Puts scrcpy's screen in a Daelink window; closing either one closes both.</summary>
        void Wrap(Process p, IntPtr screen)
        {
            ui.Send(_ =>
            {
                var w = PhoneWindow.Around(screen, settings.Title);
                w.FormClosed += (s, e) => { try { if (!p.HasExited) p.Kill(); } catch (InvalidOperationException) { } };
                p.Exited += (s, e) => ui.Post(x => { if (!w.IsDisposed) w.Close(); }, null);
                p.EnableRaisingEvents = true;
                window = w;
            }, null);
        }

        /// <summary>The phone window's handle, or zero.</summary>
        public IntPtr Window { get { var w = window; return IsOpen && w != null && !w.IsDisposed ? w.Handle : IntPtr.Zero; } }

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
        /// pixels per mm (monitor size from EDID). Empty if either side is unknown; the window stays resizable.
        /// </summary>
        string[] LifeSizeArgs(string serial)
        {
            if (lifeSize != null) return lifeSize;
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
                double pxPerMmX = scr.Width / (cmW * 10), pxPerMmY = scr.Height / (cmH * 10);

                var size = Regex.Match(Adb.Shell(serial, "wm size"), @"(\d+)x(\d+)");
                var dpi = Regex.Match(Adb.Run("-s", serial, "shell", "dumpsys", "display"), @"([\d.]+) x ([\d.]+) dpi");
                if (!size.Success || !dpi.Success) return new string[0];
                double w = int.Parse(size.Groups[1].Value), h = int.Parse(size.Groups[2].Value);
                double dx = double.Parse(dpi.Groups[1].Value, CultureInfo.InvariantCulture);
                double dy = double.Parse(dpi.Groups[2].Value, CultureInfo.InvariantCulture);
                int W = (int)Math.Round(w / dx * 25.4 * pxPerMmX), H = (int)Math.Round(h / dy * 25.4 * pxPerMmY);
                if (W > 100 && H > 100) lifeSize = new[] { "--window-width=" + W, "--window-height=" + H };
            }
            catch { }
            return lifeSize ?? new string[0];
        }
    }
}
