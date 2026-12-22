using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Daelink
{
    /// <summary>Daelink's own window for the phone screen. scrcpy draws inside it instead of opening a window of its own.</summary>
    sealed class PhoneWindow : Form
    {
        const int GWL_STYLE = -16;
        const long WS_CHILD = 0x40000000, WS_POPUP = 0x80000000L;

        [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")] static extern IntPtr SetParent(IntPtr child, IntPtr parent);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetStyle(IntPtr h, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetStyle(IntPtr h, int index, IntPtr value);
        [DllImport("user32.dll")] static extern bool MoveWindow(IntPtr h, int x, int y, int w, int ht, bool repaint);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Rect r);
        [DllImport("user32.dll")] static extern IntPtr SetFocus(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

        readonly IntPtr screen;
        readonly Timer follow = new Timer { Interval = 400 };
        Size fitted;

        PhoneWindow(IntPtr screen, string title)
        {
            this.screen = screen;
            Text = title;
            Icon = Program.AppIcon;
            BackColor = Brand.Night;
            StartPosition = FormStartPosition.CenterScreen;
            // scrcpy resizes itself when the phone rotates; the window takes the new shape.
            follow.Tick += (s, e) =>
            {
                if (WindowState != FormWindowState.Normal) return;
                var now = ScreenSize();
                if (!now.IsEmpty && now != fitted) Shape(now);
            };
        }

        /// <summary>Opens a window around scrcpy's. Call on the UI thread.</summary>
        public static PhoneWindow Around(IntPtr screen, string title)
        {
            // scrcpy draws in real pixels, so this window has to as well or Windows stretches it.
            IntPtr old = IntPtr.Zero;
            try { old = SetThreadDpiAwarenessContext(new IntPtr(-4)); } catch (EntryPointNotFoundException) { }
            try
            {
                var w = new PhoneWindow(screen, title);
                w.Adopt();
                return w;
            }
            finally { if (old != IntPtr.Zero) SetThreadDpiAwarenessContext(old); }
        }

        void Adopt()
        {
            var size = ScreenSize();
            var style = GetStyle(screen, GWL_STYLE).ToInt64();
            SetStyle(screen, GWL_STYLE, new IntPtr((style & ~WS_POPUP) | WS_CHILD));
            SetParent(screen, Handle);
            Shape(size.IsEmpty ? new Size(360, 780) : size);
            Show();
            Activate();
            follow.Start();
        }

        Size ScreenSize() => GetWindowRect(screen, out var r) ? new Size(r.Right - r.Left, r.Bottom - r.Top) : Size.Empty;

        /// <summary>Sizes this window to the picture, shrinking both if the display is too small for it.</summary>
        void Shape(Size picture)
        {
            var area = Screen.FromControl(this).WorkingArea;
            var chrome = Size - ClientSize;
            double k = Math.Min(1.0, Math.Min((area.Width - chrome.Width) / (double)picture.Width,
                                              (area.Height - chrome.Height) / (double)picture.Height));
            ClientSize = new Size((int)(picture.Width * k), (int)(picture.Height * k));
            Fit();
        }

        void Fit()
        {
            if (WindowState == FormWindowState.Minimized) return;
            fitted = ClientSize;
            MoveWindow(screen, 0, 0, fitted.Width, fitted.Height, true);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (follow.Enabled) Fit();
        }

        /// <summary>Typing goes to the phone whenever this window is in front.</summary>
        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            BeginInvoke(new Action(() => SetFocus(screen)));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) follow.Dispose();
            base.Dispose(disposing);
        }
    }
}
