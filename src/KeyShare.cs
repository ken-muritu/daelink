using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Daelink
{
    /// <summary>
    /// "Daelink.exe --keys NAME": this laptop's keyboard and mouse work on another laptop, with no picture in between.
    /// Push the pointer against the chosen screen edge, or press Ctrl+Alt+K, to go there; the same to come back.
    /// Connects to ShareScreen's port with "DLK key" (see InputReceiver for the lines sent).
    /// Control always comes back here when the link goes quiet, this laptop locks or an admin prompt opens.
    /// </summary>
    sealed class KeyShare : ApplicationContext
    {
        static readonly string[] Sides = { "left", "right", "top", "bottom" };
        const int Vk_K = 0x4B;

        readonly string name, host;
        readonly int port;
        readonly Func<string> fetchKey;
        readonly NotifyIcon tray;
        readonly Control ui = new Control();
        readonly Form sign;
        readonly ManualResetEvent closing = new ManualResetEvent(false);
        int side;

        // Shared between the hook, link and sender threads.
        readonly object sync = new object();
        readonly List<string> queue = new List<string>();
        int moveX, moveY;          // movement not sent yet
        bool moving;
        Stream link;
        bool away;                 // keyboard and mouse are on the other laptop
        volatile bool watched;     // the other laptop is controlling this one right now (Screen or Keyboard there)
        int pushes;
        readonly HashSet<int> keysHere = new HashSet<int>(), keysThere = new HashSet<int>();
        readonly HashSet<int> buttonsHere = new HashSet<int>(), buttonsThere = new HashSet<int>();

        HookProc mouseProc, keyProc;   // kept so they are not collected while Windows calls them
        IntPtr mouseHook, keyHook;

        public static void Run(string name)
        {
            var item = Laptops.Load().Find(x => x.Name == name);
            if (item == null) { MessageBox.Show("No saved laptop is called " + name + ".", "Daelink"); return; }
            using (var one = new Mutex(true, @"Local\Daelink.Keys", out bool first))
            {
                if (!first) { MessageBox.Show("Keyboard and mouse sharing is already on. Its icon is by the clock.", "Daelink"); return; }
                Application.Run(new KeyShare(item.Name, item.Host, ShareScreen.Port, () => Laptops.ShareKey(item), LoadSide(), true));
                GC.KeepAlive(one);
            }
        }

        public KeyShare(string name, string host, int port, Func<string> fetchKey, int side, bool hooks)
        {
            this.name = name; this.host = host; this.port = port; this.fetchKey = fetchKey; this.side = side;
            ui.CreateControl();
            _ = ui.Handle;
            sign = new Form
            {
                FormBorderStyle = FormBorderStyle.None, TopMost = true, ShowInTaskbar = false, StartPosition = FormStartPosition.CenterScreen,
                ClientSize = new Size(460, 90), BackColor = Color.FromArgb(0x0D, 0x14, 0x24), Text = "Daelink",
            };
            sign.Controls.Add(new Label
            {
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Color.White, Font = new Font("Segoe UI", 11f),
                Text = "Your keyboard and mouse are on " + name + ".\nPress Ctrl+Alt+K to bring them back.",
            });
            _ = sign.Handle;

            var menu = new ContextMenuStrip();
            menu.Items.Add("Switch now (Ctrl+Alt+K)", null, (s, e) => { if (!GoThere(0.5)) Tell("Not connected to " + name + " yet."); });
            var where = new ToolStripMenuItem(name + " is on the...");
            for (var i = 0; i < 4; i++)
            {
                var n = i;
                where.DropDownItems.Add(new ToolStripMenuItem(Sides[i], null, (s, e) => { this.side = n; SaveSide(n); }));
            }
            where.DropDownOpening += (s, e) => { for (var i = 0; i < 4; i++) ((ToolStripMenuItem)where.DropDownItems[i]).Checked = i == this.side; };
            menu.Items.Add(where);
            var start = new ToolStripMenuItem("Start with Windows") { Checked = StartsWithWindows() };
            start.Click += (s, e) => { SetStartWithWindows(!start.Checked); start.Checked = StartsWithWindows(); };
            menu.Items.Add(start);
            menu.Items.Add("Stop sharing the keyboard and mouse", null, (s, e) => { SetStartWithWindows(false); ExitThread(); });
            tray = new NotifyIcon { Icon = Program.AppIcon, ContextMenuStrip = menu, Visible = hooks };
            Title("connecting to " + name);

            new Thread(Connect) { IsBackground = true }.Start();
            new Thread(Sender) { IsBackground = true }.Start();
            if (hooks)
            {
                var t = new Thread(Hooks) { IsBackground = true, Priority = ThreadPriority.Highest };
                t.Start();
                Microsoft.Win32.SystemEvents.SessionSwitch += (s, e) => ComeBack(null);
            }
        }

        protected override void ExitThreadCore()
        {
            ComeBack(null);
            closing.Set();
            lock (sync) { Monitor.PulseAll(sync); try { link?.Close(); } catch (IOException) { } }
            tray.Visible = false;
            base.ExitThreadCore();
        }

        // ---- switching ----

        /// <summary>along: how far down (or across) the edge the pointer is, 0 to 1.</summary>
        bool GoThere(double along)
        {
            lock (sync)
            {
                if (away) return true;
                if (link == null) return false;
                away = true;
                pushes = 0;
                Queue("G " + side + " " + (int)(Math.Max(0, Math.Min(1, along)) * 65535));
            }
            OnUi(() =>
            {
                // This window also takes the keyboard from a window running as administrator, which hooks cannot hear.
                sign.Show();
                sign.Activate();
                SetForegroundWindow(sign.Handle);
                var b = SystemInformation.VirtualScreen;
                SetCursorPos(b.X + b.Width / 2, b.Y + b.Height / 2);   // room to move in every direction
            });
            return true;
        }

        /// <summary>along: where on the edge to put the pointer, or null to leave it.</summary>
        void ComeBack(double? along)
        {
            lock (sync)
            {
                if (!away) return;
                away = false;
                pushes = 0;
                moving = false; moveX = moveY = 0;
                foreach (var k in keysThere) Queue("J " + k + " 0 2");
                foreach (var b in buttonsThere) Queue("U " + b);
                Queue("L");
                // keysThere stays as it is: their releases must not reach this laptop, which never saw them pressed.
            }
            OnUi(() =>
            {
                sign.Hide();
                if (along == null) return;
                var b = SystemInformation.VirtualScreen;
                int x = b.X + (int)(along.Value * (b.Width - 1)), y = b.Y + (int)(along.Value * (b.Height - 1));
                const int In = 12;   // clear of the edge, so it does not go straight back
                SetCursorPos(side == 0 ? b.Left + In : side == 1 ? b.Right - 1 - In : x, side == 2 ? b.Top + In : side == 3 ? b.Bottom - 1 - In : y);
            });
        }

        void OnUi(Action fn) { try { ui.BeginInvoke(fn); } catch (InvalidOperationException) { } }
        void Title(string text) => OnUi(() => { var t = "Daelink keyboard: " + text; tray.Text = t.Length > 63 ? t.Substring(0, 63) : t; });
        void Tell(string text) => OnUi(() => tray.ShowBalloonTip(4000, "Daelink", text, ToolTipIcon.Info));

        // ---- link ----

        void Connect()
        {
            string key = null;
            var told = "";
            while (!closing.WaitOne(0))
            {
                var ok = false;
                var problem = name + " is not answering. Is screen sharing on there?";
                try
                {
                    if (key == null) key = fetchKey();
                    using (var c = new TcpClient { NoDelay = true })
                    {
                        var wait = c.BeginConnect(host, port, null, null);
                        if (!wait.AsyncWaitHandle.WaitOne(6000)) throw new IOException("no answer");
                        c.EndConnect(wait);
                        var s = c.GetStream();
                        s.ReadTimeout = 4000;    // the other side speaks every second
                        s.WriteTimeout = 4000;
                        var hello = Encoding.ASCII.GetBytes("DLK " + key + "\n");
                        s.Write(hello, 0, hello.Length);
                        var reader = new BufferedStream(s);
                        var them = ((IPEndPoint)c.Client.RemoteEndPoint).Address;
                        string line;
                        while ((line = InputReceiver.ReadLine(reader)) != null)
                        {
                            if (ok && line == "B") watched = ControlledBy(them);   // once a second
                            if (!ok)
                            {
                                if (line != "OK") break;
                                ok = true;
                                watched = ControlledBy(them);
                                lock (sync) { queue.Clear(); link = s; }
                                Title("ready for " + name);
                                if (told != "on") { told = "on"; Tell("Ready. Push the pointer against the " + Sides[side] + " edge, or press Ctrl+Alt+K, to use " + name + "."); }
                            }
                            else if (line.StartsWith("E ") && int.TryParse(line.Substring(2), out var along)) ComeBack(along / 65535.0);
                        }
                        if (!ok) problem = "Update Daelink on " + name + " to share this keyboard and mouse.";
                    }
                }
                catch (InvalidOperationException ex) { problem = ex.Message; }
                catch (Exception ex) when (ex is IOException || ex is SocketException) { }
                lock (sync) link = null;
                ComeBack(null);
                if (closing.WaitOne(0)) return;
                if (!ok) key = null;
                Title(ok ? "reconnecting" : "not connected");
                if (!ok && told != problem) { told = problem; Tell(problem); }
                if (closing.WaitOne(ok ? 500 : 3000)) return;
            }
        }

        static bool ControlledBy(IPAddress them)
        {
            try
            {
                return IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections()
                    .Any(c => c.State == TcpState.Established && c.LocalEndPoint.Port == ShareScreen.Port && c.RemoteEndPoint.Address.Equals(them));
            }
            catch (NetworkInformationException) { return false; }
        }

        /// <summary>Input the other laptop sent here must not be sent back to it: the two would chase each other.
        /// Releases still act here, so nothing stays held down.</summary>
        bool Echo(bool injected, bool release, out bool swallow)
        {
            lock (sync) swallow = away && !release;
            return injected && watched;
        }

        void Queue(string line)   // with sync held
        {
            FlushMove();
            queue.Add(line);
            Monitor.PulseAll(sync);
        }

        void FlushMove()
        {
            if (!moving) return;
            moving = false;
            queue.Add("R " + moveX + " " + moveY);
            moveX = moveY = 0;
        }

        void Sender()
        {
            var beat = Stopwatch.StartNew();
            while (!closing.WaitOne(0))
            {
                Stream s;
                string text;
                lock (sync)
                {
                    if (queue.Count == 0 && !moving) Monitor.Wait(sync, 500);
                    FlushMove();
                    if (beat.ElapsedMilliseconds >= 1000) { queue.Add("B"); beat.Restart(); }
                    s = link;
                    text = string.Join("\n", queue);
                    queue.Clear();
                }
                if (s == null || text.Length == 0) continue;
                var b = Encoding.ASCII.GetBytes(text + "\n");
                try { s.Write(b, 0, b.Length); }
                catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException) { try { s.Close(); } catch (IOException) { } }
            }
        }

        // ---- this laptop's input ----

        void Hooks()
        {
            mouseProc = OnMouse;
            keyProc = OnKey;
            SetHooks();
            // Windows silently drops a hook that was once too slow, so renew them while nothing is going on.
            var renew = new System.Windows.Forms.Timer { Interval = 20000 };
            renew.Tick += (s, e) =>
            {
                lock (sync) if (away || keysHere.Count > 0 || buttonsHere.Count > 0) return;
                UnhookWindowsHookEx(mouseHook); UnhookWindowsHookEx(keyHook);
                SetHooks();
            };
            renew.Start();
            // The lock screen and admin prompts are on a desktop of their own, where hooks hear nothing.
            var desk = new System.Windows.Forms.Timer { Interval = 300 };
            desk.Tick += (s, e) =>
            {
                // Keys let go on that desktop were never heard, so forget them.
                var d = OpenInputDesktop(0, false, 0x0100);   // DESKTOP_SWITCHDESKTOP
                if (d != IntPtr.Zero) { CloseDesktop(d); return; }
                ComeBack(null);
                lock (sync) { keysHere.Clear(); keysThere.Clear(); buttonsHere.Clear(); buttonsThere.Clear(); }
            };
            desk.Start();
            Application.Run();
        }

        void SetHooks()
        {
            var module = GetModuleHandle(null);
            mouseHook = SetWindowsHookEx(14, mouseProc, module, 0);
            keyHook = SetWindowsHookEx(13, keyProc, module, 0);
            if (mouseHook == IntPtr.Zero || keyHook == IntPtr.Zero) Tell("Windows did not let Daelink share the keyboard and mouse.");
        }

        IntPtr OnKey(int code, IntPtr message, IntPtr data)
        {
            if (code == 0)
            {
                var k = (KeyData)Marshal.PtrToStructure(data, typeof(KeyData));
                if (Echo((k.flags & 0x10) != 0, (k.flags & 0x80) != 0, out var swallow))
                    return swallow ? (IntPtr)1 : CallNextHookEx(IntPtr.Zero, code, message, data);
                if (Key(k.vk, k.scan, (k.flags & 1) != 0, (k.flags & 0x80) != 0)) return (IntPtr)1;
            }
            return CallNextHookEx(IntPtr.Zero, code, message, data);
        }

        /// <summary>True when the key must not act on this laptop.</summary>
        bool Key(int vk, int scan, bool extended, bool up)
        {
            lock (sync)
            {
                if (vk == 0xE7)   // text typed from a phone or an input method
                {
                    if (away && !up) Queue("T " + scan);
                    return away;
                }
                if (up)
                {
                    if (keysThere.Remove(vk)) { if (away) Queue(Line(vk, scan, extended, true)); return true; }
                    keysHere.Remove(vk);
                    return false;   // pressed here, so it must be let go here
                }
                if (vk == Vk_K && Held(0x11, 0xA2, 0xA3) && Held(0x12, 0xA4, 0xA5))
                {
                    if (keysThere.Contains(vk)) return true;   // held down and repeating: switch once
                    if (away) ComeBack(null);
                    else if (!GoThere(0.5)) return false;
                    keysThere.Add(vk);
                    return true;
                }
                if (!away) { if (keysThere.Contains(vk)) return true; keysHere.Add(vk); return false; }
                if (keysHere.Contains(vk)) return true;   // still held from before the switch
                keysThere.Add(vk);
                Queue(Line(vk, scan, extended, false));
                return true;
            }
        }

        static string Line(int vk, int scan, bool extended, bool up) => "J " + vk + " " + scan + " " + ((extended ? 1 : 0) | (up ? 2 : 0));
        bool Held(params int[] keys) => keys.Any(k => keysHere.Contains(k) || keysThere.Contains(k));

        IntPtr OnMouse(int code, IntPtr message, IntPtr data)
        {
            if (code == 0)
            {
                var m = (MouseData)Marshal.PtrToStructure(data, typeof(MouseData));
                var kind = (int)message;
                if (Echo((m.flags & 1) != 0, kind == 0x202 || kind == 0x205 || kind == 0x208 || kind == 0x20C, out var swallow))
                    return swallow ? (IntPtr)1 : CallNextHookEx(IntPtr.Zero, code, message, data);
                GetCursorPos(out var now);
                // Over Remote Desktop, or sent by another program (a phone's Control), positions are places on this screen.
                var placed = (m.flags & 1) != 0 || SystemInformation.TerminalServerSession;
                if (Mouse((int)message, new Point(m.x, m.y), now, m.data >> 16, placed, SystemInformation.VirtualScreen)) return (IntPtr)1;
            }
            return CallNextHookEx(IntPtr.Zero, code, message, data);
        }

        /// <summary>True when the event must not act on this laptop.</summary>
        bool Mouse(int message, Point to, Point now, int extra, bool placed, Rectangle screen)
        {
            lock (sync)
            {
                if (message == 0x200)
                {
                    if (away)
                    {
                        if (placed)
                        {
                            Queue("M " + Part(to.X - screen.X, screen.Width) + " " + Part(to.Y - screen.Y, screen.Height));
                            return true;
                        }
                        moveX += to.X - now.X; moveY += to.Y - now.Y;
                        moving = true;
                        Monitor.PulseAll(sync);
                        return true;
                    }
                    var at = side == 0 ? to.X <= screen.Left : side == 1 ? to.X >= screen.Right - 1 : side == 2 ? to.Y <= screen.Top : to.Y >= screen.Bottom - 1;
                    // Dragging, or just touching the edge on the way past, does not switch.
                    pushes = at && buttonsHere.Count == 0 ? pushes + 1 : 0;
                    if (pushes < 5 || link == null) return false;
                    return GoThere(side < 2 ? (to.Y - screen.Y) / (double)screen.Height : (to.X - screen.X) / (double)screen.Width);
                }
                int button; bool up;
                switch (message)
                {
                    case 0x201: button = 1; up = false; break;
                    case 0x202: button = 1; up = true; break;
                    case 0x204: button = 2; up = false; break;
                    case 0x205: button = 2; up = true; break;
                    case 0x207: button = 3; up = false; break;
                    case 0x208: button = 3; up = true; break;
                    case 0x20B: button = 3 + extra; up = false; break;
                    case 0x20C: button = 3 + extra; up = true; break;
                    case 0x20A: if (away) Queue("S " + extra); return away;
                    case 0x20E: if (away) Queue("X " + extra); return away;
                    default: return false;
                }
                if (up)
                {
                    if (buttonsThere.Remove(button)) { if (away) Queue("U " + button); return true; }
                    buttonsHere.Remove(button);
                    return false;
                }
                if (!away) { buttonsHere.Add(button); return false; }
                buttonsThere.Add(button);
                Queue("D " + button);
                return true;
            }
        }

        static int Part(int at, int size) => (int)Math.Max(0, Math.Min(65535, at * 65535L / Math.Max(1, size - 1)));

        // ---- settings ----

        static string SideFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Daelink", "keys-side.txt");
        static int LoadSide()
        {
            try { var i = Array.IndexOf(Sides, File.ReadAllText(SideFile).Trim()); return i < 0 ? 1 : i; }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return 1; }
        }
        static void SaveSide(int side)
        {
            try { File.WriteAllText(SideFile, Sides[side]); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        static bool StartsWithWindows()
        {
            using (var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey)) return run?.GetValue("DaelinkKeys") != null;
        }
        void SetStartWithWindows(bool on)
        {
            using (var run = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey))
                if (on) run.SetValue("DaelinkKeys", "\"" + Application.ExecutablePath + "\" --keys \"" + name + "\"");
                else run.DeleteValue("DaelinkKeys", false);
        }

        delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);
        [StructLayout(LayoutKind.Sequential)] struct KeyData { public int vk, scan, flags, time; public IntPtr extra; }
        [StructLayout(LayoutKind.Sequential)] struct MouseData { public int x, y, data, flags, time; public IntPtr extra; }

        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int type, HookProc proc, IntPtr module, uint thread);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")] static extern bool GetCursorPos(out Point p);
        [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
        [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr desktop);
    }

    /// <summary>
    /// The other half of KeyShare, run by ShareScreen for a "DLK" connection. Lines in: G side along (pointer enters),
    /// R dx dy, M x y, D/U button, S/X wheel, J vk scan flags (1 extended, 2 up), T character, L (they left), B (still there).
    /// Lines out: OK, B every second, E along (the pointer was pushed back out).
    /// </summary>
    static class InputReceiver
    {
        public static string ReadLine(Stream s)
        {
            var sb = new StringBuilder();
            int c;
            while ((c = s.ReadByte()) >= 0 && c != '\n' && sb.Length < 100) sb.Append((char)c);
            return c < 0 ? null : sb.ToString();
        }

        public static void Serve(Stream s, Action followDesktop)
        {
            var held = new Dictionary<int, int>();   // key -> scan and extended flag
            var buttons = new HashSet<int>();
            int side = 1, push = 0;
            var inside = false;
            s.ReadTimeout = 4000;
            s.WriteTimeout = 4000;
            var writing = new object();
            Action<string> say = line =>
            {
                var b = Encoding.ASCII.GetBytes(line + "\n");
                try { lock (writing) s.Write(b, 0, b.Length); }
                catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException) { }
            };
            say("OK");
            using (new System.Threading.Timer(_ => say("B"), null, 1000, 1000))
            {
                try
                {
                    var reader = new BufferedStream(s);
                    string line;
                    while ((line = ReadLine(reader)) != null)
                    {
                        var p = line.Split(' ');
                        int a = 0, b = 0, f = 0;
                        if (p.Length > 1 && !int.TryParse(p[1], out a)) continue;
                        if (p.Length > 2 && !int.TryParse(p[2], out b)) continue;
                        if (p.Length > 3 && !int.TryParse(p[3], out f)) continue;
                        if (p[0] == "B") continue;
                        followDesktop();
                        var area = new Rectangle(GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));
                        switch (p[0])
                        {
                            case "G":
                                side = a; push = 0; inside = true;
                                int gx = area.X + (int)(b / 65535.0 * (area.Width - 1)), gy = area.Y + (int)(b / 65535.0 * (area.Height - 1));
                                // side is where this laptop stands, seen from theirs: on their right means entered from our left.
                                Place(side == 1 ? area.Left + 2 : side == 0 ? area.Right - 3 : gx, side == 3 ? area.Top + 2 : side == 2 ? area.Bottom - 3 : gy, area);
                                break;
                            case "L": inside = false; Release(held, buttons); break;
                            case "R":
                                GetCursorPos(out var at);
                                int x = at.X + a, y = at.Y + b;
                                var over = side == 1 ? area.Left - x : side == 0 ? x - (area.Right - 1) : side == 3 ? area.Top - y : y - (area.Bottom - 1);
                                push = over > 0 && buttons.Count == 0 ? push + over : 0;
                                if (inside && push > 40)   // a real push, not just reaching the edge
                                {
                                    inside = false; push = 0;
                                    say("E " + (side < 2 ? (at.Y - area.Y) * 65535L / Math.Max(1, area.Height - 1) : (at.X - area.X) * 65535L / Math.Max(1, area.Width - 1)));
                                }
                                Place(x, y, area);
                                break;
                            case "M": Place(area.X + (int)(a / 65535.0 * (area.Width - 1)), area.Y + (int)(b / 65535.0 * (area.Height - 1)), area); break;
                            case "D": buttons.Add(a); Button(a, false); break;
                            case "U": if (buttons.Remove(a)) Button(a, true); break;
                            case "S": ShareScreen.SendMouse(0x800, 0, 0, Math.Max(-1200, Math.Min(1200, a))); break;
                            case "X": ShareScreen.SendMouse(0x1000, 0, 0, Math.Max(-1200, Math.Min(1200, a))); break;
                            case "J":
                                var bits = (b & 0xFF) | ((f & 1) << 8);
                                if ((f & 2) == 0) held[a] = bits;
                                else if (held.TryGetValue(a, out var was)) { bits = was; held.Remove(a); }
                                else break;
                                Key(a, bits, (f & 2) != 0);
                                break;
                            case "T": ShareScreen.SendKey(0, a, 4); ShareScreen.SendKey(0, a, 4 | 2); break;
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException) { }
                finally { followDesktop(); Release(held, buttons); }
            }
        }

        static void Release(Dictionary<int, int> held, HashSet<int> buttons)
        {
            foreach (var k in held) Key(k.Key, k.Value, true);
            foreach (var b in buttons) Button(b, true);
            held.Clear();
            buttons.Clear();
        }

        static void Key(int vk, int bits, bool up) => ShareScreen.SendKey(vk, bits & 0xFF, (bits >> 8) | (up ? 2 : 0));

        public static void Button(int b, bool up)
        {
            if (b == 1) ShareScreen.SendMouse(up ? 0x4u : 0x2u, 0, 0, 0);
            else if (b == 2) ShareScreen.SendMouse(up ? 0x10u : 0x8u, 0, 0, 0);
            else if (b == 3) ShareScreen.SendMouse(up ? 0x40u : 0x20u, 0, 0, 0);
            else if (b == 4 || b == 5) ShareScreen.SendMouse(up ? 0x100u : 0x80u, 0, 0, b - 3);
        }

        static void Place(int x, int y, Rectangle area)
        {
            x = Math.Max(area.Left, Math.Min(area.Right - 1, x)) - area.X;
            y = Math.Max(area.Top, Math.Min(area.Bottom - 1, y)) - area.Y;
            // Rounded up, so Windows' own rounding lands on exactly this pixel and slow movements are not lost.
            ShareScreen.SendMouse(0xC001, (int)((x * 65536L + area.Width - 1) / area.Width), (int)((y * 65536L + area.Height - 1) / area.Height), 0);
        }

        [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] static extern bool GetCursorPos(out Point p);
    }
}
