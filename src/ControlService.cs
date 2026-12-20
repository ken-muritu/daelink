using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.RegularExpressions;
using System.Threading;

namespace Daelink
{
    /// <summary>
    /// Optional "full control": a Windows service that runs screen sharing as SYSTEM in the session being used (on
    /// the computer's own screen or over Remote Desktop), so the lock screen, admin prompts and elevated windows can be seen and used too. Turned on from the
    /// sharing icon, with one admin prompt. Runs only from Program Files, with its own copy of the sharing key, so
    /// ordinary programs can change neither.
    /// </summary>
    sealed class ControlService : ServiceBase
    {
        public const string Id = "DaelinkControl";
        static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Daelink");
        static string Exe => Path.Combine(Dir, "Daelink.exe");
        static string KeyFile => Path.Combine(Dir, "service.key");
        static readonly Regex KeyRe = new Regex("^[0-9a-f]{32}$");

        readonly ManualResetEvent stopping = new ManualResetEvent(false);
        Thread worker;

        ControlService() { ServiceName = Id; }

        public static void RunService() => Run(new ControlService());

        public static bool Running()
        {
            try { using (var s = new ServiceController(Id)) return s.Status == ServiceControllerStatus.Running; }
            catch (InvalidOperationException) { return false; }   // not installed
        }

        /// <summary>The service keeps its own copy of Daelink, which an app update cannot change without asking.</summary>
        public static bool Outdated()
        {
            try { return Updater.Newer(Updater.Current, Version.Parse(FileVersionInfo.GetVersionInfo(Exe).FileVersion).ToString(3)); }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is FormatException) { return false; }
        }

        public static string Key()
        {
            var key = File.ReadAllText(KeyFile).Trim();
            if (!KeyRe.IsMatch(key)) throw new InvalidOperationException("bad service key");
            return key;
        }

        protected override void OnStart(string[] args)
        {
            worker = new Thread(Watch) { IsBackground = true };
            worker.Start();
        }

        protected override void OnStop()
        {
            stopping.Set();
            worker?.Join(8000);
        }

        /// <summary>Keeps one sharing process in the session being used (it changes on sign-out, user switch and Remote Desktop).</summary>
        void Watch()
        {
            Process helper = null;
            uint session = 0;
            try
            {
                while (!stopping.WaitOne(1000))
                {
                    var now = SessionInUse();
                    if (helper != null && (helper.HasExited || now != session)) { End(helper); helper = null; }
                    if (helper == null && now != 0xFFFFFFFF)
                    {
                        session = now;
                        try { helper = StartIn(now); }
                        catch (System.ComponentModel.Win32Exception ex)
                        {
                            EventLog.WriteEntry("Could not start screen sharing: " + ex.Message, EventLogEntryType.Warning);
                            if (stopping.WaitOne(10000)) return;
                        }
                        catch (ArgumentException) { }   // it ended at once: try again
                    }
                }
            }
            finally { if (helper != null) End(helper); }
        }

        /// <summary>The computer's own screen, unless nobody is signed in there and someone is working over Remote Desktop.
        /// When they disconnect, it is the computer's own sign-in screen again.</summary>
        static uint SessionInUse()
        {
            var console = WTSGetActiveConsoleSessionId();
            if (!WTSEnumerateSessions(IntPtr.Zero, 0, 1, out var list, out var count)) return console;
            try
            {
                var size = Marshal.SizeOf(typeof(SessionInfo));
                var active = Enumerable.Range(0, count)
                    .Select(i => (SessionInfo)Marshal.PtrToStructure(list + i * size, typeof(SessionInfo)))
                    .Where(s => s.state == 0 && s.id != 0 && HasUser(s.id)).Select(s => s.id).ToList();
                return active.Count == 0 || active.Contains(console) ? console : active[0];
            }
            finally { WTSFreeMemory(list); }
        }

        static bool HasUser(uint session)
        {
            if (!WTSQuerySessionInformation(IntPtr.Zero, session, 5, out var name, out _)) return false;
            try { return !string.IsNullOrEmpty(Marshal.PtrToStringUni(name)); }
            finally { WTSFreeMemory(name); }
        }

        static void End(Process p)
        {
            try { if (!p.HasExited) { p.Kill(); p.WaitForExit(3000); } }
            catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception) { }
            p.Dispose();
        }

        static Process StartIn(uint session)
        {
            IntPtr mine = IntPtr.Zero, token = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(GetCurrentProcess(), 0xF01FF, out mine)) throw new System.ComponentModel.Win32Exception();
                if (!DuplicateTokenEx(mine, 0x2000000, IntPtr.Zero, 2, 1, out token)) throw new System.ComponentModel.Win32Exception();
                if (!SetTokenInformation(token, 12, ref session, 4)) throw new System.ComponentModel.Win32Exception();
                var si = new StartupInfo { desktop = @"winsta0\default" };
                si.cb = Marshal.SizeOf(si);
                var line = new System.Text.StringBuilder("\"" + Exe + "\" --share-system " + Process.GetCurrentProcess().Id);
                if (!CreateProcessAsUser(token, Exe, line, IntPtr.Zero, IntPtr.Zero, false, 0x08000000, IntPtr.Zero, Dir, ref si, out var pi))
                    throw new System.ComponentModel.Win32Exception();
                CloseHandle(pi.thread);
                try { return Process.GetProcessById(pi.pid); }
                finally { CloseHandle(pi.process); }
            }
            finally
            {
                if (token != IntPtr.Zero) CloseHandle(token);
                if (mine != IntPtr.Zero) CloseHandle(mine);
            }
        }

        // ---- turning it on and off ----

        /// <summary>Asks for admin, then installs or removes the service. False when declined or failed.</summary>
        public static bool Ask(bool install)
        {
            var args = install ? "--install-service \"" + ShareScreen.KeyPath + "\"" : "--remove-service";
            try
            {
                using (var p = Process.Start(new ProcessStartInfo(System.Reflection.Assembly.GetExecutingAssembly().Location, args) { UseShellExecute = true, Verb = "runas" }))
                {
                    p.WaitForExit();
                    return p.ExitCode == 0;
                }
            }
            catch (System.ComponentModel.Win32Exception) { return false; }   // the prompt was declined
        }

        /// <summary>Runs elevated. Exit code 0 when the service is running.</summary>
        public static int Install(string keyPath)
        {
            try
            {
                var key = File.ReadAllText(keyPath).Trim();
                if (!KeyRe.IsMatch(key)) return 2;
                Remove();
                Directory.CreateDirectory(Dir);
                var from = AppDomain.CurrentDomain.BaseDirectory;
                foreach (var f in new[] { "Daelink.exe", "QrCodeGenerator.dll" })
                    if (File.Exists(Path.Combine(from, f))) File.Copy(Path.Combine(from, f), Path.Combine(Dir, f), true);
                // Only SYSTEM and administrators may read the key; the rules are in place before it is written.
                var rules = new FileSecurity();
                rules.SetAccessRuleProtection(true, false);
                foreach (var who in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
                    rules.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(who, null), FileSystemRights.FullControl, AccessControlType.Allow));
                File.Delete(KeyFile);
                using (var f = new FileStream(KeyFile, FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, rules))
                using (var w = new StreamWriter(f)) w.Write(key);
                if (Sc("create " + Id + " binPath= \"\\\"" + Exe + "\\\" --service\" start= auto DisplayName= \"Daelink full control\"") != 0) return 3;
                Sc("description " + Id + " \"Lets your own Tailscale devices see and control this computer, including the lock screen and admin prompts.\"");
                Sc("failure " + Id + " reset= 86400 actions= restart/5000/restart/5000/restart/60000");
                using (var s = new ServiceController(Id))
                {
                    s.Start();
                    s.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
                }
                return 0;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException || ex is System.ServiceProcess.TimeoutException)
            {
                return 1;
            }
        }

        /// <summary>Runs elevated.</summary>
        public static int Remove()
        {
            if (!ServiceController.GetServices().Any(s => s.ServiceName == Id)) return 0;
            using (var s = new ServiceController(Id))
            {
                if (s.Status != ServiceControllerStatus.Stopped)
                {
                    s.Stop();
                    s.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
                }
            }
            var code = Sc("delete " + Id);
            File.Delete(KeyFile);
            for (var i = 0; i < 20 && ServiceController.GetServices().Any(s => s.ServiceName == Id); i++) Thread.Sleep(250);
            return code;
        }

        static int Sc(string args)
        {
            using (var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"), args) { UseShellExecute = false, CreateNoWindow = true }))
            {
                p.WaitForExit();
                return p.ExitCode;
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct StartupInfo
        {
            public int cb; public string reserved, desktop, title;
            public int x, y, xSize, ySize, xChars, yChars, fill, flags; public short show, reserved2; public IntPtr reserved3, input, output, error;
        }
        [StructLayout(LayoutKind.Sequential)] struct ProcessInfo { public IntPtr process, thread; public int pid, tid; }

        [StructLayout(LayoutKind.Sequential)] struct SessionInfo { public uint id; public IntPtr station; public int state; }

        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "WTSEnumerateSessionsW")]
        static extern bool WTSEnumerateSessions(IntPtr server, int reserved, int version, out IntPtr list, out int count);
        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "WTSQuerySessionInformationW")]
        static extern bool WTSQuerySessionInformation(IntPtr server, uint session, int what, out IntPtr value, out int bytes);
        [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr memory);
        [DllImport("kernel32.dll")] static extern uint WTSGetActiveConsoleSessionId();
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int level, int type, out IntPtr copy);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool SetTokenInformation(IntPtr token, int what, ref uint value, int size);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CreateProcessAsUser(IntPtr token, string app, System.Text.StringBuilder line, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string dir, ref StartupInfo si, out ProcessInfo pi);
    }
}
