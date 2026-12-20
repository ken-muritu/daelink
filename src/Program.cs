using System;
using System.Drawing;
using System.IO;
using System.Linq;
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
                if (!first) { show.Set(); return; }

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
            }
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
