using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Daelink
{
    /// <summary>
    /// "Daelink.exe --share": sends this computer's screen to the phone app or another laptop's Daelink (ScreenViewer)
    /// and accepts its mouse, touches and typing. Several devices can watch at once.
    /// Unlike Remote Desktop it takes nothing over, so this computer's own keyboard and mouse keep working.
    /// Listens only on the Tailscale address, and every connection must give the key in share.key.
    /// Frames: width, height, tile count, then per tile x, y, length and a JPEG (big-endian int32). Only what
    /// changed is sent, and one tile every few seconds when nothing does; count 0 means the screen cannot be read. The viewer answers "A" after each frame and
    /// sends input as short text lines.
    /// </summary>
    static class ShareScreen
    {
        public const int Port = 8766;
        const int Tile = 128;
        const int InFlight = 3;
        const string ConsoleTask = "DaelinkToConsole";
        const string FullText = "Full control: lock screen and admin prompts too (asks once)";
        static NotifyIcon tray;
        static volatile TcpListener listening;
        static bool system;   // running under ControlService: the lock screen and admin prompts work too

        public static string KeyPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Daelink", "share.key");

        static string Key()
        {
            if (File.Exists(KeyPath)) return File.ReadAllText(KeyPath).Trim();
            var b = new byte[16];
            using (var r = RandomNumberGenerator.Create()) r.GetBytes(b);
            var key = BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
            Directory.CreateDirectory(Path.GetDirectoryName(KeyPath));
            File.WriteAllText(KeyPath, key);
            return key;
        }

        public static void Run()
        {
            using (var one = new Mutex(true, @"Local\Daelink.Share", out bool first))
            {
                if (!first) return;
                SetProcessDPIAware();
                var key = Key();
                var menu = new ContextMenuStrip();
                if (SystemInformation.TerminalServerSession)
                    menu.Items.Add("Move this session to the computer's own screen (ends Remote Desktop)", null, (s, e) => ToConsole());
                var fullItem = new ToolStripMenuItem(FullText);
                fullItem.Click += (s, e) =>
                {
                    fullItem.Enabled = false;
                    new Thread(() =>
                    {
                        if (ControlService.Ask(true)) { try { listening?.Stop(); } catch (SocketException) { } }   // the service takes over the port
                    }) { IsBackground = true }.Start();
                };
                menu.Items.Add(fullItem);
                menu.Opening += (s, e) =>
                {
                    var on = ControlService.Running();
                    var old = on && ControlService.Outdated();
                    fullItem.Checked = on && !old;
                    fullItem.Enabled = !on || old;
                    fullItem.Text = old ? "Update full control (asks once)" : FullText;
                };
                menu.Items.Add("Let the phone switch from Remote Desktop by itself (asks once)", null, (s, e) => AllowAutoConsole());
                menu.Items.Add("Stop sharing", null, (s, e) =>
                {
                    if (ControlService.Running() && !ControlService.Ask(false)) return;   // still shared, so keep saying so
                    using (var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                        run?.DeleteValue("DaelinkShare", false);
                    Application.Exit();
                });
                tray = new NotifyIcon { Icon = Program.AppIcon, Text = "Daelink is sharing this screen", ContextMenuStrip = menu, Visible = true };
                new Thread(() => Listen(key)) { IsBackground = true }.Start();
                if (ControlService.Running() && ControlService.Outdated())
                    tray.ShowBalloonTip(15000, "Daelink was updated", "Right-click this icon and choose Update full control to finish.", ToolTipIcon.Info);
                Application.Run();
                tray.Visible = false;
                GC.KeepAlive(one);
            }
        }

        /// <summary>The sharing process ControlService starts. It has no icon; the user's own "--share" shows one.</summary>
        public static void RunAsSystem(string servicePid)
        {
            using (var me = WindowsIdentity.GetCurrent()) if (!me.IsSystem) return;
            Process service;
            try { service = Process.GetProcessById(int.Parse(servicePid)); }
            catch (Exception ex) when (ex is ArgumentException || ex is FormatException) { return; }
            system = true;
            SetProcessDPIAware();
            var key = ControlService.Key();
            new Thread(() => Listen(key)) { IsBackground = true }.Start();
            service.WaitForExit();   // never outlive the service
        }

        [ThreadStatic] static IntPtr desktop;
        [ThreadStatic] static string desktopName;

        /// <summary>Moves this thread to the desktop now on the screen (the normal one, or Windows' own for the lock
        /// screen and admin prompts). Only SYSTEM may do this.</summary>
        static void FollowDesktop()
        {
            if (!system) return;
            var now = OpenInputDesktop(0, false, 0x10000000);
            if (now == IntPtr.Zero) return;
            var name = new StringBuilder(128);
            if (!GetUserObjectInformation(now, 2, name, name.Capacity * 2, out _) || name.ToString() == desktopName || !SetThreadDesktop(now))
            {
                CloseDesktop(now);
                return;
            }
            if (desktop != IntPtr.Zero) CloseDesktop(desktop);
            desktop = now;
            desktopName = name.ToString();
        }

        public static void SharpPixels() => SetProcessDPIAware();

        const string FirewallRule = "Daelink screen from Tailscale only";

        /// <summary>Lets Tailscale devices (and nothing else) reach the sharing port. Asks for admin once; false when declined.</summary>
        public static bool AllowThroughFirewall()
        {
            var netsh = Path.Combine(Environment.SystemDirectory, "netsh.exe");
            using (var p = Process.Start(new ProcessStartInfo(netsh, "advfirewall firewall show rule name=\"" + FirewallRule + "\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true }))
            {
                p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                if (p.ExitCode == 0) return true;
            }
            try
            {
                var add = "advfirewall firewall add rule name=\"" + FirewallRule + "\" dir=in action=allow protocol=TCP localport=" + Port + " remoteip=100.64.0.0/10 profile=any";
                using (var p = Process.Start(new ProcessStartInfo(netsh, add) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden }))
                {
                    p.WaitForExit();
                    return p.ExitCode == 0;
                }
            }
            catch (System.ComponentModel.Win32Exception) { return false; }   // the prompt was declined
        }

        static void ToConsole()
        {
            try
            {
                var tscon = Path.Combine(Environment.SystemDirectory, "tscon.exe");
                Process.Start(new ProcessStartInfo(tscon, Process.GetCurrentProcess().SessionId + " /dest:console") { UseShellExecute = true, Verb = "runas" });
            }
            catch (Exception ex) { MessageBox.Show("Could not move the session: " + ex.Message, "Daelink"); }
        }

        /// <summary>A scheduled task with admin rights, so later switches need no prompt.</summary>
        static void AllowAutoConsole()
        {
            var sys = Environment.SystemDirectory;
            var run = sys + @"\WindowsPowerShell\v1.0\powershell.exe -NoProfile -WindowStyle Hidden -Command """ + sys + @"\tscon.exe (Get-Process -Id $PID).SessionId /dest:console""";
            var args = "/Create /F /TN " + ConsoleTask + " /SC ONCE /ST 00:00 /RL HIGHEST /IT /TR \"" + run.Replace("\"", "\\\"") + "\"";
            try { Process.Start(new ProcessStartInfo(Path.Combine(sys, "schtasks.exe"), args) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden }); }
            catch (System.ComponentModel.Win32Exception) { }   // the prompt was declined
        }

        /// <summary>In a Remote Desktop (or disconnected) session the screen cannot be shared, so move it first.</summary>
        static void MoveToConsoleIfRemote()
        {
            if (Process.GetCurrentProcess().SessionId == WTSGetActiveConsoleSessionId()) return;
            var exe = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
            Process.Start(new ProcessStartInfo(exe, "/Run /TN " + ConsoleTask) { UseShellExecute = false, CreateNoWindow = true })?.Dispose();
        }

        static IPAddress TailscaleAddress() =>
            NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .FirstOrDefault(a =>
                {
                    var b = a.GetAddressBytes();
                    return b.Length == 4 && b[0] == 100 && (b[1] & 0xC0) == 0x40;
                });

        static void Listen(string key)
        {
            while (true)
            {
                TcpListener listener = null;
                try
                {
                    var ip = TailscaleAddress();
                    if (ip == null || (!system && ControlService.Running())) { Thread.Sleep(5000); continue; }
                    listener = new TcpListener(ip, Port);
                    listener.Start();
                    listening = listener;
                    while (true)
                    {
                        var client = listener.AcceptTcpClient();
                        new Thread(() => Serve(client, key)) { IsBackground = true }.Start();
                    }
                }
                catch (SocketException) { Thread.Sleep(5000); }
                finally { listener?.Stop(); }
            }
        }

        static string ReadLine(Stream s)
        {
            var sb = new StringBuilder();
            int c;
            while ((c = s.ReadByte()) >= 0 && c != '\n' && sb.Length < 100) sb.Append((char)c);
            return c < 0 ? null : sb.ToString();
        }

        static void Serve(TcpClient client, string key)
        {
            var held = new System.Collections.Generic.HashSet<int>();
            var buttons = new System.Collections.Generic.HashSet<int>();
            var ack = new SemaphoreSlim(InFlight);   // not disposed: the sender thread may still be waiting on it
            using (client)
            {
                try
                {
                    client.NoDelay = true;
                    var s = client.GetStream();
                    s.ReadTimeout = 10000;
                    var hello = ReadLine(s);
                    if (hello != "DL2 " + key && hello != "DLK " + key) return;
                    // Programs on this computer must not be able to press Yes on its admin prompts.
                    if (system && ((IPEndPoint)client.Client.RemoteEndPoint).Address.Equals(((IPEndPoint)client.Client.LocalEndPoint).Address)) return;
                    if (hello.StartsWith("DLK")) { InputReceiver.Serve(s, FollowDesktop); return; }   // keyboard and mouse only
                    if (!system) MoveToConsoleIfRemote();
                    s.ReadTimeout = 20000;   // a viewer answers every frame, and one is sent at least every 5 seconds
                    s.WriteTimeout = 15000;
                    var frames = new Thread(() => SendFrames(client, s, ack)) { IsBackground = true };
                    frames.Start();
                    string line;
                    var reader = new BufferedStream(s);
                    while ((line = ReadLine(reader)) != null)
                    {
                        var p = line.Split(' ');
                        if (p[0] == "A") { if (ack.CurrentCount < InFlight) ack.Release(); continue; }
                        int a = 0, b = 0;
                        if (p.Length > 1 && !int.TryParse(p[1], out a)) continue;
                        if (p.Length > 2 && !int.TryParse(p[2], out b)) continue;
                        FollowDesktop();
                        switch (p[0])
                        {
                            case "M": Mouse(0x8001, a, b, 0); break;                    // move, absolute
                            case "D": buttons.Add(a); InputReceiver.Button(a, false); break;
                            case "U": buttons.Remove(a); InputReceiver.Button(a, true); break;
                            case "S": Mouse(0x800, 0, 0, Math.Max(-1200, Math.Min(1200, a))); break;
                            case "K": Keyboard(a, 0, false); Keyboard(a, 0, true); break;
                            case "H": if (b == 1) held.Add(a); else held.Remove(a); Keyboard(a, 0, b != 1); break;
                            case "T": Keyboard(0, a, false); Keyboard(0, a, true); break;
                        }
                    }
                }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
                finally
                {
                    // Never leave a button or key stuck down when the phone drops.
                    FollowDesktop();
                    foreach (var k in held) Keyboard(k, 0, true);
                    foreach (var btn in buttons) InputReceiver.Button(btn, true);
                    client.Close();
                    if (ack.CurrentCount < InFlight) ack.Release();
                }
            }
        }

        static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(5);

        static void SendFrames(TcpClient client, Stream s, SemaphoreSlim ack)
        {
            var jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            var before = IntPtr.Zero;   // what this viewer has been sent
            var size = Size.Empty;
            long seen = -1;
            var quiet = Stopwatch.StartNew();
            ScreenGrabber.Enter(FollowDesktop);
            try
            {
                while (client.Connected)
                {
                    if (!ack.Wait(500)) continue;
                    MemoryStream frame = null;
                    while (frame == null)
                    {
                        if (!client.Connected) return;
                        lock (ScreenGrabber.Gate)
                        {
                            if (ScreenGrabber.Version == seen) Monitor.Wait(ScreenGrabber.Gate, 500);
                            // Something is sent every few seconds even when nothing changes, so a viewer can tell a still
                            // screen from a dead connection.
                            var beat = quiet.Elapsed > Heartbeat;
                            if (ScreenGrabber.Version == seen && !beat) continue;
                            if (ScreenGrabber.Now == ScreenGrabber.State.Starting) continue;
                            seen = ScreenGrabber.Version;
                            if (ScreenGrabber.Now == ScreenGrabber.State.Unreadable)
                            {
                                size = Size.Empty;   // send everything once it can be read again
                                frame = Frame(new Size(1, 1), new List<Rectangle>(), null);
                                continue;
                            }
                            var now = ScreenGrabber.Picture;
                            var full = size != ScreenGrabber.Size;
                            if (full)
                            {
                                size = ScreenGrabber.Size;
                                if (before != IntPtr.Zero) Marshal.FreeHGlobal(before);
                                before = Marshal.AllocHGlobal((IntPtr)((long)size.Width * size.Height * 4));
                            }
                            var old = new BitmapData { Scan0 = before, Width = size.Width, Height = size.Height, Stride = size.Width * 4 };
                            var changed = Changed(now, old, size, full);
                            if (changed.Count == 0)
                            {
                                if (!beat) continue;
                                changed.Add(new Rectangle(0, 0, Math.Min(Tile, size.Width), Math.Min(Tile, size.Height)));
                            }
                            var jpegs = new byte[changed.Count][];
                            Parallel.For(0, changed.Count, i =>
                            {
                                var r = changed[i];
                                jpegs[i] = Encode(now, r, jpeg);
                                for (var y = r.Y; y < r.Bottom; y++)
                                    memcpy(old.Scan0 + y * old.Stride + r.X * 4, now.Scan0 + y * now.Stride + r.X * 4, (IntPtr)(r.Width * 4));
                            });
                            frame = Frame(size, changed, jpegs);
                        }
                    }
                    s.Write(frame.GetBuffer(), 0, (int)frame.Length);
                    quiet.Restart();
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                ScreenGrabber.Leave();
                if (before != IntPtr.Zero) Marshal.FreeHGlobal(before);
            }
        }

        /// <summary>The changed tiles, neighbours joined into rectangles no taller than two tiles.</summary>
        static List<Rectangle> Changed(BitmapData now, BitmapData before, Size size, bool full)
        {
            var found = new List<Rectangle>();
            for (var y = 0; y < size.Height; y += Tile)
            {
                var h = Math.Min(Tile, size.Height - y);
                var run = Rectangle.Empty;
                for (var x = 0; x < size.Width; x += Tile)
                {
                    var w = Math.Min(Tile, size.Width - x);
                    var differs = full;
                    for (var row = y; !differs && row < y + h; row++)
                        differs = memcmp(now.Scan0 + row * now.Stride + x * 4, before.Scan0 + row * before.Stride + x * 4, (IntPtr)(w * 4)) != 0;
                    if (differs) run = run.IsEmpty ? new Rectangle(x, y, w, h) : new Rectangle(run.X, y, run.Width + w, h);
                    if (!run.IsEmpty && (!differs || x + w == size.Width)) { Add(found, run); run = Rectangle.Empty; }
                }
            }
            return found;
        }

        static void Add(List<Rectangle> found, Rectangle r)
        {
            var i = found.FindIndex(f => f.X == r.X && f.Width == r.Width && f.Bottom == r.Y && f.Height + r.Height <= Tile * 2);
            if (i < 0) found.Add(r);
            else found[i] = new Rectangle(r.X, found[i].Y, r.Width, found[i].Height + r.Height);
        }

        static byte[] Encode(BitmapData from, Rectangle r, ImageCodecInfo codec)
        {
            using (var quality = new EncoderParameters(1) { Param = { [0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 60L) } })
            using (var part = new Bitmap(r.Width, r.Height, from.Stride, PixelFormat.Format32bppRgb, from.Scan0 + r.Y * from.Stride + r.X * 4))
            using (var m = new MemoryStream())
            {
                part.Save(m, codec, quality);
                return m.ToArray();
            }
        }

        static MemoryStream Frame(Size size, List<Rectangle> tiles, byte[][] jpegs)
        {
            var m = new MemoryStream();
            void Int(int v) { var b = BitConverter.GetBytes(IPAddress.HostToNetworkOrder(v)); m.Write(b, 0, 4); }
            Int(size.Width); Int(size.Height); Int(tiles.Count);
            for (var i = 0; i < tiles.Count; i++)
            {
                Int(tiles[i].X); Int(tiles[i].Y); Int(jpegs[i].Length);
                m.Write(jpegs[i], 0, jpegs[i].Length);
            }
            return m;
        }

        public static void SendMouse(uint flags, int x, int y, int data) => Mouse(flags, x, y, data);

        /// <summary>One key with its scan code, as games and remote programs expect. flags: 1 extended, 2 up, 4 character.</summary>
        public static void SendKey(int vk, int scan, int flags)
        {
            var i = new Input { type = 1 };
            i.u.key = new KeyInput { vk = (ushort)vk, scan = (ushort)scan, flags = (uint)flags };
            SendInput(1, new[] { i }, Marshal.SizeOf(typeof(Input)));
        }

        static void Mouse(uint flags, int x, int y, int data)
        {
            var i = new Input { type = 0 };
            i.u.mouse = new MouseInput { dx = x, dy = y, data = data, flags = flags };
            SendInput(1, new[] { i }, Marshal.SizeOf(typeof(Input)));
        }

        static void Keyboard(int vk, int unicode, bool up)
        {
            var i = new Input { type = 1 };
            // Arrows and their neighbours must be marked as such, or Windows takes them for number pad keys and Shift+arrow
            // stops selecting.
            var extended = vk >= 0x21 && vk <= 0x28 || vk == 0x2C || vk == 0x2D || vk == 0x2E || vk == 0x5B || vk == 0x5C || vk == 0x5D || vk == 0x6F || vk == 0x90 || vk == 0xA3 || vk == 0xA5;
            var scan = vk == 0 ? unicode : (int)MapVirtualKey((uint)vk, 0);
            i.u.key = new KeyInput { vk = (ushort)vk, scan = (ushort)scan, flags = (up ? 2u : 0u) | (vk == 0 ? 4u : 0u) | (extended ? 1u : 0u) };
            SendInput(1, new[] { i }, Marshal.SizeOf(typeof(Input)));
        }

        [StructLayout(LayoutKind.Sequential)] struct MouseInput { public int dx, dy, data; public uint flags, time; public IntPtr extra; }
        [StructLayout(LayoutKind.Sequential)] struct KeyInput { public ushort vk, scan; public uint flags, time; public IntPtr extra; }
        [StructLayout(LayoutKind.Explicit)] struct InputUnion { [FieldOffset(0)] public MouseInput mouse; [FieldOffset(0)] public KeyInput key; }
        [StructLayout(LayoutKind.Sequential)] struct Input { public uint type; public InputUnion u; }

        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
        [DllImport("user32.dll", SetLastError = true)] static extern bool SetThreadDesktop(IntPtr desktop);
        [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr desktop);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetUserObjectInformation(IntPtr handle, int what, StringBuilder text, int bytes, out int needed);
        [DllImport("user32.dll")] static extern uint SendInput(uint n, Input[] inputs, int size);
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint kind);
        [DllImport("kernel32.dll")] static extern int WTSGetActiveConsoleSessionId();
        [DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl)] static extern int memcmp(IntPtr a, IntPtr b, IntPtr count);
        [DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl)] static extern IntPtr memcpy(IntPtr to, IntPtr from, IntPtr count);
    }
}
