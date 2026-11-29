using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Daelink
{
    sealed class MainForm : Form
    {
        readonly Settings settings = Settings.Load();
        readonly Mirror mirror;
        readonly Phone phone;
        readonly NotifyIcon tray;
        readonly Label status, links, health;
        readonly RadioButton rbPc, rbPhone;
        readonly ToolStripMenuItem trayPc, trayPhone;
        readonly Timer refresh = new Timer { Interval = 60000 };
        bool busy, quitting, connectedOnce;

        public MainForm()
        {
            mirror = new Mirror(settings, SetStatus);
            phone = new Phone(mirror, SetStatus);

            Text = "Daelink";
            Icon = Program.AppIcon;
            ClientSize = new Size(360, 424);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            Font = new Font("Segoe UI", 10);
            TopMost = true;

            AddButton("Connect by cable", 14, () => phone.ConnectCable());
            AddButton("Connect by Wi-Fi", 58, () => phone.ConnectWifi());
            AddButton("Check / fix the connection", 102, phone.Reset);
            AddButton("Turn on USB tethering", 146, phone.TurnOnUsbTether);

            var sound = new GroupBox { Text = "Phone sound plays on", Location = new Point(18, 190), Size = new Size(324, 52) };
            rbPc = new RadioButton { Text = "This PC", Location = new Point(14, 20), AutoSize = true, Checked = settings.Sound == "pc" };
            rbPhone = new RadioButton { Text = "The phone", Location = new Point(150, 20), AutoSize = true, Checked = settings.Sound == "phone" };
            rbPc.CheckedChanged += (s, e) => { if (rbPc.Checked) SetSound("pc"); };
            rbPhone.CheckedChanged += (s, e) => { if (rbPhone.Checked) SetSound("phone"); };
            sound.Controls.AddRange(new Control[] { rbPc, rbPhone });
            Controls.Add(sound);

            var startup = new CheckBox { Text = "Start with Windows (in the tray)", Location = new Point(18, 250), AutoSize = true, Checked = Settings.StartWithWindows };
            startup.CheckedChanged += (s, e) =>
            {
                try { Settings.StartWithWindows = startup.Checked; }
                catch (Exception ex) { SetStatus("Could not change start-up: " + ex.Message); }
            };
            Controls.Add(startup);

            links = new Label { Location = new Point(18, 280), Size = new Size(324, 22), ForeColor = SystemColors.GrayText };
            health = new Label { Location = new Point(18, 302), Size = new Size(324, 44), ForeColor = SystemColors.GrayText };
            status = new Label { Location = new Point(18, 348), Size = new Size(324, 68) };
            Controls.AddRange(new Control[] { links, health, status });

            trayPc = new ToolStripMenuItem("This PC", null, (s, e) => rbPc.Checked = true);
            trayPhone = new ToolStripMenuItem("The phone", null, (s, e) => rbPhone.Checked = true);
            var menu = new ContextMenuStrip();
            menu.Items.Add("Open Daelink", null, (s, e) => ShowPanel(false));
            menu.Items.Add("Connect", null, (s, e) => ShowPanel(true));
            menu.Items.Add(new ToolStripMenuItem("Sound plays on", null, trayPc, trayPhone));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Quit", null, (s, e) => Quit());
            menu.Opening += (s, e) => { trayPc.Checked = settings.Sound == "pc"; trayPhone.Checked = settings.Sound == "phone"; };
            tray = new NotifyIcon { Icon = Program.AppIcon, Text = "Daelink", ContextMenuStrip = menu, Visible = true };
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowPanel(false); };

            refresh.Tick += (s, e) => { if (!busy && Visible) RefreshInfo(); };
            refresh.Start();
        }

        void AddButton(string text, int y, Action action)
        {
            var b = new Button { Text = text, Location = new Point(18, y), Size = new Size(324, 38) };
            b.Click += (s, e) => Run(action);
            Controls.Add(b);
        }

        /// <summary>Show the panel; when connect is set and no phone window is open, find the phone too.</summary>
        public void ShowPanel(bool connect)
        {
            // The first time the panel is seen (also after a tray start) it finds the phone, like launching it does.
            bool firstTime = !connectedOnce;
            connectedOnce = true;
            if (!Visible) Show();
            WindowState = FormWindowState.Normal;
            Activate();
            if ((connect || firstTime) && !mirror.IsOpen) Run(phone.ConnectAuto);
            else if (!busy) RefreshInfo();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (!connectedOnce) { connectedOnce = true; Run(phone.ConnectAuto); }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // The close button hides to the tray; Quit in the tray menu exits.
            if (!quitting && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; }
            base.OnFormClosing(e);
        }

        void Quit()
        {
            quitting = true;
            tray.Visible = false;
            Application.Exit();
        }

        void SetStatus(string text)
        {
            if (InvokeRequired) { BeginInvoke(new Action<string>(SetStatus), text); return; }
            status.Text = text;
            var tip = "Daelink: " + text;
            tray.Text = tip.Length > 63 ? tip.Substring(0, 60) + "..." : tip;
        }

        /// <summary>Runs a blocking phone action off the UI thread, one at a time, then brings the panel back.</summary>
        void Run(Action action)
        {
            if (busy) { SetStatus("Still working on the last step..."); return; }
            busy = true;
            UseWaitCursor = true;
            foreach (Control c in Controls) if (c is Button) c.Enabled = false;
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
                foreach (Control c in Controls) if (c is Button) c.Enabled = true;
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
            if (h != "")
            {
                health.Text = h;
                health.ForeColor = Phone.IsHot(h) ? Color.Firebrick : SystemColors.GrayText;
            }
        }

        void SetSound(string where)
        {
            if (where == settings.Sound) return;
            settings.Sound = where;
            try { settings.Save(); } catch (Exception ex) { SetStatus("Could not save the setting: " + ex.Message); }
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
            if (disposing) { tray.Dispose(); refresh.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
