using System;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using Net.Codecrete.QrCodeGenerator;

namespace Daelink
{
    sealed partial class MainForm : Form
    {
        readonly Settings settings = Settings.Load();
        readonly Mirror mirror;
        readonly Phone phone;
        readonly NotifyIcon tray;
        readonly Label status;
        readonly IconRow links, health;
        // The panel body sits under the brand header; every control below lives in it.
        readonly FlowLayoutPanel body = new FlowLayoutPanel
        {
            Location = new Point(0, 64), FlowDirection = FlowDirection.TopDown, WrapContents = false,
            AutoScroll = true, Size = new Size(360, 336), Padding = Padding.Empty,
        };
        // Every saved extra phone gets its own button, so none hides behind a menu.
        readonly FlowLayoutPanel phonesBox = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty,
        };
        Panel header;
        // Phone tools and settings: opened beside the main column, so a short screen hides nothing.
        readonly Panel tools = new Panel { Size = new Size(360, 440), Margin = Padding.Empty, Visible = false };
        Button moreBtn;
        readonly RadioButton rbPc, rbPhone;
        readonly ToolStripMenuItem trayPc, trayPhone;
        readonly Timer refresh = new Timer { Interval = 60000 };
        readonly Timer notices = new Timer { Interval = 6000 };
        bool busy, quitting, connectedOnce, polling;
        readonly Button updateButton;
        Release release;          // the newest release, once GitHub has answered
        DateTime releaseAsked;
        string updateTarget;      // "laptop" or "phone"
        string balloonPkg;
        DateTime lastHeatWarn = DateTime.MinValue, lastBatteryWarn = DateTime.MinValue;

        const int HotkeyId = 1, WM_HOTKEY = 0x312;
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint key);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);

        public MainForm()
        {
            mirror = new Mirror(settings, SetStatus);
            phone = new Phone(mirror, SetStatus);
            phone.NeedPairing = () => BeginInvoke(new Action(PairDialog));

            Text = "Daelink";
            Icon = Program.AppIcon;
            ClientSize = new Size(360, 400);
            BackColor = Brand.Ivory;
            Controls.Add(body);
            Controls.Add(header = Brand.Header("Your devices. One place."));
            Controls.Add(tools);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            Font = new Font("Segoe UI", 10);
            TopMost = true;

            AddButton("Connect by cable", 18, 14, 324, () => phone.ConnectCable());
            AddButton("Connect by Wi-Fi", 18, 56, 324, () => phone.ConnectWifi());
            AddButton("Check / fix the connection", 18, 98, 324, phone.Reset);
            AddButton("USB tethering on", 18, 140, 160, phone.TurnOnUsbTether);
            var files = new Button { Text = "Transfer files...", Location = new Point(182, 140), Size = new Size(160, 38) };
            files.Click += (s, e) => OpenTransfer(null);
            tools.Controls.Add(files);
            var pair = new Button { Text = "Connect by QR code...", Location = new Point(18, 182), Size = new Size(160, 38) };
            pair.Click += (s, e) => PairDialog();
            tools.Controls.Add(pair);
            var toggle = new Button { Text = "Show/hide (Ctrl+Alt+P)", Location = new Point(182, 182), Size = new Size(160, 38) };
            toggle.Click += (s, e) => TogglePhone(fromClick: true);
            tools.Controls.Add(toggle);

            var sound = new GroupBox { Text = "Phone sound plays on", Location = new Point(18, 226), Size = new Size(324, 52) };
            rbPc = new RadioButton { Text = "This PC", Location = new Point(14, 20), AutoSize = true, Checked = settings.Sound == "pc" };
            rbPhone = new RadioButton { Text = "The phone", Location = new Point(150, 20), AutoSize = true, Checked = settings.Sound == "phone" };
            rbPc.CheckedChanged += (s, e) => { if (rbPc.Checked) SetSound("pc"); };
            rbPhone.CheckedChanged += (s, e) => { if (rbPhone.Checked) SetSound("phone"); };
            sound.Controls.AddRange(new Control[] { rbPc, rbPhone });
            tools.Controls.Add(sound);

            AddCheck("Phone screen off while mirroring", 286, !settings.KeepPhoneScreenOn, v =>
            {
                settings.KeepPhoneScreenOn = !v; SaveSettings();
                SetStatus(mirror.IsOpen ? "Applies the next time the phone window opens." : "Saved.");
            });
            AddCheck("Show phone notifications here", 310, !settings.NoNotifications, v => { settings.NoNotifications = !v; SaveSettings(); });
            AddCheck("Copy codes (OTP, M-Pesa) to the clipboard", 334, !settings.NoCodeCopy, v => { settings.NoCodeCopy = !v; SaveSettings(); });
            AddCheck("Start with Windows (in the tray)", 358, Settings.StartWithWindows, v =>
            {
                try { Settings.StartWithWindows = v; }
                catch (Exception ex) { SetStatus("Could not change start-up: " + ex.Message); }
            });

            AddCheck("Check for updates", 382, !settings.NoUpdateCheck, v => { settings.NoUpdateCheck = !v; SaveSettings(); CheckUpdates(); });
            AddCheck("Install updates automatically", 406, !settings.NoAutoUpdate, v => { settings.NoAutoUpdate = !v; SaveSettings(); CheckUpdates(); });

            // The phone's card: its state and its one main action.
            var card = new Panel { Size = new Size(324, 156), Margin = new Padding(18, 14, 18, 0), BackColor = Color.White, BorderStyle = BorderStyle.FixedSingle };
            card.Controls.Add(new Label { Text = "My phone", Font = new Font("Segoe UI Semibold", 11f), ForeColor = Brand.Navy, Location = new Point(12, 10), AutoSize = true });
            links = new IconRow { Location = new Point(12, 38), Size = new Size(298, 24), ForeColor = Brand.Muted };
            health = new IconRow { Location = new Point(12, 62), Size = new Size(298, 44), ForeColor = Brand.Muted };
            var openBtn = new Button { Text = "Open phone", Location = new Point(12, 108), Size = new Size(298, 38) };
            openBtn.Click += (s, e) => Run(phone.ConnectAuto);
            card.Controls.AddRange(new Control[] { links, health, openBtn });
            status = new Label { Size = new Size(324, 48), Margin = new Padding(18, 8, 18, 0), Visible = false };
            updateButton = new Button { Size = new Size(324, 38), Margin = new Padding(18, 0, 18, 6), Visible = false };
            updateButton.Click += (s, e) => Run(InstallUpdate);
            moreBtn = new Button { Text = "Phone tools and settings  \u25B8", Size = new Size(324, 34), Margin = new Padding(18, 4, 18, 4) };
            moreBtn.Click += (s, e) =>
            {
                tools.Visible = !tools.Visible;
                moreBtn.Text = "Phone tools and settings  " + (tools.Visible ? "\u25BE" : "\u25B8");
                Fit();
            };
            var shareBtn = new Button { Text = "Share this screen with my devices", Size = new Size(324, 34), Margin = new Padding(18, 8, 18, 0) };
            shareBtn.Click += (s, e) =>
            {
                if (!ShareScreen.AllowThroughFirewall()) { SetStatus("Not shared: Windows needs your OK to let your Tailscale devices in."); return; }
                System.Diagnostics.Process.Start(Application.ExecutablePath, "--share");
                // Start with Windows too, so your devices can connect without anyone touching this computer.
                using (var run = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                    run.SetValue("DaelinkShare", "\"" + Application.ExecutablePath + "\" --share");
                SetStatus("Sharing this screen. Stop it from the second Daelink icon by the clock.");
            };
            var otherBtn = new Button { Text = "Add or remove phones  \u25BE", Size = new Size(324, 34), Margin = new Padding(18, 4, 18, 0) };
            otherBtn.Click += (s, e) =>
            {
                var list = new ContextMenuStrip();
                OtherPhones.FillMenu(list.Items, OpenOther, SetStatus);
                list.Closed += (s2, e2) => BeginInvoke(new Action(FillPhones));
                list.Show(otherBtn, 0, otherBtn.Height);
            };
            body.Controls.AddRange(new Control[] { card, phonesBox, moreBtn, shareBtn, otherBtn, laptopsBox, status, updateButton });
            FillPhones();

            trayPc = new ToolStripMenuItem("This PC", null, (s, e) => rbPc.Checked = true);
            trayPhone = new ToolStripMenuItem("The phone", null, (s, e) => rbPhone.Checked = true);
            var menu = new ContextMenuStrip();
            menu.Items.Add("Open Daelink", null, (s, e) => ShowPanel(false));
            menu.Items.Add("Connect", null, (s, e) => ShowPanel(true));
            menu.Items.Add("Show/hide phone (Ctrl+Alt+P)", null, (s, e) => TogglePhone(fromClick: true));
            menu.Items.Add("Transfer files...", null, (s, e) => OpenTransfer(null));
            var others = new ToolStripMenuItem("Other phones");
            Action fill = () => OtherPhones.FillMenu(others.DropDownItems, OpenOther, SetStatus);
            fill(); // an empty submenu would have no arrow to open it
            others.DropDownOpening += (s, e) => fill();
            menu.Items.Add(others);
            menu.Items.Add(new ToolStripMenuItem("Sound plays on", null, trayPc, trayPhone));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Quit", null, (s, e) => Quit());
            menu.Opening += (s, e) => { trayPc.Checked = settings.Sound == "pc"; trayPhone.Checked = settings.Sound == "phone"; };
            tray = new NotifyIcon { Icon = Program.AppIcon, Text = "Daelink", ContextMenuStrip = menu, Visible = true };
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowPanel(false); };
            tray.BalloonTipClicked += (s, e) => { var p = balloonPkg; if (p != null) Run(() => phone.OpenApp(p)); };

            refresh.Tick += (s, e) => { if (!busy) RefreshInfo(); };
            var updates = new Timer { Interval = 4 * 3600 * 1000 };  // also while it only sits in the tray
            updates.Tick += (s, e) => CheckUpdates();
            updates.Start();
            refresh.Start();
            notices.Tick += (s, e) => PollNotices();
            notices.Start();

            Brand.Apply(body);
            AcceptDrops(this);
            Brand.Primary(openBtn);
            RenderLaptops();
        }

        Button AddButton(string text, int x, int y, int w, Action action)
        {
            var b = new Button { Text = text, Location = new Point(x, y), Size = new Size(w, 38) };
            b.Click += (s, e) => Run(action);
            tools.Controls.Add(b);
            return b;
        }

        void AddCheck(string text, int y, bool on, Action<bool> changed)
        {
            var c = new CheckBox { Text = text, Location = new Point(18, y), AutoSize = true, Checked = on };
            c.CheckedChanged += (s, e) => changed(c.Checked);
            tools.Controls.Add(c);
        }

        void SaveSettings()
        {
            try { settings.Save(); } catch (Exception ex) { SetStatus("Could not save the setting: " + ex.Message); }
        }

        /// <summary>Offers a newer PC app first, then a newer phone app.</summary>
        void CheckUpdates()
        {
            if (settings.NoUpdateCheck) { Offer(null, ""); return; }
            Task.Run(() =>
            {
                // Ask again sooner while there has been no answer.
                if (DateTime.UtcNow - releaseAsked > (release == null ? TimeSpan.FromMinutes(10) : TimeSpan.FromHours(6)))
                {
                    releaseAsked = DateTime.UtcNow;
                    release = Updater.Latest() ?? release;
                }
                var r = release;
                string target = null, label = "";
                try
                {
                    if (r != null && Updater.Newer(r.Version, Updater.Current))
                    {
                        if (r.Has(Updater.WindowsAsset)) { target = "laptop"; label = "Update Daelink to " + r.Version; }
                    }
                    else if (r != null && r.Has(Updater.ApkAsset))
                    {
                        var serial = Adb.AnyReady(mirror.Serial);
                        var old = serial == null ? null : Updater.PhoneVersion(serial);
                        if (old != null && Updater.Newer(r.Version, old)) { target = "phone"; label = "Update the phone app to " + r.Version; }
                    }
                }
                catch { }
                if (IsHandleCreated) BeginInvoke(new Action(() => Offer(target, label)));
            });
        }

        string autoTried;

        void Offer(string target, string label)
        {
            updateTarget = target;
            updateButton.Text = label;
            updateButton.Visible = target != null;
            if (target != null) Brand.Primary(updateButton);
            Fit();
            // Install by itself when nobody is using the phone window, once per version.
            var key = target + "|" + (release == null ? "" : release.Version);
            if (target != null && !settings.NoAutoUpdate && !busy && !mirror.IsOpen && key != autoTried) { autoTried = key; Run(InstallUpdate); }
        }

        /// <summary>Runs off the UI thread, from the update button.</summary>
        void InstallUpdate()
        {
            var r = release;
            try
            {
                if (updateTarget == "phone")
                {
                    var serial = Adb.AnyReady(mirror.Serial);
                    if (serial == null) { SetStatus("Connect the phone first, then update its app."); return; }
                    SetStatus("Updating the app on the phone...");
                    Updater.UpdatePhone(serial, r);
                    SetStatus("The phone app is now " + r.Version + ".");
                }
                else if (updateTarget == "laptop")
                {
                    SetStatus("Downloading Daelink " + r.Version + "...");
                    Updater.InstallPc(r);
                    SetStatus("Restarting Daelink...");
                    BeginInvoke(new Action(Quit));
                }
            }
            catch (UpdateException ex) { SetStatus(ex.Message); }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            // Ctrl+Alt+P anywhere: show or hide the phone window (MOD_ALT | MOD_CONTROL | MOD_NOREPEAT).
            RegisterHotKey(Handle, HotkeyId, 0x1 | 0x2 | 0x4000, (uint)Keys.P);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            UnregisterHotKey(Handle, HotkeyId);
            base.OnHandleDestroyed(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY && (int)m.WParam == HotkeyId) TogglePhone();
            base.WndProc(ref m);
        }

        /// <summary>Brings the phone window up, or tucks it away if it is already in front. Connects if it isn't open.</summary>
        /// <summary>
        /// Hotkey: hide the phone when it is in front, otherwise bring it to the front.
        /// Tray menu or panel button: they take the focus themselves, so hide whenever the phone is on screen.
        /// </summary>
        void TogglePhone(bool fromClick = false)
        {
            var h = mirror.Window;
            if (h == IntPtr.Zero) { ShowPanel(true); return; }
            bool shown = !IsIconic(h) && (fromClick || GetForegroundWindow() == h);
            if (shown) ShowWindow(h, 6 /* SW_MINIMIZE */);
            else { ShowWindow(h, 9 /* SW_RESTORE */); SetForegroundWindow(h); }
        }

        /// <summary>Show the panel; when connect is set and no phone window is open, find the phone too.</summary>
        public void ShowPanel(bool connect)
        {
            // The first time the panel is seen (also after a tray start) it finds the phone, like launching it does.
            CheckUpdates();
            bool firstTime = !connectedOnce;
            connectedOnce = true;
            if (!Visible) Show();
            WindowState = FormWindowState.Normal;
            Activate();
            if (NeedWelcome()) { BeginInvoke(new Action(Welcome)); return; }
            if ((connect || firstTime) && !mirror.IsOpen) Run(phone.ConnectAuto);
            else if (!busy) RefreshInfo();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (!connectedOnce)
            {
                connectedOnce = true; CheckUpdates();
                if (NeedWelcome()) BeginInvoke(new Action(Welcome)); else Run(phone.ConnectAuto);
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // The close button hides to the tray; Quit in the tray menu exits.
            if (!quitting && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; }
            base.OnFormClosing(e);
            // Any other close (Task Manager's End task, a raw WM_CLOSE) would leave a running process with no
            // panel and no tray icon, so quit properly instead.
            if (!e.Cancel && !quitting) Quit();
        }

        void Quit()
        {
            quitting = true;
            tray.Visible = false;
            mirror.Stop(); // otherwise the phone window outlives Daelink and the next start opens a second one
            Application.Exit();
        }

        void SetStatus(string text)
        {
            if (InvokeRequired) { BeginInvoke(new Action<string>(SetStatus), text); return; }
            status.Text = text;
            status.Visible = !string.IsNullOrEmpty(text);  // no empty gap under the phone card
            Fit();
            var tip = "Daelink: " + text;
            tray.Text = tip.Length > 63 ? tip.Substring(0, 60) + "..." : tip;
        }

        void Toast(string title, string text, string pkg)
        {
            balloonPkg = pkg;
            if (text.Length > 200) text = text.Substring(0, 197) + "...";
            tray.ShowBalloonTip(6000, title, text == "" ? " " : text, ToolTipIcon.None);
        }

        /// <summary>Runs a blocking phone action off the UI thread, one at a time, then brings the panel back.</summary>
        TransferForm transfer;

        /// <summary>Opens the Files window; dropped laptop files land in its "to phone" list.</summary>
        void OpenTransfer(string[] dropped)
        {
            if (transfer == null || transfer.IsDisposed) transfer = new TransferForm(() => Adb.AnyReady(mirror.Serial), settings);
            if (dropped != null) transfer.AddLocal(dropped);
            transfer.Show();
            transfer.WindowState = FormWindowState.Normal;
            transfer.Activate();
        }

        /// <summary>Drop files or folders anywhere on the panel to send them to the phone.</summary>
        void AcceptDrops(Control c)
        {
            c.AllowDrop = true;
            c.DragEnter += (s, e) => e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            c.DragDrop += (s, e) => OpenTransfer((string[])e.Data.GetData(DataFormats.FileDrop));
            foreach (Control child in c.Controls) AcceptDrops(child);
        }

        void SetButtons(Control root, bool on)
        {
            foreach (Control c in root.Controls)
            {
                if (c is Button && c != moreBtn) c.Enabled = on;
                else if (c is Panel) SetButtons(c, on);
            }
        }

        void FillPhones()
        {
            foreach (Control c in phonesBox.Controls.Cast<Control>().ToList()) { phonesBox.Controls.Remove(c); c.Dispose(); }
            foreach (var other in OtherPhones.Load())
            {
                var b = new Button { Text = "Open " + other.Name, Size = new Size(324, 38), Margin = new Padding(18, 8, 18, 0) };
                var phoneToOpen = other;
                b.Click += (s, e) => OpenOther(phoneToOpen);
                phonesBox.Controls.Add(b);
            }
            Brand.Apply(phonesBox);
            Fit();
        }

        /// <summary>
        /// Sizes the window to what is showing and never past the screen: the tools sit in a second column,
        /// and the main column scrolls if it still does not fit.
        /// </summary>
        void Fit()
        {
            var area = Screen.FromControl(this).WorkingArea;
            int chrome = Height - ClientSize.Height;
            body.PerformLayout();
            int bottom = 0;
            foreach (Control c in body.Controls)
                if (c.Visible || !IsHandleCreated) bottom = Math.Max(bottom, c.Bottom - body.AutoScrollPosition.Y + c.Margin.Bottom);
            int side = tools.Visible ? tools.Height : 0;
            int height = Math.Min(area.Height - chrome, 64 + Math.Max(bottom, side) + 12);
            int width = 360 + (64 + bottom + 12 > height ? SystemInformation.VerticalScrollBarWidth : 0);
            body.Size = new Size(width, height - 64);
            tools.Location = new Point(width, 64);
            ClientSize = new Size(width + (tools.Visible ? 360 : 0), height);
            header.Width = ClientSize.Width;
            if (Visible && WindowState == FormWindowState.Normal)
                Location = new Point(Math.Max(area.Left, Math.Min(Left, area.Right - Width)), Math.Max(area.Top, Math.Min(Top, area.Bottom - Height)));
        }

        void OpenOther(OtherPhone other) => Run(() =>
            OtherPhones.Open(other, settings.Sound, m => BeginInvoke(new Action(() => SetStatus(m)))));

        void Run(Action action)
        {
            if (busy) { SetStatus("Still working on the last step..."); return; }
            busy = true;
            UseWaitCursor = true;
            SetButtons(body, false); SetButtons(tools, false);
            Task.Run(() =>
            {
                try { action(); }
                catch (Exception ex) { SetStatus("Something went wrong: " + ex.Message); }
                string l = "", h = "";
                try { l = Net.Links(); h = phone.Health(); } catch { }
                return Tuple.Create(l, h);
            }).ContinueWith(t => BeginInvoke(new Action(() =>
            {
                busy = false;
                UseWaitCursor = false;
                SetButtons(body, true); SetButtons(tools, true);
                ShowInfo(t.Result.Item1, t.Result.Item2);
                if (Visible) { WindowState = FormWindowState.Normal; Activate(); }
            })));
        }

        void RefreshInfo()
        {
            Task.Run(() =>
            {
                try { return Tuple.Create(Net.Links(), phone.Health()); }
                catch { return Tuple.Create("", ""); }
            }).ContinueWith(t => BeginInvoke(new Action(() => ShowInfo(t.Result.Item1, t.Result.Item2))));
        }

        void ShowInfo(string l, string h)
        {
            if (l != "") links.Text = l;
            if (h == "") return;
            health.Text = h;
            bool hot = Phone.IsHot(h);
            health.ForeColor = hot ? Color.Firebrick : Brand.Muted;
            if (hot && DateTime.Now - lastHeatWarn > TimeSpan.FromMinutes(15))
            {
                lastHeatWarn = DateTime.Now;
                var t = Regex.Match(h, @"[\d.]+ °C").Value;
                Toast("Your phone is hot (" + t + ")", "Turn the phone screen off while mirroring, or take it off the charger for a while.", null);
            }
            var b = Regex.Match(h, @"Battery (\d+)%");
            if (b.Success && int.Parse(b.Groups[1].Value) <= 15 && DateTime.Now - lastBatteryWarn > TimeSpan.FromMinutes(30))
            {
                lastBatteryWarn = DateTime.Now;
                Toast("Phone battery " + b.Groups[1].Value + "%", "Plug the phone in soon.", null);
            }
        }

        /// <summary>Every few seconds: new phone notifications become Windows toasts; codes go to the clipboard.</summary>
        void PollNotices()
        {
            if (polling || busy || (settings.NoNotifications && settings.NoCodeCopy)) return;
            polling = true;
            Task.Run(() =>
            {
                try
                {
                    var serial = Adb.AnyReady(mirror.Serial);
                    return serial == null ? null : Notifier.Poll(serial);
                }
                catch { return null; }
            }).ContinueWith(t => BeginInvoke(new Action(() =>
            {
                polling = false;
                var fresh = t.Result;
                if (fresh == null) return;
                foreach (var n in fresh.Take(3))
                {
                    var app = Notifier.AppName(n.Package);
                    if (n.Code != null && !settings.NoCodeCopy)
                    {
                        try { Clipboard.SetText(n.Code); } catch { }
                        Toast((n.CodeKind == "M-Pesa" ? "M-Pesa code " : "Code ") + n.Code + " copied", app + ": " + n.Text, n.Package);
                    }
                    else if (!settings.NoNotifications)
                        Toast(app + (n.Title != "" ? " · " + n.Title : ""), n.Text, n.Package);
                }
            })));
        }

        void PairDialog()
        {
            using (var f = new Form
            {
                Text = "Connect by QR code", ClientSize = new Size(360, 580), FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterParent, MaximizeBox = false, MinimizeBox = false, Font = Font, TopMost = true,
            })
            {
                var help = new Label
                {
                    Location = new Point(14, 12), Size = new Size(332, 64),
                    Text = "Phone and PC on the same Wi-Fi. On the phone: Settings › Developer options › Wireless debugging › " +
                           "Pair device with QR code, then scan this. Android 11 or newer.",
                };
                var qr = Phone.NewQr();
                var picture = new PictureBox
                {
                    Location = new Point(70, 80), Size = new Size(220, 220), Image = QrImage(qr.Text),
                    SizeMode = PictureBoxSizeMode.CenterImage, BackColor = Color.White,
                };
                var or = new Label
                {
                    Location = new Point(14, 350), Size = new Size(332, 40),
                    Text = "Or choose \"Pair device with pairing code\" on the phone and type what it shows:",
                };
                var addr = new TextBox { Location = new Point(14, 414), Width = 332 };
                var code = new TextBox { Location = new Point(14, 480), Width = 160 };
                var l1 = new Label { Text = "IP address & port (e.g. 192.168.1.5:37123)", Location = new Point(14, 394), AutoSize = true };
                var l2 = new Label { Text = "Pairing code", Location = new Point(14, 460), AutoSize = true };
                var ok = new Button { Text = "Pair", Location = new Point(246, 534), Size = new Size(100, 32), DialogResult = DialogResult.OK };
                // The second code is for the camera: it opens the phone app's setup checklist.
                var setup = new Button { Location = new Point(14, 308), Size = new Size(332, 32), Text = "New phone? Show the setup code" };
                var firstHelp = help.Text;
                var showingSetup = false;
                setup.Click += (s, e) =>
                {
                    showingSetup = !showingSetup;
                    help.Text = showingSetup ? "Scan this with the phone's normal camera. It opens a checklist for the phone's settings." : firstHelp;
                    setup.Text = showingSetup ? "Back to the connect code" : "New phone? Show the setup code";
                    var old = picture.Image;
                    picture.Image = QrImage(showingSetup ? "https://daelink.daelus.co.ke/connect" : qr.Text);
                    old.Dispose();
                };
                f.Controls.Add(setup);
                f.Controls.AddRange(new Control[] { help, picture, or, l1, addr, l2, code, ok });
                f.AcceptButton = ok;
                f.BackColor = Brand.Ivory;
                Brand.Apply(f);
                Brand.Primary(ok);
                // Wait for the scan while the window is open, and close it once the phone is connected.
                var closed = false;
                f.Shown += (s, e) => Task.Run(() =>
                {
                    try
                    {
                        if (phone.PairQr(qr.Name, qr.Password, () => System.Threading.Volatile.Read(ref closed)) && !System.Threading.Volatile.Read(ref closed))
                            f.BeginInvoke(new Action(f.Close));
                    }
                    catch (Exception ex) { SetStatus("Something went wrong: " + ex.Message); }
                });
                var result = f.ShowDialog(this);
                System.Threading.Volatile.Write(ref closed, true);
                picture.Image.Dispose();
                if (result != DialogResult.OK) return;
                string a = addr.Text.Trim(), c = code.Text.Trim();
                if (!Regex.IsMatch(a, @"^[\d.]+:\d+$") || !Regex.IsMatch(c, @"^\d{6}$"))
                {
                    SetStatus("Type the IP address:port and the 6-digit code exactly as the phone shows them.");
                    return;
                }
                Run(() => phone.PairWifi(a, c));
            }
        }

        // Black on white with the quiet zone scanners need.
        static Bitmap QrImage(string text, int scale = 6, int quiet = 4)
        {
            var qr = QrCode.EncodeText(text, QrCode.Ecc.Medium);
            var side = (qr.Size + 2 * quiet) * scale;
            var image = new Bitmap(side, side);
            using (var g = Graphics.FromImage(image))
            {
                g.Clear(Color.White);
                for (var y = 0; y < qr.Size; y++)
                    for (var x = 0; x < qr.Size; x++)
                        if (qr.GetModule(x, y))
                            g.FillRectangle(Brushes.Black, (x + quiet) * scale, (y + quiet) * scale, scale, scale);
            }
            return image;
        }

        void SetSound(string where)
        {
            if (where == settings.Sound) return;
            settings.Sound = where;
            SaveSettings();
            var label = where == "pc" ? "PC" : "phone";
            var serial = mirror.Serial;
            if (mirror.IsOpen && serial != null)
            {
                // scrcpy picks audio at start-up, so reopen the window with the new setting.
                Run(() =>
                {
                    mirror.Stop();
                    mirror.Start(serial);
                    SetStatus("Phone sound now plays on the " + label + ".");
                });
            }
            else SetStatus("Phone sound now plays on the " + label + ".");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { tray.Dispose(); refresh.Dispose(); notices.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
