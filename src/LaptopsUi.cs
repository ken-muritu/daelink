using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Daelink
{
    // The "Other laptops" half of the panel: one card per paired laptop, the add dialog and the first-run welcome.
    // Mirrors linux/daelink/app.py (render_devices, add_laptop_dialog, welcome).
    sealed partial class MainForm
    {
        readonly FlowLayoutPanel laptopsBox = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(360, 0), Margin = Padding.Empty,
        };

        FlowLayoutPanel NewCard(string title, string stateText, out Label state, out FlowLayoutPanel actions)
        {
            var card = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(324, 0), MaximumSize = new Size(324, 0), Margin = new Padding(18, 8, 18, 0),
                Padding = new Padding(10), BackColor = Color.White, BorderStyle = BorderStyle.FixedSingle,
            };
            card.Controls.Add(new Label { Text = title, Font = new Font("Segoe UI Semibold", 11f), ForeColor = Brand.Navy, AutoSize = true });
            state = new Label { Text = stateText, ForeColor = Brand.Muted, AutoSize = true, MaximumSize = new Size(296, 0), Margin = new Padding(3, 2, 3, 6) };
            card.Controls.Add(state);
            actions = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, WrapContents = true, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty, MaximumSize = new Size(300, 0) };
            card.Controls.Add(actions);
            return card;
        }

        static void FillActions(FlowLayoutPanel row, IEnumerable<Tuple<string, Action, bool>> acts)
        {
            foreach (Control c in row.Controls.Cast<Control>().ToList()) { row.Controls.Remove(c); c.Dispose(); }
            foreach (var a in acts)
            {
                var b = new Button { Text = a.Item1, Size = new Size(94, 34), Margin = new Padding(0, 0, 6, 0) };
                var run = a.Item2;
                b.Click += (s, e) => run();
                row.Controls.Add(b);
            }
            Brand.Apply(row);
            foreach (Button b in row.Controls.OfType<Button>().Zip(acts, (b, a) => a.Item3 ? b : null).Where(b => b != null)) Brand.Primary(b);
        }

        /// <summary>Where Desktop plays sound, and whether it sends this laptop's microphone. Used the next time it opens.</summary>
        static void AddDesktopOptions(FlowLayoutPanel row, Laptop item)
        {
            var sound = new Button { Size = new Size(144, 34), Margin = new Padding(0, 6, 6, 0) };
            var mic = new Button { Size = new Size(94, 34), Margin = new Padding(0, 6, 0, 0) };
            Action show = () => { sound.Text = "Sound: " + Laptops.SoundLabel(item); mic.Text = "Mic: " + (item.Mic ? "On" : "Off"); };
            sound.Click += (s, e) => { Laptops.NextSound(item); show(); };
            mic.Click += (s, e) => { Laptops.ToggleMic(item); show(); };
            show();
            row.SetFlowBreak(row.Controls[row.Controls.Count - 1], true);
            row.Controls.Add(sound);
            row.Controls.Add(mic);
            Brand.Apply(row);
        }

        void RenderLaptops()
        {
            foreach (Control c in laptopsBox.Controls.Cast<Control>().ToList()) { laptopsBox.Controls.Remove(c); c.Dispose(); }
            // A card saved for this laptop itself (before Add refused one) has nothing to connect to, so it is not shown.
            foreach (var item in Laptops.Load().Where(x => !Laptops.IsThisLaptop(x.Host)))
            {
                var it = item;
                Action gone = () => { Laptops.Remove(it.Name); RenderLaptops(); };
                Label state; FlowLayoutPanel row;
                var card = NewCard(it.Name, "Checking...", out state, out row);
                laptopsBox.Controls.Add(card);
                FillActions(row, new[] { Tuple.Create("Remove", gone, false) });
                var st = state; var rw = row; var cd = card;
                Task.Run(() => Laptops.Check(it)).ContinueWith(t => BeginInvoke(new Action(() =>
                {
                    if (cd.IsDisposed || t.IsFaulted) return;
                    var res = t.Result;
                    string text;
                    var acts = new List<Tuple<string, Action, bool>>();
                    if (res.Count == 1) text = "\u2717 " + res[0].Item2;
                    else if (!res[1].Item1) text = "\u2717 " + res[1].Item2;
                    else text = res[2].Item1 || res[3].Item1 ? "\u2713 Ready" : "\u2713 Terminal only. To see its screen, click Share this screen in Daelink there.";
                    if (!res[0].Item1 || (!res[1].Item1 && res[1].Item2 != Laptops.Refused)) acts.Add(Tuple.Create("Try again", (Action)RenderLaptops, true));
                    else if (!res[1].Item1) acts.Add(Tuple.Create("Set up again", (Action)(() => AddLaptopDialog(it)), true));
                    else
                    {
                        if (res[3].Item1) acts.Add(Tuple.Create("Screen", (Action)(() => LaptopDo(Laptops.OpenScreen, it)), true));
                        if (res[3].Item1) acts.Add(Tuple.Create("Keyboard", (Action)(() => LaptopDo(Laptops.ShareKeys, it)), false));
                        if (res[2].Item1) acts.Add(Tuple.Create("Desktop", (Action)(() => LaptopDo(Laptops.OpenDesktop, it)), !res[3].Item1));
                        acts.Add(Tuple.Create("Terminal", (Action)(() => LaptopDo(Laptops.OpenTerminal, it)), !res[2].Item1 && !res[3].Item1));
                    }
                    acts.Add(Tuple.Create("Remove", gone, false));
                    st.Text = text;
                    FillActions(rw, acts);
                    if (res.Count > 2 && res[1].Item1 && res[2].Item1) AddDesktopOptions(rw, it);
                    Fit();
                })));
            }
            RenderVmCard();
            var add = new Button { Text = "Add a Windows laptop...", Size = new Size(324, 34), Margin = new Padding(18, 8, 18, 0) };
            add.Click += (s, e) => AddLaptopDialog(null);
            laptopsBox.Controls.Add(add);
            Brand.Apply(laptopsBox);
            Fit();
        }

        void RenderVmCard()
        {
            var link = settings.VmControl;
            Label state; FlowLayoutPanel row;
            if (string.IsNullOrEmpty(link) || Vms.Parse(link) == null)
            {
                var c = NewCard("Azure VMs", "One tap to open and keep your four VMs connected.", out state, out row);
                laptopsBox.Controls.Add(c);
                FillActions(row, new[] { Tuple.Create("Set link...", (Action)VmLinkDialog, true) });
                return;
            }
            var card = NewCard("Azure VMs", "Checking...", out state, out row);
            laptopsBox.Controls.Add(card);
            FillActions(row, new[] { Tuple.Create("Change link", (Action)VmLinkDialog, false) });
            var st = state; var rw = row; var cd = card;
            Task.Run(() => Vms.Status(link)).ContinueWith(t => BeginInvoke(new Action(() =>
            {
                if (cd.IsDisposed) return;
                var acts = new List<Tuple<string, Action, bool>>();
                if (t.IsFaulted)
                {
                    var ex = t.Exception.GetBaseException();
                    st.Text = "\u2717 " + ex.Message;
                    acts.Add(Tuple.Create("Try again", (Action)RenderLaptops, true));
                    acts.Add(Tuple.Create("Change link", (Action)VmLinkDialog, false));
                }
                else
                {
                    var res = t.Result;
                    st.Text = (res.Vms.All(v => v.Up) ? "\u2713 " : "\u2717 ") + Vms.Summary(res);
                    acts.Add(Tuple.Create("Open all", (Action)(() => VmDo(() => Vms.OpenAll(link), "Opening the VMs...")), true));
                    foreach (var v in res.Vms.Where(v => !v.Up))
                    {
                        var name = v.Name;
                        acts.Add(Tuple.Create("Reconnect " + name, (Action)(() => VmDo(() => Vms.Reconnect(link, name), "Reconnecting...")), false));
                    }
                    var pause = !res.Paused;
                    acts.Add(Tuple.Create(res.Paused ? "Resume watchdog" : "Pause watchdog", (Action)(() => VmDo(() => Vms.SetPaused(link, pause), "Done.")), false));
                    acts.Add(Tuple.Create("Open page", (Action)(() => System.Diagnostics.Process.Start(Vms.PageUrl(link))), false));
                    acts.Add(Tuple.Create("Refresh", (Action)RenderLaptops, false));
                }
                FillActions(rw, acts);
                Fit();
            })));
        }

        void VmDo(Action work, string message)
        {
            SetStatus(message);
            Task.Run(work).ContinueWith(t => BeginInvoke(new Action(() =>
            {
                if (t.IsFaulted) { SetStatus(t.Exception.GetBaseException().Message); return; }
                var timer = new System.Windows.Forms.Timer { Interval = 5000 };
                timer.Tick += (s, e) => { timer.Stop(); timer.Dispose(); if (!IsDisposed) RenderLaptops(); };
                timer.Start();
            })));
        }

        void VmLinkDialog()
        {
            var text = Microsoft.VisualBasic.Interaction.InputBox(
                "Paste the VM control link (it looks like http://100.x.x.x:8765/?t=...). It stays on this laptop and works only on your Tailscale network. Leave it empty to remove it.",
                "Azure VMs link", settings.VmControl ?? "").Trim();
            if (text == (settings.VmControl ?? "")) return;
            if (text.Length > 0 && Vms.Parse(text) == null) { SetStatus("That is not a VM control link."); return; }
            settings.VmControl = text.Length == 0 ? null : text;
            SaveSettings();
            RenderLaptops();
        }

        void LaptopDo(Action<Laptop> fn, Laptop item)
        {
            Task.Run(() =>
            {
                try { fn(item); }
                catch (Exception ex) when (ex is InvalidOperationException || ex is IOException || ex is System.ComponentModel.Win32Exception)
                { SetStatus(ex.Message); }
            });
        }

        void AddLaptopDialog(Laptop prefill)
        {
            SetStatus("Looking for your Tailscale devices...");
            Task.Run(Laptops.Tailscale).ContinueWith(t => BeginInvoke(new Action(() => ShowAddDialog(t.IsFaulted ? new TailscaleState() : t.Result, prefill))));
        }

        static Label Wrap(string text, bool bold = false) => new Label
        {
            Text = text, AutoSize = true, MaximumSize = new Size(340, 0), Margin = new Padding(0, 0, 0, 8),
            Font = bold ? new Font("Segoe UI Semibold", 10f) : null,
        };

        void ShowAddDialog(TailscaleState ts, Laptop prefill)
        {
            SetStatus("");
            var d = new Form
            {
                Text = "Add a Windows laptop", Owner = this, StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false, BackColor = Brand.Ivory, Font = new Font("Segoe UI", 10),
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, TopMost = true,
            };
            var box = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(16) };
            d.Controls.Add(box);
            if (!ts.SignedIn)
            {
                box.Controls.Add(Wrap("First, set up the private link on this laptop (it is how your laptops find each other, from any network). " +
                    "Tailscale's page or sign-in opens. Come back here when it says you are connected."));
                var link = new Button { Text = "Set up the private link", Size = new Size(340, 36) };
                link.Click += (s, e) => { try { Laptops.SetupLink(); } catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException) { SetStatus(ex.Message); } };
                box.Controls.Add(link);
                box.Controls.Add(Wrap("Then close this and choose Add again."));
                Brand.Apply(box);
                Brand.Primary(link);
                d.Show();
                return;
            }
            box.Controls.Add(Wrap("1. On the Windows laptop install Tailscale (tailscale.com/download) and sign in with the same account."));
            box.Controls.Add(Wrap("2. Which laptop is it?", true));
            var addr = new TextBox { Width = 340, Text = prefill != null ? prefill.Host : "" };
            var user = new TextBox { Width = 340, Text = prefill != null ? prefill.User : "" };
            foreach (var p in Laptops.WindowsPeers(ts))
            {
                var peer = p;
                var b = new Button { Text = peer.Name + "  (" + peer.Ip + ")" + (peer.Online ? "" : "  - offline"), Size = new Size(340, 32) };
                b.Click += (s, e) => addr.Text = peer.Ip;
                box.Controls.Add(b);
            }
            box.Controls.Add(Wrap("Tailscale address, e.g. 100.64.0.2"));
            box.Controls.Add(addr);
            box.Controls.Add(Wrap("Windows user name (the folder name under C:\\Users)"));
            box.Controls.Add(user);
            var show = new Button { Text = "3. Show the setup line", Size = new Size(340, 36) };
            var line = new TextBox { Width = 340, Height = 64, Multiline = true, WordWrap = true, ReadOnly = true };
            var reveal = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty, Visible = false };
            var copy = new Button { Text = "Copy the line", Size = new Size(340, 32) };
            reveal.Controls.Add(line);
            reveal.Controls.Add(copy);
            var help = Wrap("");
            box.Controls.Add(show);
            box.Controls.Add(reveal);
            box.Controls.Add(help);
            Brand.Apply(box);
            Brand.Primary(show);

            Laptops.SetupServer srv = null;
            bool closed = false;
            show.Click += (s, e) =>
            {
                string host = addr.Text.Trim(), u = user.Text.Trim();
                if (!Laptops.Valid(host, u)) { help.Text = "Fill in the address and the Windows user name first."; return; }
                if (Laptops.IsThisLaptop(host)) { help.Text = "That is the laptop you are on. Use the other laptop's address."; return; }
                try { srv = new Laptops.SetupServer(ts.Ip, Laptops.EnsureKey()); }
                catch (Exception ex) when (ex is InvalidOperationException || ex is IOException || ex is System.Net.Sockets.SocketException || ex is ArgumentException)
                { help.Text = ex.Message; return; }
                show.Visible = false;
                line.Text = srv.Line();
                reveal.Visible = true;
                help.Text = "On the Windows laptop: Start menu, type PowerShell, right-click it, Run as administrator. " +
                            "Paste the line, press Enter. This window finishes by itself when it works.";
                var peer = ts.Peers.FirstOrDefault(p => p.Ip == host);
                var item = new Laptop { Name = peer != null ? peer.Name : host, User = u, Host = host };
                Task.Run(() =>
                {
                    var end = DateTime.UtcNow.AddSeconds(900);
                    while (!closed && DateTime.UtcNow < end)
                    {
                        if (Laptops.CanLogin(item))
                        {
                            Laptops.Add(item.Name, u, host);
                            BeginInvoke(new Action(() => { d.Close(); RenderLaptops(); }));
                            return;
                        }
                        Thread.Sleep(3000);
                    }
                });
            };
            copy.Click += (s, e) => { try { Clipboard.SetText(line.Text); copy.Text = "Copied"; } catch (System.Runtime.InteropServices.ExternalException) { } };
            d.FormClosed += (s, e) => { closed = true; if (srv != null) srv.Dispose(); };
            d.Show();
        }

        bool NeedWelcome() => !settings.Welcomed;

        /// <summary>First run: one question, then straight into the right flow.</summary>
        void Welcome()
        {
            var d = new Form
            {
                Text = "Welcome to Daelink", Owner = this, StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false, BackColor = Brand.Ivory, Font = new Font("Segoe UI", 10),
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, TopMost = true,
            };
            var box = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(16) };
            d.Controls.Add(box);
            box.Controls.Add(Wrap("What do you want to link first?", true));
            box.Controls.Add(Wrap("Daelink puts your phone and your other laptops in one place. You can add more devices any time."));
            Action done = () => { settings.Welcomed = true; SaveSettings(); };
            Action<Action> choose = fn => { done(); d.Close(); fn(); };
            var phoneBtn = new Button { Text = "My phone", Size = new Size(340, 38) };
            phoneBtn.Click += (s, e) => choose(() => Run(phone.ConnectAuto));
            var lap = new Button { Text = "A Windows laptop", Size = new Size(340, 38) };
            lap.Click += (s, e) => choose(() => AddLaptopDialog(null));
            var skip = new Button { Text = "Not now", Size = new Size(340, 38) };
            skip.Click += (s, e) => choose(() => { });
            box.Controls.AddRange(new Control[] { phoneBtn, lap, skip });
            Brand.Apply(box);
            Brand.Primary(phoneBtn);
            d.FormClosing += (s, e) => done();
            d.Show();
        }
    }
}
