using System;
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
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Daelink
{
    /// <summary>
    /// "Daelink.exe --share": sends this computer's screen to the phone app and accepts its touches and typing.
    /// Unlike Remote Desktop it takes nothing over, so this computer's own keyboard and mouse keep working.
    /// Listens only on the Tailscale address, and every connection must give the key in share.key.
    /// Frames: width, height, length (big-endian int32) then a JPEG; length 0 means the screen cannot be read.
    /// The phone answers "A" after each frame and sends input as short text lines.
    /// </summary>
    static class ShareScreen
    {
        public const int Port = 8766;
        const int MaxWidth = 1600;
        static NotifyIcon tray;
        static TcpClient current;

        static string KeyPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Daelink", "share.key");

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
                menu.Items.Add("Stop sharing", null, (s, e) => Application.Exit());
                tray = new NotifyIcon { Icon = Program.AppIcon, Text = "Daelink is sharing this screen", ContextMenuStrip = menu, Visible = true };
                new Thread(() => Listen(key)) { IsBackground = true }.Start();
                Application.Run();
                tray.Visible = false;
                GC.KeepAlive(one);
            }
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
                    if (ip == null) { Thread.Sleep(5000); continue; }
                    listener = new TcpListener(ip, Port);
                    listener.Start();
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
            using (client)
            using (var ack = new SemaphoreSlim(1))
            {
                try
                {
                    client.NoDelay = true;
                    var s = client.GetStream();
                    s.ReadTimeout = 10000;
                    if (ReadLine(s) != "DL1 " + key) return;
                    s.ReadTimeout = Timeout.Infinite;
                    s.WriteTimeout = 15000;
                    var old = Interlocked.Exchange(ref current, client);
                    try { old?.Close(); } catch (ObjectDisposedException) { }
                    var frames = new Thread(() => SendFrames(client, s, ack)) { IsBackground = true };
                    frames.Start();
                    string line;
                    var reader = new BufferedStream(s);
                    while ((line = ReadLine(reader)) != null)
                    {
                        var p = line.Split(' ');
                        if (p[0] == "A") { if (ack.CurrentCount == 0) ack.Release(); continue; }
                        int a = 0, b = 0;
                        if (p.Length > 1 && !int.TryParse(p[1], out a)) continue;
                        if (p.Length > 2 && !int.TryParse(p[2], out b)) continue;
                        switch (p[0])
                        {
                            case "M": Mouse(0x8001, a, b, 0); break;                    // move, absolute
                            case "D": buttons.Add(a); Mouse(a == 2 ? 0x8u : 0x2u, 0, 0, 0); break;
                            case "U": buttons.Remove(a); Mouse(a == 2 ? 0x10u : 0x4u, 0, 0, 0); break;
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
                    foreach (var k in held) Keyboard(k, 0, true);
                    foreach (var btn in buttons) Mouse(btn == 2 ? 0x10u : 0x4u, 0, 0, 0);
                    client.Close();
                    ack.Release();
                }
            }
        }

        static void SendFrames(TcpClient client, Stream s, SemaphoreSlim ack)
        {
            var jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            var quality = new EncoderParameters(1) { Param = { [0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 55L) } };
            byte[] last = null;
            try
            {
                while (client.Connected)
                {
                    ack.Wait();
                    byte[] data;
                    int w = 0, h = 0;
                    while (true)
                    {
                        if (!client.Connected) return;
                        data = Capture(jpeg, quality, out w, out h);
                        if (last == null || !data.SequenceEqual(last)) break;
                        Thread.Sleep(80);
                    }
                    last = data;
                    var head = new byte[12];
                    int[] v = { w, h, data.Length };
                    for (int i = 0; i < 3; i++)
                    {
                        var b = BitConverter.GetBytes(IPAddress.HostToNetworkOrder(v[i]));
                        Array.Copy(b, 0, head, i * 4, 4);
                    }
                    s.Write(head, 0, 12);
                    s.Write(data, 0, data.Length);
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        /// <summary>The primary screen with the pointer drawn in; empty when Windows will not let it be read (locked).</summary>
        static byte[] Capture(ImageCodecInfo codec, EncoderParameters quality, out int w, out int h)
        {
            var area = Screen.PrimaryScreen.Bounds;
            w = Math.Min(area.Width, MaxWidth);
            h = area.Height * w / area.Width;
            try
            {
                using (var full = new Bitmap(area.Width, area.Height, PixelFormat.Format24bppRgb))
                {
                    using (var g = Graphics.FromImage(full))
                    {
                        g.CopyFromScreen(area.Location, Point.Empty, area.Size);
                        var ci = new CursorInfo { size = Marshal.SizeOf(typeof(CursorInfo)) };
                        if (GetCursorInfo(ref ci) && ci.flags == 1)
                        {
                            var hdc = g.GetHdc();
                            DrawIcon(hdc, ci.x - area.X - 2, ci.y - area.Y - 2, ci.cursor);
                            g.ReleaseHdc(hdc);
                        }
                    }
                    using (var small = new Bitmap(full, w, h))
                    using (var m = new MemoryStream())
                    {
                        small.Save(m, codec, quality);
                        return m.ToArray();
                    }
                }
            }
            catch (System.ComponentModel.Win32Exception) { return new byte[0]; }
            catch (ExternalException) { return new byte[0]; }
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
            i.u.key = new KeyInput { vk = (ushort)vk, scan = (ushort)unicode, flags = (up ? 2u : 0u) | (vk == 0 ? 4u : 0u) };
            SendInput(1, new[] { i }, Marshal.SizeOf(typeof(Input)));
        }

        [StructLayout(LayoutKind.Sequential)] struct MouseInput { public int dx, dy, data; public uint flags, time; public IntPtr extra; }
        [StructLayout(LayoutKind.Sequential)] struct KeyInput { public ushort vk, scan; public uint flags, time; public IntPtr extra; }
        [StructLayout(LayoutKind.Explicit)] struct InputUnion { [FieldOffset(0)] public MouseInput mouse; [FieldOffset(0)] public KeyInput key; }
        [StructLayout(LayoutKind.Sequential)] struct Input { public uint type; public InputUnion u; }
        [StructLayout(LayoutKind.Sequential)] struct CursorInfo { public int size, flags; public IntPtr cursor; public int x, y; }

        [DllImport("user32.dll")] static extern uint SendInput(uint n, Input[] inputs, int size);
        [DllImport("user32.dll")] static extern bool GetCursorInfo(ref CursorInfo info);
        [DllImport("user32.dll")] static extern bool DrawIcon(IntPtr hdc, int x, int y, IntPtr icon);
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    }
}
