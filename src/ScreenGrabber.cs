using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;

namespace Daelink
{
    /// <summary>
    /// The picture of the primary screen that every viewer reads. Uses Desktop Duplication: the graphics card hands over
    /// each new picture and nothing runs while the screen is still. Falls back to copying the screen with GDI (slower)
    /// where that is not available. Windows allows one duplication per process, so one thread grabs for everyone.
    /// </summary>
    static class ScreenGrabber
    {
        public enum State { Starting, Ready, Unreadable }

        /// <summary>Held while reading the picture; pulsed when it changes.</summary>
        public static readonly object Gate = new object();
        public static State Now { get; private set; }
        public static long Version { get; private set; }
        public static Size Size { get; private set; }
        public static BitmapData Picture => new BitmapData { Scan0 = bits, Width = Size.Width, Height = Size.Height, Stride = Size.Width * 4, PixelFormat = PixelFormat.Format32bppRgb };
        public static bool Fast { get; private set; }   // for tests

        static int users;
        static bool running;
        static Action follow;
        static IntPtr dc, dib, oldDib, bits;   // the picture, pointer drawn in
        static IntPtr clean;                   // the same without the pointer

        /// <summary>followDesktop runs on the grabbing thread before every grab.</summary>
        public static void Enter(Action followDesktop)
        {
            lock (Gate)
            {
                users++;
                if (running) return;
                running = true;
                follow = followDesktop;
                Now = State.Starting;
                new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.AboveNormal }.Start();
            }
        }

        public static void Leave() { lock (Gate) users--; }

        static void Loop()
        {
            SetThreadExecutionState(0x80000003);   // keep the screen on while someone is watching
            Duplication dup = null;
            var retry = Stopwatch.StartNew();
            var first = true;
            CursorInfo shown = default(CursorInfo);
            try
            {
                while (true)
                {
                    lock (Gate) if (users <= 0) { Free(); running = false; return; }
                    follow();
                    if (dup == null && (first || retry.ElapsedMilliseconds > 1000))
                    {
                        dup = Duplication.Start();
                        retry.Restart();
                    }
                    first = false;
                    Fast = dup != null;
                    var pointer = new CursorInfo { size = Marshal.SizeOf(typeof(CursorInfo)) };
                    if (dup != null)
                    {
                        var got = dup.Next(16);
                        if (got == Duplication.Result.Lost) { dup.Dispose(); dup = null; first = true; Thread.Sleep(20); continue; }
                        GetCursorInfo(ref pointer);
                        var moved = pointer.flags != shown.flags || pointer.x != shown.x || pointer.y != shown.y || pointer.cursor != shown.cursor;
                        if (got == Duplication.Result.Same && !moved && Now == State.Ready) continue;
                        if (!dup.HasPicture) continue;
                        lock (Gate)
                        {
                            Resize(dup.Size);
                            if (got == Duplication.Result.New || Now != State.Ready) dup.CopyTo(clean);
                            Publish(ref pointer);
                        }
                    }
                    else
                    {
                        var size = new Size(GetSystemMetrics(0), GetSystemMetrics(1));
                        if (size.Width < 1 || size.Height < 1) { Thread.Sleep(500); continue; }
                        GetCursorInfo(ref pointer);
                        bool ok;
                        lock (Gate)
                        {
                            Resize(size);
                            var screen = GetDC(IntPtr.Zero);
                            ok = screen != IntPtr.Zero && BitBlt(dc, 0, 0, size.Width, size.Height, screen, 0, 0, 0x00CC0020);
                            if (screen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screen);
                            GdiFlush();
                            if (ok) { memcpy(clean, bits, (IntPtr)((long)size.Width * size.Height * 4)); Publish(ref pointer); }
                            else if (Now != State.Unreadable) { Now = State.Unreadable; Version++; Monitor.PulseAll(Gate); }
                        }
                        Thread.Sleep(ok ? 15 : 300);
                    }
                    shown = pointer;
                }
            }
            finally { dup?.Dispose(); SetThreadExecutionState(0x80000000); }
        }

        static void Publish(ref CursorInfo pointer)
        {
            memcpy(bits, clean, (IntPtr)((long)Size.Width * Size.Height * 4));
            if (pointer.flags == 1 && pointer.cursor != IntPtr.Zero)
            {
                int x = 0, y = 0;
                if (GetIconInfo(pointer.cursor, out var icon))
                {
                    x = icon.x; y = icon.y;
                    if (icon.mask != IntPtr.Zero) DeleteObject(icon.mask);
                    if (icon.color != IntPtr.Zero) DeleteObject(icon.color);
                }
                DrawIconEx(dc, pointer.x - x, pointer.y - y, pointer.cursor, 0, 0, 0, IntPtr.Zero, 3);
                GdiFlush();
            }
            Now = State.Ready;
            Version++;
            Monitor.PulseAll(Gate);
        }

        static void Resize(Size size)
        {
            if (size == Size && dib != IntPtr.Zero) return;
            Free();
            var info = new BitmapInfo { size = 40, width = size.Width, height = -size.Height, planes = 1, bits = 32 };
            dc = CreateCompatibleDC(IntPtr.Zero);
            dib = CreateDIBSection(dc, ref info, 0, out bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero) throw new OutOfMemoryException();
            oldDib = SelectObject(dc, dib);
            clean = Marshal.AllocHGlobal((IntPtr)((long)size.Width * size.Height * 4));
            Size = size;
            Now = State.Starting;
        }

        static void Free()
        {
            if (dc != IntPtr.Zero) { SelectObject(dc, oldDib); DeleteDC(dc); }
            if (dib != IntPtr.Zero) DeleteObject(dib);
            if (clean != IntPtr.Zero) Marshal.FreeHGlobal(clean);
            dc = dib = bits = clean = IntPtr.Zero;
            Size = Size.Empty;
            Now = State.Starting;
        }

        /// <summary>DXGI Desktop Duplication through its COM tables (no extra DLLs to ship).</summary>
        sealed class Duplication : IDisposable
        {
            public enum Result { New, Same, Lost }

            IntPtr device, context, output, staging;
            public Size Size { get; private set; }
            public bool HasPicture { get; private set; }

            public static Duplication Start()
            {
                IntPtr factory = IntPtr.Zero;
                var d = new Duplication();
                try
                {
                    var id = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
                    if (CreateDXGIFactory1(ref id, out factory) < 0) return null;
                    for (uint a = 0; Call<EnumFn>(factory, 12)(factory, a, out var adapter) >= 0; a++)
                    {
                        try
                        {
                            for (uint o = 0; Call<EnumFn>(adapter, 7)(adapter, o, out var screen) >= 0; o++)
                            {
                                try { if (d.Open(adapter, screen)) return d; }
                                finally { Marshal.Release(screen); }
                            }
                        }
                        finally { Marshal.Release(adapter); }
                    }
                }
                catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException) { }
                finally { if (factory != IntPtr.Zero) Marshal.Release(factory); }
                d.Dispose();
                return null;
            }

            bool Open(IntPtr adapter, IntPtr screen)
            {
                // The primary screen is the one at 0,0. Turned screens go the GDI way.
                if (Call<DescFn>(screen, 7)(screen, out var desc) < 0 || desc.attached == 0 || desc.left != 0 || desc.top != 0 || desc.rotation > 1) return false;
                if (D3D11CreateDevice(adapter, 0, IntPtr.Zero, 0, IntPtr.Zero, 0, 7, out device, out _, out context) < 0) return false;
                var id = new Guid("00cddea8-939b-4b83-a340-a685226666cc");
                if (Marshal.QueryInterface(screen, ref id, out var screen1) < 0) return false;
                try { if (Call<DuplicateFn>(screen1, 22)(screen1, device, out output) < 0) { output = IntPtr.Zero; return false; } }
                finally { Marshal.Release(screen1); }
                Size = new Size(desc.right, desc.bottom);
                var t = new TextureDesc { width = Size.Width, height = Size.Height, mips = 1, array = 1, format = 87, samples = 1, usage = 3, cpu = 0x20000 };
                return Call<TextureFn>(device, 5)(device, ref t, IntPtr.Zero, out staging) >= 0;
            }

            /// <summary>Waits for the next picture.</summary>
            public Result Next(uint ms)
            {
                var hr = Call<AcquireFn>(output, 8)(output, ms, out var info, out var resource);
                if (hr == unchecked((int)0x887A0027)) return Result.Same;   // nothing new in time
                if (hr < 0) return Result.Lost;
                try
                {
                    if (info.lastPresent == 0 && HasPicture) return Result.Same;   // only the pointer
                    var id = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
                    if (Marshal.QueryInterface(resource, ref id, out var texture) < 0) return Result.Lost;
                    Call<CopyFn>(context, 47)(context, staging, texture);
                    Marshal.Release(texture);
                    HasPicture = true;
                    return Result.New;
                }
                finally
                {
                    Marshal.Release(resource);
                    Call<ReleaseFn>(output, 14)(output);
                }
            }

            public void CopyTo(IntPtr to)
            {
                if (Call<MapFn>(context, 14)(context, staging, 0, 1, 0, out var m) < 0) return;
                var row = Size.Width * 4;
                if (m.pitch == row) memcpy(to, m.data, (IntPtr)((long)row * Size.Height));
                else for (var y = 0; y < Size.Height; y++) memcpy(to + y * row, m.data + y * m.pitch, (IntPtr)row);
                Call<UnmapFn>(context, 15)(context, staging, 0);
            }

            public void Dispose()
            {
                foreach (var p in new[] { staging, output, context, device }) if (p != IntPtr.Zero) Marshal.Release(p);
                staging = output = context = device = IntPtr.Zero;
            }

            static T Call<T>(IntPtr obj, int slot) where T : class
                => Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), slot * IntPtr.Size), typeof(T)) as T;

            [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int EnumFn(IntPtr self, uint index, out IntPtr item);
            [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int DescFn(IntPtr self, out OutputDesc desc);
            [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int DuplicateFn(IntPtr self, IntPtr device, out IntPtr duplication);
            [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int TextureFn(IntPtr self, ref TextureDesc desc, IntPtr data, out IntPtr texture);
            [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int AcquireFn(IntPtr self, uint ms, out FrameInfo info, out IntPtr resource);
            [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int ReleaseFn(IntPtr self);
            [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void CopyFn(IntPtr self, IntPtr to, IntPtr from);
            [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int MapFn(IntPtr self, IntPtr resource, uint sub, int type, uint flags, out Mapped mapped);
            [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void UnmapFn(IntPtr self, IntPtr resource, uint sub);

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            struct OutputDesc { [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string name; public int left, top, right, bottom, attached, rotation; public IntPtr monitor; }
            [StructLayout(LayoutKind.Sequential)] struct TextureDesc { public int width, height, mips, array, format, samples, quality, usage, bind, cpu, misc; }
            [StructLayout(LayoutKind.Sequential)] struct FrameInfo { public long lastPresent, lastMouse; public int frames, coalesced, masked, pointerX, pointerY, pointerVisible, metadata, shape; }
            [StructLayout(LayoutKind.Sequential)] struct Mapped { public IntPtr data; public int pitch, depth; }

            [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(ref Guid id, out IntPtr factory);
            [DllImport("d3d11.dll")] static extern int D3D11CreateDevice(IntPtr adapter, int type, IntPtr software, uint flags, IntPtr levels, uint count, uint sdk, out IntPtr device, out int level, out IntPtr context);
        }

        [StructLayout(LayoutKind.Sequential)] struct CursorInfo { public int size, flags; public IntPtr cursor; public int x, y; }
        [StructLayout(LayoutKind.Sequential)] struct IconInfo { public int icon, x, y; public IntPtr mask, color; }
        [StructLayout(LayoutKind.Sequential)] struct BitmapInfo { public int size, width, height; public short planes, bits; public int compression, image, xppm, yppm, used, important, spare; }

        [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr window);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr window, IntPtr dc);
        [DllImport("user32.dll")] static extern bool GetCursorInfo(ref CursorInfo info);
        [DllImport("user32.dll")] static extern bool GetIconInfo(IntPtr icon, out IconInfo info);
        [DllImport("user32.dll")] static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int w, int h, int step, IntPtr brush, int flags);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, int usage, out IntPtr bits, IntPtr section, int offset);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool GdiFlush();
        [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr to, int x, int y, int w, int h, IntPtr from, int fx, int fy, int op);
        [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
        [DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl)] static extern IntPtr memcpy(IntPtr to, IntPtr from, IntPtr bytes);
    }
}
