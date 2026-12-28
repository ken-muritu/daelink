using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Management;
using System.Threading;
using System.Windows.Forms;

namespace Daelink
{
    static class Program
    {
        public static Icon AppIcon;

        [STAThread]
        static void Main(string[] argv)
        {
            // Full control (ControlService). No windows in any of these.
            if (argv.Length == 1 && argv[0] == "--service") { ControlService.RunService(); return; }
            if (argv.Length == 2 && argv[0] == "--share-system") { ShareScreen.RunAsSystem(argv[1]); return; }
            if (argv.Length == 2 && argv[0] == "--install-service") { Environment.ExitCode = ControlService.Install(argv[1]); return; }
            if (argv.Length == 1 && argv[0] == "--remove-service") { Environment.ExitCode = ControlService.Remove(); return; }

            if (argv.Contains("--share"))
            {
                Application.EnableVisualStyles();
                using (var s = typeof(Program).Assembly.GetManifestResourceStream("daelink.ico"))
                    AppIcon = new Icon(s);
                ShareScreen.Run();
                return;
            }

            // --phone <name>: just that other phone's window, for a shortcut.
            var other = Array.IndexOf(argv, "--phone");
            if (other >= 0 && other + 1 < argv.Length)
            {
                using (var s = typeof(Program).Assembly.GetManifestResourceStream("daelink.ico"))
                    AppIcon = new Icon(s);
                Application.EnableVisualStyles();
                var exe = FindScrcpy();
                var wanted = OtherPhones.Load().Find(p => string.Equals(p.Name, argv[other + 1], StringComparison.OrdinalIgnoreCase));
                if (exe == null || wanted == null)
                {
                    MessageBox.Show(exe == null ? "scrcpy.exe was not found next to Daelink.exe."
                        : "No saved phone is called " + argv[other + 1] + ".", "Daelink");
                    return;
                }
                Mirror.ScrcpyPath = exe;
                Adb.Path = Path.Combine(Path.GetDirectoryName(exe), "adb.exe");
                var last = "";
                if (OtherPhones.Open(wanted, Settings.Load().Sound, m => last = m) == null) MessageBox.Show(last, "Daelink");
                return;
            }

            var view = Array.IndexOf(argv, "--view");
            if (view >= 0 && view + 1 < argv.Length)
            {
                ShareScreen.SharpPixels();
                Application.EnableVisualStyles();
                using (var s = typeof(Program).Assembly.GetManifestResourceStream("daelink.ico"))
                    AppIcon = new Icon(s);
                ScreenViewer.Run(argv[view + 1]);
                return;
            }

            var keys = Array.IndexOf(argv, "--keys");
            if (keys >= 0 && keys + 1 < argv.Length)
            {
                ShareScreen.SharpPixels();
                Application.EnableVisualStyles();
                using (var s = typeof(Program).Assembly.GetManifestResourceStream("daelink.ico"))
                    AppIcon = new Icon(s);
                KeyShare.Run(argv[keys + 1]);
                return;
            }

            // One Daelink at a time; a second launch brings the first one forward and connects.
            using (var mutex = new Mutex(true, @"Local\Daelink", out bool first))
            using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Daelink.Show"))
            {
                if (!first && (SameVersionRuns() || !ReplaceOlder() || !Take(mutex))) { show.Set(); return; }
                var running = new EventWaitHandle(false, EventResetMode.ManualReset, VersionMark);

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (var s = typeof(Program).Assembly.GetManifestResourceStream("daelink.ico"))
                    AppIcon = new Icon(s);

                var scrcpy = FindScrcpy();
                if (scrcpy == null)
                {
                    MessageBox.Show("scrcpy.exe was not found next to Daelink.exe. Keep the scrcpy folder from the " +
                                    "Daelink zip beside the app.", "Daelink", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                Mirror.ScrcpyPath = scrcpy;
                Adb.Path = Path.Combine(Path.GetDirectoryName(scrcpy), "adb.exe");

                var form = new MainForm();
                _ = form.Handle; // so the show signal can reach the form before it is first shown
                new Thread(() =>
                {
                    while (show.WaitOne())
                        try { form.BeginInvoke(new Action(() => form.ShowPanel(true))); } catch { return; }
                }) { IsBackground = true }.Start();

                if (!argv.Contains("--tray")) form.Show();
                Application.Run();
                GC.KeepAlive(mutex);
                GC.KeepAlive(running);
            }
        }

        // Held by the running Daelink. Its file may have been replaced since it started, so the file cannot tell.
        static string VersionMark => @"Local\Daelink.Version." + Updater.Current;

        static bool SameVersionRuns()
        {
            if (!EventWaitHandle.TryOpenExisting(VersionMark, out var mark)) return false;
            mark.Dispose();
            return true;
        }

        static bool Take(Mutex mutex)
        {
            try { return mutex.WaitOne(5000); }
            catch (AbandonedMutexException) { return true; }   // the older one was ended while it held it
        }

        /// <summary>When the Daelink already running is an older version, offers to close it. True when it was closed.</summary>
        static bool ReplaceOlder()
        {
            try
            {
                var session = Process.GetCurrentProcess().SessionId;
                using (var q = new ManagementObjectSearcher("SELECT ProcessId, ExecutablePath, CommandLine FROM Win32_Process WHERE Name='Daelink.exe' AND SessionId=" + session))
                    foreach (ManagementObject p in q.Get())
                    {
                        var path = p["ExecutablePath"] as string;
                        var line = p["CommandLine"] as string ?? "";
                        var id = (int)(uint)p["ProcessId"];
                        if (path == null || id == Process.GetCurrentProcess().Id || line.Contains("--") && !line.Contains("--tray")) continue;
                        var version = FileVersionInfo.GetVersionInfo(path).FileVersion;
                        if (!Version.TryParse(version, out var theirs) || theirs > typeof(Program).Assembly.GetName().Version) continue;
                        if (MessageBox.Show("An older Daelink is still open. Close it and open " + Updater.Current + "?", "Daelink",
                                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return false;
                        using (var old = Process.GetProcessById(id)) { old.Kill(); return old.WaitForExit(5000); }
                    }
            }
            catch (Exception ex) when (ex is ManagementException || ex is ArgumentException || ex is InvalidOperationException || ex is IOException || ex is System.ComponentModel.Win32Exception) { }
            return false;
        }

        /// <summary>scrcpy.exe beside the app or one folder down (the release zip ships scrcpy-win64-vX/).</summary>
        static string FindScrcpy()
        {
            var dir = AppDomain.CurrentDomain.BaseDirectory;
            var here = Path.Combine(dir, "scrcpy.exe");
            if (File.Exists(here)) return here;
            return Directory.GetDirectories(dir)
                .Select(d => Path.Combine(d, "scrcpy.exe"))
                .Where(File.Exists)
                .OrderByDescending(p => p)
                .FirstOrDefault();
        }
    }
}
