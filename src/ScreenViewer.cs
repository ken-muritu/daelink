using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Daelink
{
    /// <summary>
    /// "Daelink.exe --view NAME": shows and controls another laptop that is sharing its screen (see ShareScreen for the
    /// protocol). The computer's counterpart of the phone's ShareActivity. The sharing key is fetched over the paired
    /// SSH link each time, so there is nothing to copy or type. Reconnects by itself.
    /// </summary>
    sealed class ScreenViewer : Form
    {
        readonly string host;
        readonly int port;
        readonly Func<string> fetchKey;
        readonly ScreenBox box;
        readonly Label note;
        readonly System.Windows.Forms.Timer moves = new System.Windows.Forms.Timer { Interval = 15 };
        readonly HashSet<int> keysDown = new HashSet<int>();
        readonly HashSet<int> buttonsDown = new HashSet<int>();
        readonly object sending = new object();
        readonly ManualResetEvent closing = new ManualResetEvent(false);
        volatile TcpClient link;
        Point? pendingMove;
        FormWindowState stateBefore;

        public static void Run(string name)
        {
            var item = Laptops.Load().Find(x => x.Name == name);
            if (item == null) { MessageBox.Show("No saved laptop is called " + name + ".", "Daelink"); return; }
            Application.Run(new ScreenViewer(item.Name, item.Host, ShareScreen.Port, () => Laptops.ShareKey(item)));
        }

        public ScreenViewer(string name, string host, int port, Func<string> fetchKey)
        {
            this.host = host; this.port = port; this.fetchKey = fetchKey;
            Text = name + " - Daelink (F11: full screen)";
            Icon = Program.AppIcon;
            BackColor = Color.Black;
            StartPosition = FormStartPosition.CenterScreen;
            var area = Screen.PrimaryScreen.WorkingArea;
            ClientSize = new Size(area.Width * 4 / 5, area.Height * 4 / 5);
            KeyPreview = true;
            note = new Label
            {
                Dock = DockStyle.Top, AutoSize = false, Height = 40, TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = Color.FromArgb(0xD9, 0xA5, 0x4C), BackColor = Color.Black, Font = new Font("Segoe UI", 11f),
            };
            box = new ScreenBox { Dock = DockStyle.Fill };
            Controls.Add(box);
            Controls.Add(note);
            Note("Connecting to " + name + "...");

            box.MouseMove += (s, e) => pendingMove = e.Location;
            box.MouseDown += (s, e) => Press(e, true);
            box.MouseUp += (s, e) => Press(e, false);
            box.MouseWheel += (s, e) => { FlushMove(); Send("S " + e.Delta); };
            moves.Tick += (s, e) => FlushMove();
            moves.Start();
            Deactivate += (s, e) => { HookKeys(); ReleaseAll(); };
            Activated += (s, e) => HookKeys();
            Shown += (s, e) => { box.Focus(); new Thread(Loop) { IsBackground = true }.Start(); };
        }

        // ---- connection ----

        void Loop()
        {
            string key = null;
            while (!closing.WaitOne(0))
            {
                var frames = 0;
                string problem;
                try
                {
                    if (key == null) key = fetchKey();
                    using (var c = new TcpClient { NoDelay = true })
                    {
                        var wait = c.BeginConnect(host, port, null, null);
                        if (!wait.AsyncWaitHandle.WaitOne(6000)) throw new IOException("no answer");
                        c.EndConnect(wait);
                        var s = c.GetStream();
                        s.WriteTimeout = 10000;
                        s.ReadTimeout = 15000;   // a still screen sends something every 5 seconds: silence means it is gone
                        var hello = Encoding.ASCII.GetBytes("DL2 " + key + "\n");
                        s.Write(hello, 0, hello.Length);
                        link = c;
                        if (closing.WaitOne(0)) return;
                        var reader = new BinaryReader(new BufferedStream(s, 1 << 16));
                        while (true) { ReadFrame(reader); frames++; Send("A"); }
                    }
                }
                catch (InvalidOperationException ex) { problem = ex.Message; }   // the key could not be fetched
                catch (Exception ex) when (ex is IOException || ex is SocketException || ex is ObjectDisposedException || ex is ArgumentException)
                {
                    problem = frames > 0 ? "The connection dropped." : "Screen sharing is not answering there.";
                }
                finally { link = null; }
                if (frames == 0) key = null;   // it may have changed: ask again
                Note(problem + " Trying again...");
                if (closing.WaitOne(3000)) return;
            }
        }

        static int Int(BinaryReader r) => IPAddress.NetworkToHostOrder(r.ReadInt32());

        void ReadFrame(BinaryReader r)
        {
            int w = Int(r), h = Int(r), count = Int(r);
            if (w < 1 || w > 10000 || h < 1 || h > 10000 || count < 0 || count > 20000) throw new IOException("bad frame");
            if (count == 0) { Note("That laptop is locked, so its screen cannot be shown. Unlock it there."); return; }
            var tiles = new List<KeyValuePair<Point, Bitmap>>(count);
            try
            {
                for (var i = 0; i < count; i++)
                {
                    int x = Int(r), y = Int(r), n = Int(r);
                    if (x < 0 || y < 0 || x >= w || y >= h || n < 1 || n > 8000000) throw new IOException("bad tile");
                    var data = r.ReadBytes(n);
                    if (data.Length != n) throw new EndOfStreamException();
                    tiles.Add(new KeyValuePair<Point, Bitmap>(new Point(x, y), new Bitmap(new MemoryStream(data))));
                }
                box.DrawTiles(new Size(w, h), tiles);
            }
            finally { foreach (var t in tiles) t.Value.Dispose(); }
            Note("");
        }

        void Note(string text)
        {
            if (InvokeRequired) { try { BeginInvoke(new Action(() => Note(text))); } catch (InvalidOperationException) { } return; }
            if (note.Text != text) note.Text = text;
            note.Visible = text.Length > 0;
        }

        void Send(string line)
        {
            var c = link;
            if (c == null) return;
            var b = Encoding.ASCII.GetBytes(line + "\n");
            try { lock (sending) c.GetStream().Write(b, 0, b.Length); }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException) { }
        }

        // ---- input ----

        void FlushMove()
        {
            if (pendingMove == null) return;
            var p = box.ToRemote(pendingMove.Value);
            pendingMove = null;
            if (p != null) Send("M " + p.Value.X + " " + p.Value.Y);
        }

        void Press(MouseEventArgs e, bool down)
        {
            var b = e.Button == MouseButtons.Left ? 1 : e.Button == MouseButtons.Right ? 2 : e.Button == MouseButtons.Middle ? 3
                : e.Button == MouseButtons.XButton1 ? 4 : e.Button == MouseButtons.XButton2 ? 5 : 0;
            if (b == 0) return;
            if (down && box.ToRemote(e.Location) == null) return;   // the black border
            pendingMove = e.Location;
            FlushMove();
            if (down) buttonsDown.Add(b);
            else if (!buttonsDown.Remove(b)) return;
            Send((down ? "D " : "U ") + b);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            e.Handled = e.SuppressKeyPress = true;
            if (e.KeyCode == Keys.F11) { ToggleFullScreen(); return; }
            keysDown.Add((int)e.KeyCode);
            Send("H " + (int)e.KeyCode + " 1");
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            e.Handled = true;
            if (keysDown.Remove((int)e.KeyCode)) Send("H " + (int)e.KeyCode + " 0");
        }

        /// <summary>Switching away must not leave a key or button held on the other laptop.</summary>
        void ReleaseAll()
        {
            foreach (var k in keysDown) Send("H " + k + " 0");
            foreach (var b in buttonsDown) Send("U " + b);
            keysDown.Clear();
            buttonsDown.Clear();
        }

        void ToggleFullScreen()
        {
            if (FormBorderStyle == FormBorderStyle.None)
            {
                FormBorderStyle = FormBorderStyle.Sizable;
                WindowState = stateBefore;
                HookKeys();
                return;
            }
            stateBefore = WindowState;
            WindowState = FormWindowState.Normal;   // a maximised window would keep clear of the taskbar
            FormBorderStyle = FormBorderStyle.None;
            WindowState = FormWindowState.Maximized;
            HookKeys();
        }

        // Windows keeps the Windows key, Alt+Tab, Alt+Esc and Ctrl+Esc for itself. In full screen they go to the other
        // laptop, as the rest of the keyboard does.
        delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);
        HookProc keyProc;
        IntPtr keyHook;

        void HookKeys()
        {
            var want = ActiveForm == this && FormBorderStyle == FormBorderStyle.None && !IsDisposed;
            if (want == (keyHook != IntPtr.Zero)) return;
            if (!want) { UnhookWindowsHookEx(keyHook); keyHook = IntPtr.Zero; return; }
            keyProc = OnSystemKey;
            keyHook = SetWindowsHookEx(13, keyProc, GetModuleHandle(null), 0);
        }

        IntPtr OnSystemKey(int code, IntPtr message, IntPtr data)
        {
            if (code == 0)
            {
                int vk = Marshal.ReadInt32(data), flags = Marshal.ReadInt32(data, 8);
                bool up = (flags & 0x80) != 0, alt = (flags & 0x20) != 0;
                var ours = vk == 0x5B || vk == 0x5C || alt && (vk == 0x09 || vk == 0x1B) || vk == 0x1B && (ModifierKeys & Keys.Control) != 0;
                if (!up && ours)
                {
                    keysDown.Add(vk);
                    Send("H " + vk + " 1");
                    return (IntPtr)1;
                }
                if (up && ours && keysDown.Remove(vk))
                {
                    Send("H " + vk + " 0");
                    return (IntPtr)1;
                }
            }
            return CallNextHookEx(IntPtr.Zero, code, message, data);
        }

        [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int type, HookProc proc, IntPtr module, uint thread);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (keyHook != IntPtr.Zero) { UnhookWindowsHookEx(keyHook); keyHook = IntPtr.Zero; }
            ReleaseAll();
            closing.Set();
            moves.Dispose();
            try { link?.Close(); } catch (ObjectDisposedException) { }
            base.OnFormClosed(e);
        }
    }

    /// <summary>The other screen, scaled to fit with its shape kept.</summary>
    sealed class ScreenBox : Control
    {
        readonly object sync = new object();
        Bitmap image;

        public ScreenBox()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable | ControlStyles.Opaque, true);
            TabStop = true;
        }

        /// <summary>Tab, arrows, Enter and Esc go to the other laptop, not to this window.</summary>
        protected override bool IsInputKey(Keys keyData) => true;

        static RectangleF Fit(Size image, Size view)
        {
            var scale = Math.Min((float)view.Width / image.Width, (float)view.Height / image.Height);
            float w = image.Width * scale, h = image.Height * scale;
            return new RectangleF((view.Width - w) / 2, (view.Height - h) / 2, w, h);
        }

        /// <summary>Draws the changed tiles. Called from the network thread.</summary>
        public void DrawTiles(Size size, List<KeyValuePair<Point, Bitmap>> tiles)
        {
            var changed = Rectangle.Empty;
            var resized = false;
            lock (sync)
            {
                if (image == null || image.Size != size)
                {
                    image?.Dispose();
                    image = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
                    resized = true;
                }
                using (var g = Graphics.FromImage(image))
                {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    foreach (var t in tiles)
                    {
                        var r = new Rectangle(t.Key, t.Value.Size);
                        g.DrawImage(t.Value, r);
                        changed = changed.IsEmpty ? r : Rectangle.Union(changed, r);
                    }
                }
            }
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (resized) { Invalidate(); return; }
                    var f = Fit(size, ClientSize);
                    var k = f.Width / size.Width;
                    var part = Rectangle.Ceiling(new RectangleF(f.X + changed.X * k, f.Y + changed.Y * k, changed.Width * k, changed.Height * k));
                    part.Inflate(2, 2);
                    Invalidate(part);
                }));
            }
            catch (InvalidOperationException) { }   // the window is closing
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Color.Black);
            lock (sync)
            {
                if (image == null || ClientSize.Width < 1 || ClientSize.Height < 1) return;
                var f = Fit(image.Size, ClientSize);
                e.Graphics.InterpolationMode = Math.Abs(f.Width - image.Width) < 1 ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBilinear;
                e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
                e.Graphics.DrawImage(image, f);
            }
        }

        /// <summary>A point here as the 0..65535 position Windows uses for the whole screen; null on the black border.</summary>
        public Point? ToRemote(Point p)
        {
            Size size;
            lock (sync) { if (image == null) return null; size = image.Size; }
            var f = Fit(size, ClientSize);
            float x = (p.X - f.X) / f.Width, y = (p.Y - f.Y) / f.Height;
            if (x < 0 || y < 0 || x >= 1 || y >= 1) return null;
            return new Point((int)(x * 65535), (int)(y * 65535));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) lock (sync) { image?.Dispose(); image = null; }
            base.Dispose(disposing);
        }
    }
}
