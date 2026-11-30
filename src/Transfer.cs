using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Daelink
{
    /// <summary>
    /// A file manager for the phone, modelled on Windows 11 File Explorer: places, an address bar, back/forward/up,
    /// search as you type (Enter searches subfolders or the whole phone), type filters, details or thumbnail view,
    /// a preview pane, sorting, rename/delete/new folder, drag and Ctrl+C out, drop and Ctrl+V in.
    /// Copy or move both ways; a move removes the original only after the copy is checked by size
    /// (phone files are deleted, laptop files go to the Recycle Bin). Nothing goes through the internet.
    /// </summary>
    sealed class TransferForm : Form
    {
        const string Root = "/storage/emulated/0";
        const int Hours6 = 6 * 3600 * 1000;
        const int ThumbPx = 96;
        const long ThumbMaxBytes = 40L * 1024 * 1024, PreviewMaxBytes = 80L * 1024 * 1024;
        const string Prune = "\\( -path '*/Android/data' -o -path '*/Android/obb' -o -path '*/Media/*/Private' -o -name '.*' \\) -prune -o ";
        const string StatFmt = " -exec stat -c '%F|%Y|%s|%n' {} + 2>/dev/null";

        static readonly string[][] Places =
        {
            new[] { "Recent", "*recent" },
            new[] { "Camera", "DCIM/Camera" },
            new[] { "Screenshots", "DCIM/Screenshots" },
            new[] { "Downloads", "Download" },
            new[] { "Documents", "Documents" },
            new[] { "WhatsApp images", "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Images" },
            new[] { "WhatsApp video", "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Video" },
            new[] { "WhatsApp documents", "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Documents" },
            new[] { "Saved WhatsApp", "Pictures/WhatsApp" },
            new[] { "Recordings", "Recordings" },
            new[] { "Music", "Music" },
            new[] { "Movies", "Movies" },
            new[] { "Pictures", "Pictures" },
            new[] { "Phone storage", "" },
        };
        static readonly string[] SendPlaces = { "Download", "Documents", "Pictures/Daelink", "Movies", "Music" };

        static readonly string[] Photo = { ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".heic", ".heif" };
        static readonly string[] Video = { ".mp4", ".mkv", ".3gp", ".mov", ".webm", ".avi" };
        static readonly string[] Audio = { ".mp3", ".m4a", ".aac", ".ogg", ".opus", ".wav", ".flac", ".amr" };
        static readonly string[] Docs = { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".csv", ".md", ".odt", ".rtf", ".epub", ".vcf" };
        static readonly string[] Apk = { ".apk" };
        static readonly string[] TextExt = { ".txt", ".md", ".json", ".csv", ".log", ".xml", ".html", ".css", ".js", ".py", ".cs", ".java", ".kt", ".ini", ".cfg", ".yaml", ".yml", ".srt", ".vcf" };
        static readonly string[] Types = { "All types", "Photos", "Videos", "Audio", "Documents", "APKs" };
        static string[] TypeExts(int i) => i == 1 ? Photo : i == 2 ? Video : i == 3 ? Audio : i == 4 ? Docs : i == 5 ? Apk : null;

        sealed class Entry { public string Path; public bool Dir; public long Size; public long Secs; public DateTime Time; public string Ext; }
        sealed class Local { public string File; public string Sub; public long Size; }

        readonly Func<string> findSerial;
        readonly Settings settings;
        readonly TabControl tabs = new TabControl { Location = new Point(10, 10), Size = new Size(1020, 530), Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right };
        readonly TabPage fromTab = new TabPage("Phone  →  laptop"), toTab = new TabPage("Laptop  →  phone");

        // From phone
        readonly ComboBox place = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(114, 10), Size = new Size(150, 26) };
        readonly TextBox address = new TextBox { Location = new Point(270, 10), Size = new Size(372, 26), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
        readonly TextBox search = new TextBox { Location = new Point(648, 10), Size = new Size(250, 26), Anchor = AnchorStyles.Top | AnchorStyles.Right };
        readonly CheckBox wholePhone = new CheckBox { Text = "Whole phone", Location = new Point(906, 12), AutoSize = true, Anchor = AnchorStyles.Top | AnchorStyles.Right };
        readonly ComboBox typeFilter = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(8, 46), Size = new Size(130, 26) };
        readonly ComboBox viewMode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(144, 46), Size = new Size(130, 26) };
        readonly CheckBox previewOn = new CheckBox { Text = "Preview pane", Location = new Point(284, 49), AutoSize = true };
        readonly Label pickInfo = new Label { Location = new Point(660, 50), Size = new Size(344, 20), ForeColor = Brand.Muted, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, TextAlign = ContentAlignment.TopRight };
        readonly ListView phoneList = NewList(new Point(8, 80), new Size(690, 300), "Name", 300, "Size", 80, "Date modified", 140, "Folder", 150);
        readonly TextBox saveTo = new TextBox { Location = new Point(74, 392), Size = new Size(830, 26), Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right };
        readonly RadioButton pullCopy = new RadioButton { Text = "Copy", Location = new Point(8, 434), AutoSize = true, Checked = true, Anchor = AnchorStyles.Bottom | AnchorStyles.Left };
        readonly RadioButton pullMove = new RadioButton { Text = "Move", Location = new Point(76, 434), AutoSize = true, Anchor = AnchorStyles.Bottom | AnchorStyles.Left };
        readonly CheckBox openWhenDone = new CheckBox { Text = "Open the folder when done", Location = new Point(150, 434), AutoSize = true, Checked = true, Anchor = AnchorStyles.Bottom | AnchorStyles.Left };
        readonly Button pullGo = new Button { Text = "Copy to laptop", Location = new Point(846, 426), Size = new Size(158, 38), Anchor = AnchorStyles.Bottom | AnchorStyles.Right };

        // To phone
        readonly ListView pcList = NewList(new Point(8, 46), new Size(690, 334), "Name", 280, "Size", 80, "From", 300);
        readonly ComboBox sendTo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDown, Location = new Point(74, 392), Size = new Size(300, 26), Anchor = AnchorStyles.Bottom | AnchorStyles.Left };
        readonly RadioButton pushCopy = new RadioButton { Text = "Copy", Location = new Point(8, 434), AutoSize = true, Checked = true, Anchor = AnchorStyles.Bottom | AnchorStyles.Left };
        readonly RadioButton pushMove = new RadioButton { Text = "Move", Location = new Point(76, 434), AutoSize = true, Anchor = AnchorStyles.Bottom | AnchorStyles.Left };
        readonly Button pushGo = new Button { Text = "Send to phone", Location = new Point(846, 426), Size = new Size(158, 38), Anchor = AnchorStyles.Bottom | AnchorStyles.Right };

        // Preview pane (moves between the two tabs)
        readonly Panel preview = new Panel { Location = new Point(704, 80), Size = new Size(300, 300), Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Right, BackColor = Color.White, BorderStyle = BorderStyle.FixedSingle };
        readonly PictureBox previewImage = new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.White };
        readonly TextBox previewText = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Visible = false, BackColor = Color.White, Font = new Font("Consolas", 9f), BorderStyle = BorderStyle.None };
        readonly Label previewInfo = new Label { Dock = DockStyle.Bottom, Height = 92, Padding = new Padding(8, 6, 8, 0), BackColor = Brand.Ivory };
        readonly Button previewOpen = new Button { Dock = DockStyle.Bottom, Height = 32, Text = "Open on this laptop", Visible = false };

        readonly ProgressBar bar = new ProgressBar { Location = new Point(10, 552), Size = new Size(896, 20), Maximum = 1000, Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right };
        readonly Button cancel = new Button { Text = "Stop", Location = new Point(916, 548), Size = new Size(114, 30), Enabled = false, Anchor = AnchorStyles.Bottom | AnchorStyles.Right };
        readonly Label state = new Label { Location = new Point(10, 580), Size = new Size(1020, 50), Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right };

        readonly ImageList large = new ImageList { ColorDepth = ColorDepth.Depth32Bit, ImageSize = new Size(ThumbPx, ThumbPx) };
        readonly System.Windows.Forms.Timer previewTimer = new System.Windows.Forms.Timer { Interval = 220 };
        readonly Dictionary<string, List<Entry>> listCache = new Dictionary<string, List<Entry>>();
        readonly Dictionary<string, ListViewItem> itemByPath = new Dictionary<string, ListViewItem>();
        readonly HashSet<string> ticked = new HashSet<string>();
        readonly Stack<string> back = new Stack<string>(), forward = new Stack<string>();
        static readonly string ThumbDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Daelink", "thumbs");
        static readonly string PreviewDir = Path.Combine(Path.GetTempPath(), "Daelink-preview");

        List<Entry> entries = new List<Entry>();
        string cwd = Root, sdRoot, view = "", serialCache;
        DateTime serialAt;
        int sortCol = 2, gen;
        bool sortAsc, rendering, results;
        volatile bool cancelled;
        bool running;

        public TransferForm(Func<string> findSerial, Settings settings)
        {
            this.findSerial = findSerial;
            this.settings = settings;
            Text = "Daelink · Files";
            Icon = Program.AppIcon;
            Font = new Font("Segoe UI", 9.5f);
            BackColor = Brand.Ivory;
            ClientSize = new Size(1040, 640);
            MinimumSize = new Size(900, 560);
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            KeyPreview = true;
            // Pages must have their real size before controls are added, or right/bottom anchors are measured
            // from the default 200x100 page and push those controls off screen when the window lays out.
            fromTab.Size = toTab.Size = new Size(1012, 497);

            // ----- Phone to laptop -----
            var backBtn = Btn("←", 8, 8, 32, GoBack); var fwdBtn = Btn("→", 42, 8, 32, GoForward); var upBtn = Btn("↑", 76, 8, 32, GoUp);
            new ToolTip().SetToolTip(backBtn, "Back (Alt+Left)");
            new ToolTip().SetToolTip(fwdBtn, "Forward (Alt+Right)");
            new ToolTip().SetToolTip(upBtn, "Up (Alt+Up or Backspace)");
            foreach (var p in Places) place.Items.Add(p[0]);
            place.SelectionChangeCommitted += (s, e) => Go(PlacePath(place.SelectedIndex));
            address.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Go(FromPretty(address.Text)); } };
            SetCue(search, "Search names (Ctrl+F) · Enter digs deeper");
            search.TextChanged += (s, e) => Render();
            search.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; DeepSearch(); } if (e.KeyCode == Keys.Escape) search.Clear(); };
            wholePhone.CheckedChanged += (s, e) => { if (search.Text.Trim().Length > 0 || typeFilter.SelectedIndex > 0) DeepSearch(); };
            typeFilter.Items.AddRange(Types); typeFilter.SelectedIndex = 0;
            typeFilter.SelectedIndexChanged += (s, e) => Render();
            viewMode.Items.AddRange(new object[] { "Details", "Thumbnails" });
            viewMode.SelectedIndex = settings.FilesThumbs ? 1 : 0;
            viewMode.SelectedIndexChanged += (s, e) => { settings.FilesThumbs = viewMode.SelectedIndex == 1; ApplyView(); };
            previewOn.Checked = settings.FilesPreview;
            previewOn.CheckedChanged += (s, e) => { settings.FilesPreview = previewOn.Checked; ApplyPreview(); };
            var newest = Btn("Newest 10", 420, 44, 96, () => Pick(10));
            var all = Btn("All", 520, 44, 60, () => Pick(int.MaxValue));
            var none = Btn("None", 584, 44, 64, () => Pick(0));

            phoneList.LargeImageList = large;
            phoneList.SmallImageList = Icons(16);
            large.Images.Add("dir", Center(Icons(48).Images[0], ThumbPx));
            large.Images.Add("file", Center(Icons(48).Images[1], ThumbPx));
            phoneList.ItemChecked += (s, e) =>
            {
                if (rendering) return;
                var p = ((Entry)e.Item.Tag).Path;
                if (e.Item.Checked) ticked.Add(p); else ticked.Remove(p);
                UpdatePick();
            };
            phoneList.SelectedIndexChanged += (s, e) => { previewTimer.Stop(); previewTimer.Start(); UpdatePick(); };
            phoneList.DoubleClick += (s, e) => OpenEntry();
            phoneList.ItemDrag += (s, e) => DragOut();
            phoneList.ColumnClick += (s, e) => { sortAsc = sortCol == e.Column ? !sortAsc : e.Column == 0; sortCol = e.Column; Render(); };
            phoneList.KeyDown += PhoneKeys;
            phoneList.ContextMenuStrip = PhoneMenu();
            previewTimer.Tick += (s, e) => { previewTimer.Stop(); ShowPreview(); };

            var saveLabel = Lbl("Save to", 8, 396);
            saveTo.Text = string.IsNullOrWhiteSpace(settings.SaveTo) ? DefaultSaveTo : settings.SaveTo;
            var change = Btn("Change...", 910, 390, 94, () =>
            {
                using (var d = new FolderBrowserDialog { SelectedPath = saveTo.Text, Description = "Where should the phone's files go?" })
                    if (d.ShowDialog(this) == DialogResult.OK) saveTo.Text = d.SelectedPath;
            });
            change.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            pullMove.CheckedChanged += (s, e) => pullGo.Text = pullMove.Checked ? "Move to laptop" : "Copy to laptop";
            pullGo.Click += (s, e) => Pull();
            fromTab.Controls.AddRange(new Control[] { backBtn, fwdBtn, upBtn, place, address, search, wholePhone, typeFilter, viewMode, previewOn,
                newest, all, none, pickInfo, phoneList, saveLabel, saveTo, change, pullCopy, pullMove, openWhenDone, pullGo,
                Hint("Tick files, or just select them. Move deletes each file from the phone once its copy here is checked. Drag files out, or press Ctrl+C and paste anywhere.", 8, 466, 820) });

            // ----- Laptop to phone -----
            var add = Btn("Add files...", 8, 9, 110, () =>
            {
                using (var d = new OpenFileDialog { Multiselect = true, Title = "Files to send to the phone" })
                    if (d.ShowDialog(this) == DialogResult.OK) AddLocal(d.FileNames);
            });
            var addDir = Btn("Add folder...", 122, 9, 110, () =>
            {
                using (var d = new FolderBrowserDialog { Description = "Folder to send to the phone" })
                    if (d.ShowDialog(this) == DialogResult.OK) AddLocal(new[] { d.SelectedPath });
            });
            var remove = Btn("Remove", 236, 9, 86, () => { foreach (ListViewItem i in pcList.SelectedItems) pcList.Items.Remove(i); UpdateSend(); });
            var clear = Btn("Clear", 326, 9, 70, () => { pcList.Items.Clear(); UpdateSend(); });
            pcList.CheckBoxes = false;
            pcList.SmallImageList = phoneList.SmallImageList;
            pcList.AllowDrop = toTab.AllowDrop = true;
            foreach (Control c in new Control[] { pcList, toTab })
            {
                c.DragEnter += (s, e) => e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
                c.DragDrop += (s, e) => AddLocal((string[])e.Data.GetData(DataFormats.FileDrop));
            }
            pcList.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Delete) remove.PerformClick();
                if (e.Control && e.KeyCode == Keys.V && Clipboard.ContainsFileDropList()) AddLocal(Clipboard.GetFileDropList().Cast<string>());
            };
            pcList.SelectedIndexChanged += (s, e) => { previewTimer.Stop(); previewTimer.Start(); };
            var sendLabel = Lbl("Send to", 8, 396);
            foreach (var p in SendPlaces) sendTo.Items.Add(p);
            sendTo.Text = string.IsNullOrWhiteSpace(settings.SendTo) ? "Download" : settings.SendTo;
            pushMove.CheckedChanged += (s, e) => pushGo.Text = pushMove.Checked ? "Move to phone" : "Send to phone";
            pushGo.Click += (s, e) => Push();
            var sendHint = Hint("Pick a folder or type one, e.g. Documents/School", 382, 396, 440);
            sendHint.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            toTab.Controls.AddRange(new Control[] { add, addDir, remove, clear, Hint("or drop files and folders here, or paste them (Ctrl+V)", 404, 15, 400),
                pcList, sendLabel, sendTo, sendHint, pushCopy, pushMove, pushGo,
                Hint("Photos and videos show up in the phone's Gallery. Move sends each laptop file to the Recycle Bin once its phone copy is checked.", 8, 466, 820) });

            preview.Controls.AddRange(new Control[] { previewImage, previewText, previewOpen, previewInfo });
            previewOpen.Click += (s, e) => OpenEntry();

            tabs.TabPages.Add(fromTab);
            tabs.TabPages.Add(toTab);
            tabs.SelectedIndexChanged += (s, e) => ApplyPreview();
            cancel.Click += (s, e) => { cancelled = true; Say("Stopping after the current file..."); };
            Controls.AddRange(new Control[] { tabs, bar, cancel, state });
            Brand.Apply(this);
            Brand.Primary(pullGo);
            Brand.Primary(pushGo);
            foreach (var b in new[] { backBtn, fwdBtn, upBtn }) b.Font = new Font("Segoe UI Semibold", 10f);
            ApplyView();
            ApplyPreview();

            Shown += (s, e) =>
            {
                var i = Array.FindIndex(Places, p => p[0] == settings.LastPlace);
                place.SelectedIndex = i < 0 ? 0 : i;
                Go(PlacePath(place.SelectedIndex));
                FindSdCard();
            };
            FormClosing += (s, e) =>
            {
                if (!running) { gen++; settings.Save(); try { Directory.Delete(PreviewDir, true); } catch { } return; }
                e.Cancel = true;
                cancelled = true;
                Say("Finishing the current file, then you can close this window.");
            };
        }

        static string DefaultSaveTo => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Daelink");

        public void ShowSendTab() => tabs.SelectedTab = toTab;

        /// <summary>The phone's adb serial, looked up at most every 10 seconds (each lookup runs adb devices).</summary>
        string Serial()
        {
            if (serialCache != null && (DateTime.Now - serialAt).TotalSeconds < 10) return serialCache;
            serialCache = findSerial();
            serialAt = DateTime.Now;
            return serialCache;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keys)
        {
            if (keys == (Keys.Control | Keys.F)) { tabs.SelectedTab = fromTab; search.Focus(); search.SelectAll(); return true; }
            if (tabs.SelectedTab == fromTab && !address.Focused && !search.Focused)
            {
                if (keys == (Keys.Alt | Keys.Left)) { GoBack(); return true; }
                if (keys == (Keys.Alt | Keys.Right)) { GoForward(); return true; }
                if (keys == (Keys.Alt | Keys.Up)) { GoUp(); return true; }
                if (keys == (Keys.Alt | Keys.P)) { previewOn.Checked = !previewOn.Checked; return true; }
                if (keys == (Keys.Control | Keys.Shift | Keys.N)) { NewFolder(); return true; }
                if (keys == Keys.F5) { Refresh(true); return true; }
            }
            return base.ProcessCmdKey(ref msg, keys);
        }

        void PhoneKeys(object s, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter) OpenEntry();
            else if (e.KeyCode == Keys.Back) GoUp();
            else if (e.KeyCode == Keys.Delete) DeleteSelected();
            else if (e.KeyCode == Keys.F2) Rename();
            else if (e.Control && e.KeyCode == Keys.A) { foreach (ListViewItem i in phoneList.Items) i.Selected = true; }
            else if (e.Control && e.KeyCode == Keys.C) CopyToClipboard();
            else return;
            e.Handled = e.SuppressKeyPress = true;
        }

        ContextMenuStrip PhoneMenu()
        {
            var m = new ContextMenuStrip();
            var open = new ToolStripMenuItem("Open", null, (s, e) => OpenEntry()) { ShortcutKeyDisplayString = "Enter" };
            var copy = new ToolStripMenuItem("Copy (paste anywhere on the laptop)", null, (s, e) => CopyToClipboard()) { ShortcutKeyDisplayString = "Ctrl+C" };
            var save = new ToolStripMenuItem("Copy to the Save to folder", null, (s, e) => Pull());
            var location = new ToolStripMenuItem("Open file location", null, (s, e) => { var x = Selected().FirstOrDefault(); if (x != null) Go(ParentDir(x.Path)); });
            var rename = new ToolStripMenuItem("Rename", null, (s, e) => Rename()) { ShortcutKeyDisplayString = "F2" };
            var delete = new ToolStripMenuItem("Delete from phone", null, (s, e) => DeleteSelected()) { ShortcutKeyDisplayString = "Del" };
            var newDir = new ToolStripMenuItem("New folder", null, (s, e) => NewFolder()) { ShortcutKeyDisplayString = "Ctrl+Shift+N" };
            var path = new ToolStripMenuItem("Copy path", null, (s, e) => { var x = Selected().FirstOrDefault(); if (x != null) Clipboard.SetText(x.Path); });
            var refresh = new ToolStripMenuItem("Refresh", null, (s, e) => Refresh(true)) { ShortcutKeyDisplayString = "F5" };
            m.Items.AddRange(new ToolStripItem[] { open, copy, save, location, new ToolStripSeparator(), rename, delete, newDir, new ToolStripSeparator(), path, refresh });
            m.Opening += (s, e) =>
            {
                var sel = Selected();
                bool one = sel.Count == 1, any = sel.Count > 0, idle = !running;
                open.Enabled = one && idle;
                copy.Enabled = save.Enabled = any && idle && sel.All(x => !x.Dir || x == sel[0]);
                location.Visible = results && one;
                rename.Enabled = one && idle;
                delete.Enabled = any && idle;
                newDir.Enabled = idle && !results;
                path.Enabled = one;
            };
            return m;
        }

        // ---------- navigation ----------

        string PlacePath(int i)
        {
            if (i >= Places.Length) return sdRoot ?? Root; // "SD card"
            var rel = Places[i][1];
            return rel.StartsWith("*") ? rel : rel == "" ? Root : Root + "/" + rel;
        }

        void FindSdCard()
        {
            Task.Run(() =>
            {
                var serial = Serial();
                if (serial == null) return null;
                return Adb.Shell(serial, "ls -d /storage/*-* 2>/dev/null").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("/storage/"));
            }).ContinueWith(t => Ui(() =>
            {
                if (t.Result == null || sdRoot != null) return;
                sdRoot = t.Result;
                place.Items.Add("SD card");
                sendTo.Items.Add("SD card/Daelink");
            }));
        }

        static string Q(string s) => "'" + s.Replace("'", "'\\''") + "'";
        static string Leaf(string path) => path.Substring(path.TrimEnd('/').LastIndexOf('/') + 1);
        static string ParentDir(string path) => path.Substring(0, Math.Max(1, path.TrimEnd('/').LastIndexOf('/')));

        string Pretty(string p)
        {
            if (p == "*recent") return "Recent";
            if (p.StartsWith("*search")) return "Search results";
            if (sdRoot != null && p.StartsWith(sdRoot)) return "SD card" + p.Substring(sdRoot.Length).Replace("/", " › ");
            return "Phone" + (p.StartsWith(Root) ? p.Substring(Root.Length) : p).Replace("/", " › ");
        }

        /// <summary>A folder as the place it is in plus the rest, e.g. "WhatsApp images › Sent", for the Folder column.</summary>
        string Short(string dir)
        {
            string best = null; int len = 0;
            for (int i = 1; i < Places.Length; i++)
            {
                var p = PlacePath(i);
                if (p.Length > len && (dir == p || dir.StartsWith(p + "/"))) { best = Places[i][0]; len = p.Length; }
            }
            return best == null ? Pretty(dir) : best + dir.Substring(len).Replace("/", " › ");
        }

        string FromPretty(string text)
        {
            text = text.Trim();
            if (text.StartsWith("/")) return text.TrimEnd('/');
            var parts = text.Split(new[] { '›', '/', '\\', '>' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            string root = Root;
            if (parts.Count > 0 && parts[0].Equals("SD card", StringComparison.OrdinalIgnoreCase) && sdRoot != null) { root = sdRoot; parts.RemoveAt(0); }
            else if (parts.Count > 0 && parts[0].Equals("Phone", StringComparison.OrdinalIgnoreCase)) parts.RemoveAt(0);
            return parts.Count == 0 ? root : root + "/" + string.Join("/", parts);
        }

        void Go(string dir)
        {
            if (dir != view && view != "") { back.Push(view); forward.Clear(); }
            OpenDir(dir);
        }

        void GoBack() { if (back.Count > 0) { forward.Push(view); OpenDir(back.Pop()); } }
        void GoForward() { if (forward.Count > 0) { back.Push(view); OpenDir(forward.Pop()); } }
        void GoUp()
        {
            if (view.StartsWith("*")) { GoBack(); return; }
            if (view != Root && view != sdRoot) Go(ParentDir(view));
        }

        void Refresh(bool hard) { if (hard) listCache.Remove(view); OpenDir(view); }

        /// <summary>Shows a folder (or Recent): cached listing at once, then a fresh one from the phone.</summary>
        void OpenDir(string dir)
        {
            if (view.StartsWith("*search") && !dir.StartsWith("*search") && search.Text.Length > 0) { view = dir; search.Text = ""; }
            view = dir;
            results = dir.StartsWith("*");
            if (!dir.StartsWith("*")) cwd = dir;
            address.Text = Pretty(dir);
            ticked.Clear();
            if (place.SelectedIndex >= 0 && place.SelectedIndex < Places.Length && PlacePath(place.SelectedIndex) == dir) settings.LastPlace = Places[place.SelectedIndex][0];
            List<Entry> cached;
            if (listCache.TryGetValue(dir, out cached)) { entries = cached; Render(); }
            else { entries = new List<Entry>(); Render(); }
            if (dir.StartsWith("*search")) return;
            Say("Reading " + Pretty(dir) + "...");
            var clock = Stopwatch.StartNew();
            Task.Run(() =>
            {
                var serial = Serial();
                if (serial == null) return null;
                if (dir == "*recent")
                    return Adb.RunWait(90000, "-s", serial, "shell", "find " + Root + " " + Prune + "-type f -mtime -21 " + ExtClause(Photo.Concat(Video).Concat(Audio).Concat(Docs).Concat(Apk)) + StatFmt);
                return Adb.RunWait(60000, "-s", serial, "shell", "find " + Q(dir) + " -mindepth 1 -maxdepth 1" + StatFmt);
            }).ContinueWith(t => Ui(() =>
            {
                if (dir != view) return; // the user moved on
                if (t.Result == null) { Say("Connect to the phone first (Connect by cable in the Daelink panel)."); return; }
                var list = Parse(t.Result);
                if (dir == "*recent") list = list.OrderByDescending(x => x.Secs).Take(400).ToList();
                listCache[dir] = list;
                entries = list;
                Render();
                int files = list.Count(x => !x.Dir), dirs = list.Count - files;
                Say(list.Count == 0 ? (dir == "*recent" ? "Nothing new on the phone in the last 3 weeks." : "This folder is empty, or this phone doesn't have it.") :
                    (dir == "*recent" ? "The " + files + " newest files from the last 3 weeks" : files + " file" + S(files) + (dirs > 0 ? " and " + dirs + " folder" + S(dirs) : "")) +
                    ", read in " + clock.Elapsed.TotalSeconds.ToString("0.0") + " s. Double-click to open, tick to copy.");
            }));
        }

        static string ExtClause(IEnumerable<string> exts) => "\\( " + string.Join(" -o ", exts.Select(x => "-iname '*" + x + "'")) + " \\)";

        static List<Entry> Parse(string output)
        {
            var list = new List<Entry>();
            foreach (var line in output.Split('\n'))
            {
                var p = line.TrimEnd('\r').Split(new[] { '|' }, 4);
                if (p.Length < 4) continue;
                var name = Leaf(p[3]);
                if (name.StartsWith(".")) continue; // thumbnails, trash and other hidden files
                bool isDir = p[0] == "directory";
                if (!isDir && !p[0].StartsWith("regular")) continue;
                long secs, size;
                long.TryParse(p[1], out secs);
                long.TryParse(p[2], out size);
                list.Add(new Entry { Path = p[3], Dir = isDir, Size = isDir ? 0 : size, Secs = secs, Ext = isDir ? "" : Path.GetExtension(name).ToLowerInvariant(),
                    Time = DateTimeOffset.FromUnixTimeSeconds(secs).LocalDateTime });
            }
            return list;
        }

        /// <summary>Enter in the search box: search every subfolder of this place, or the whole phone (and SD card).</summary>
        void DeepSearch()
        {
            var term = search.Text.Trim().Replace("*", "");
            var exts = TypeExts(typeFilter.SelectedIndex);
            if (term.Length == 0 && exts == null) { Say("Type part of a name, or pick a type, then press Enter."); return; }
            var scope = wholePhone.Checked || view.StartsWith("*") ? (sdRoot != null ? Root + " " + Q(sdRoot) : Root) : Q(cwd);
            var where = wholePhone.Checked || view.StartsWith("*") ? "the whole phone" : Pretty(cwd);
            var name = (term.Length > 0 ? "-iname " + Q("*" + term + "*") + " " : "") + (exts != null ? "-type f " + ExtClause(exts) : "");
            var key = "*search:" + where + ":" + term + ":" + typeFilter.SelectedIndex;
            if (view != key) { if (view != "") back.Push(view); forward.Clear(); }
            view = key;
            results = true;
            address.Text = "Search: \"" + term + "\" in " + where;
            entries = new List<Entry>();
            ticked.Clear();
            Render();
            Say("Searching " + where + "...");
            var clock = Stopwatch.StartNew();
            Task.Run(() =>
            {
                var serial = Serial();
                return serial == null ? null : Adb.RunWait(120000, "-s", serial, "shell", "find " + scope + " " + Prune + name + StatFmt);
            }).ContinueWith(t => Ui(() =>
            {
                if (view != key) return;
                if (t.Result == null) { Say("Connect to the phone first."); return; }
                var list = Parse(t.Result).OrderByDescending(x => x.Secs).Take(2000).ToList();
                listCache[key] = entries = list;
                Render(keepSearchText: true);
                Say("Found " + list.Count + (list.Count == 2000 ? "+" : "") + " in " + where + " in " + clock.Elapsed.TotalSeconds.ToString("0.0") + " s.");
            }));
        }

        /// <summary>Applies the live name filter, the type filter and the sort, keeping ticks.</summary>
        void Render(bool keepSearchText = true)
        {
            var term = view.StartsWith("*search") ? "" : search.Text.Trim();
            var exts = TypeExts(typeFilter.SelectedIndex);
            IEnumerable<Entry> shown = entries;
            if (term.Length > 0) shown = shown.Where(e => Leaf(e.Path).IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0);
            if (exts != null) shown = shown.Where(e => e.Dir ? !results : exts.Contains(e.Ext));
            Func<Entry, object> key;
            if (sortCol == 0) key = e => Leaf(e.Path).ToLowerInvariant();
            else if (sortCol == 1) key = e => e.Size;
            else if (sortCol == 3) key = e => ParentDir(e.Path);
            else key = e => e.Secs;
            var dirsFirst = shown.OrderByDescending(e => e.Dir);
            var sorted = (sortAsc ? dirsFirst.ThenBy(key) : dirsFirst.ThenByDescending(key)).ToList();

            rendering = true;
            gen++;
            phoneList.BeginUpdate();
            phoneList.Items.Clear();
            itemByPath.Clear();
            foreach (var e in sorted)
            {
                var it = new ListViewItem(new[] { Leaf(e.Path), e.Dir ? "Folder" : Bytes(e.Size), e.Time.ToString("d MMM yyyy, HH:mm"), results ? Short(ParentDir(e.Path)) : "" })
                { Tag = e, Checked = ticked.Contains(e.Path), ImageKey = large.Images.ContainsKey(ThumbKey(e)) ? ThumbKey(e) : e.Dir ? "dir" : "file" };
                if (phoneList.View == View.Details) it.ImageIndex = e.Dir ? 0 : 1;
                phoneList.Items.Add(it);
                itemByPath[e.Path] = it;
            }
            for (int c = 0; c < phoneList.Columns.Count; c++)
                phoneList.Columns[c].Text = new[] { "Name", "Size", "Date modified", "Folder" }[c] + (c == sortCol ? (sortAsc ? "  ▲" : "  ▼") : "");
            phoneList.Columns[3].Width = results ? 220 : 0;
            phoneList.EndUpdate();
            rendering = false;
            UpdatePick();
            if (previewOn.Checked) { previewTimer.Stop(); previewTimer.Start(); }
            if (phoneList.View == View.LargeIcon) LoadThumbs(sorted.Where(e => !e.Dir && (Photo.Contains(e.Ext) || Video.Contains(e.Ext))).Take(150).ToList(), gen);
        }

        void ApplyView()
        {
            phoneList.View = viewMode.SelectedIndex == 1 ? View.LargeIcon : View.Details;
            Render();
        }

        void ApplyPreview()
        {
            var page = tabs.SelectedTab ?? fromTab; // null until the tab control has a handle
            if (preview.Parent != page) page.Controls.Add(preview);
            var list = page == fromTab ? phoneList : pcList;
            preview.Visible = previewOn.Checked;
            list.Width = (previewOn.Checked ? preview.Left - 6 : page.ClientSize.Width - 8) - list.Left;
            if (previewOn.Checked) ShowPreview();
        }

        void Pick(int n)
        {
            ticked.Clear();
            int i = 0;
            rendering = true;
            foreach (ListViewItem it in phoneList.Items)
            {
                var e = (Entry)it.Tag;
                it.Checked = !e.Dir && i++ < n;
                if (it.Checked) ticked.Add(e.Path);
            }
            rendering = false;
            UpdatePick();
        }

        List<Entry> Selected() => phoneList.SelectedItems.Cast<ListViewItem>().Select(i => (Entry)i.Tag).ToList();

        /// <summary>Ticked items, or the selected ones when nothing is ticked.</summary>
        List<Entry> Chosen()
        {
            var t = entries.Where(e => ticked.Contains(e.Path)).ToList();
            return t.Count > 0 ? t : Selected();
        }

        void UpdatePick()
        {
            var c = Chosen();
            int shown = phoneList.Items.Count;
            pickInfo.Text = shown + " item" + S(shown) + (c.Count == 0 ? "" : " · " + c.Count + (ticked.Count > 0 ? " ticked · " : " selected · ") + Bytes(c.Sum(e => e.Size)) + (c.Any(e => e.Dir) ? " + folders" : ""));
            pullGo.Enabled = c.Count > 0 && !running;
        }

        // ---------- thumbnails and preview ----------

        static string Hash(string s)
        {
            using (var h = SHA1.Create()) return string.Concat(h.ComputeHash(Encoding.UTF8.GetBytes(s)).Take(10).Select(b => b.ToString("x2")));
        }

        static string ThumbKey(Entry e) => Hash(e.Path + "|" + e.Size + "|" + e.Secs);

        /// <summary>Fills in thumbnails for the visible list, newest first, on one STA thread (the shell's thumbnail code needs STA).
        /// Each is made once and kept in %LOCALAPPDATA%\Daelink\thumbs, so a folder seen before shows at once.</summary>
        void LoadThumbs(List<Entry> list, int myGen)
        {
            var t = new Thread(() =>
            {
                Directory.CreateDirectory(ThumbDir);
                string serial = null;
                foreach (var e in list)
                {
                    if (myGen != gen || IsDisposed) return;
                    var key = ThumbKey(e);
                    var file = Path.Combine(ThumbDir, key + ".png");
                    Bitmap bmp = null;
                    try
                    {
                        if (File.Exists(file)) using (var fs = File.OpenRead(file)) using (var img = Image.FromStream(fs)) bmp = new Bitmap(img);
                        else if (e.Size <= ThumbMaxBytes)
                        {
                            serial = serial ?? Serial();
                            if (serial == null) return;
                            var tmp = Path.Combine(Path.GetTempPath(), "daelink-thumb-" + key + e.Ext);
                            Adb.RunWait(120000, "-s", serial, "pull", e.Path, tmp);
                            if (File.Exists(tmp))
                            {
                                bmp = MakeThumb(tmp, ThumbPx);
                                try { File.Delete(tmp); } catch { }
                                if (bmp != null && e.Path.IndexOf("/Private/", StringComparison.OrdinalIgnoreCase) < 0) bmp.Save(file, System.Drawing.Imaging.ImageFormat.Png);
                            }
                        }
                    }
                    catch { bmp = null; }
                    if (bmp == null) continue;
                    var b = bmp;
                    Ui(() =>
                    {
                        if (myGen != gen) return;
                        if (!large.Images.ContainsKey(key)) large.Images.Add(key, b);
                        ListViewItem it;
                        if (itemByPath.TryGetValue(e.Path, out it)) it.ImageKey = key;
                    });
                }
            }) { IsBackground = true };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }

        void ShowPreview()
        {
            if (!previewOn.Checked) return;
            var mine = ++previewGen;
            previewOpen.Visible = false;
            if (tabs.SelectedTab == toTab)
            {
                var l = pcList.SelectedItems.Count == 1 ? (Local)pcList.SelectedItems[0].Tag : null;
                if (l == null) { PreviewNone(pcList.Items.Count + " file" + S(pcList.Items.Count) + " to send"); return; }
                Render(l.File, Path.GetFileName(l.File), l.Size, File.GetLastWriteTime(l.File), Path.GetDirectoryName(l.File), false);
                return;
            }
            var sel = Selected();
            if (sel.Count != 1) { PreviewNone(sel.Count == 0 ? "Select a file to preview it." : sel.Count + " items selected · " + Bytes(sel.Sum(x => x.Size))); return; }
            var e = sel[0];
            if (e.Dir) { PreviewNone(Leaf(e.Path) + "\nFolder · modified " + e.Time.ToString("d MMM yyyy, HH:mm") + "\nDouble-click to open it."); return; }
            var info = Leaf(e.Path) + "\n" + Bytes(e.Size) + " · modified " + e.Time.ToString("d MMM yyyy, HH:mm") + "\n" + Pretty(ParentDir(e.Path));
            if (e.Size > PreviewMaxBytes) { PreviewNone(info + "\nToo big to preview. Double-click to open it."); return; }
            PreviewNone("Loading preview...\n" + info);
            Task.Run(() => Fetch(e)).ContinueWith(t => Ui(() =>
            {
                if (mine != previewGen) return;
                if (t.Result == null) { PreviewNone("Couldn't read this file from the phone.\n" + info); return; }
                Render(t.Result, Leaf(e.Path), e.Size, e.Time, Pretty(ParentDir(e.Path)), true);
            }));
        }
        int previewGen;

        /// <summary>Copies a phone file to the preview cache (once) and returns the local copy.</summary>
        string Fetch(Entry e)
        {
            var serial = Serial();
            if (serial == null) return null;
            Directory.CreateDirectory(PreviewDir);
            var f = Path.Combine(PreviewDir, ThumbKey(e) + "-" + Leaf(e.Path));
            if (File.Exists(f) && new FileInfo(f).Length == e.Size) return f;
            Adb.RunWait(Hours6, "-s", serial, "pull", "-a", e.Path, f);
            return File.Exists(f) && new FileInfo(f).Length == e.Size ? f : null;
        }

        void PreviewNone(string text)
        {
            previewText.Visible = false;
            SetPreviewImage(null);
            previewInfo.Text = text;
        }

        void Render(string file, string name, long size, DateTime time, string where, bool fromPhone)
        {
            var ext = Path.GetExtension(file).ToLowerInvariant();
            string extra = "";
            previewText.Visible = false;
            SetPreviewImage(null);
            try
            {
                if (TextExt.Contains(ext))
                {
                    using (var r = new StreamReader(file, Encoding.UTF8, true))
                    {
                        var buf = new char[100000];
                        var n = r.Read(buf, 0, buf.Length);
                        previewText.Text = new string(buf, 0, n).Replace("\r\n", "\n").Replace("\n", "\r\n");
                    }
                    previewText.Visible = true;
                    previewText.BringToFront();
                }
                else
                {
                    Bitmap b = null;
                    if (Photo.Contains(ext)) { try { using (var fs = File.OpenRead(file)) using (var img = Image.FromStream(fs)) { extra = " · " + img.Width + " × " + img.Height; b = Upright(img, 900); } } catch { } }
                    if (b == null) b = ShellThumb(file, 512, false);
                    if (b == null) { var ic = Icon.ExtractAssociatedIcon(file); if (ic != null) b = Center(ic.ToBitmap(), 96); }
                    SetPreviewImage(b);
                }
            }
            catch { }
            previewInfo.Text = name + "\n" + Bytes(size) + extra + " · modified " + time.ToString("d MMM yyyy, HH:mm") + "\n" + where;
            previewOpen.Visible = true;
            previewOpen.Tag = file;
        }

        void SetPreviewImage(Image b)
        {
            var old = previewImage.Image;
            previewImage.Image = b;
            if (old != null) old.Dispose();
        }

        /// <summary>Double-click / Enter: open a folder, or open a file with the laptop's default app.</summary>
        void OpenEntry()
        {
            if (tabs.SelectedTab == toTab)
            {
                var f = previewOpen.Tag as string;
                if (f != null && File.Exists(f)) try { Process.Start(f); } catch (Exception ex) { Say("No app on this laptop opens that file: " + ex.Message); }
                return;
            }
            var sel = Selected();
            if (sel.Count != 1 || running) return;
            var e = sel[0];
            if (e.Dir) { Go(e.Path); return; }
            Say("Opening " + Leaf(e.Path) + "...");
            Task.Run(() => Fetch(e)).ContinueWith(t => Ui(() =>
            {
                if (t.Result == null) { Say("Couldn't open that file."); return; }
                try { Process.Start(t.Result); Say("Opened a preview copy of " + Leaf(e.Path) + ". Use Copy to laptop to keep it."); }
                catch (Exception ex) { Say("No app on this laptop opens that file: " + ex.Message); }
            }));
        }

        // ---------- phone file operations ----------

        void Rename()
        {
            var sel = Selected();
            if (sel.Count != 1 || running) return;
            var e = sel[0];
            var name = Prompt("Rename", "New name:", Leaf(e.Path));
            if (name == null || name == Leaf(e.Path)) return;
            if (name.IndexOf('/') >= 0) { Say("A name can't contain /."); return; }
            var target = ParentDir(e.Path) + "/" + name;
            Phone(serial =>
            {
                if (RemoteSize(serial, target) >= 0 || Adb.Shell(serial, "[ -e " + Q(target) + " ] && echo yes").Contains("yes")) return "There's already something called " + name + " there.";
                Adb.Shell(serial, "mv -n " + Q(e.Path) + " " + Q(target));
                if (!Adb.Shell(serial, "[ -e " + Q(target) + " ] && echo yes").Contains("yes")) return "The phone didn't rename it.";
                Scan(serial, e.Path);
                Scan(serial, target);
                return "Renamed to " + name + ".";
            });
        }

        void DeleteSelected()
        {
            var sel = Selected();
            if (sel.Count == 0 || running) return;
            var what = sel.Count == 1 ? Leaf(sel[0].Path) : sel.Count + " items";
            if (MessageBox.Show(this, "Delete " + what + " from the phone?\n\nThis can't be undone from Daelink." + (sel.Any(x => x.Dir) ? "\nFolders are deleted with everything inside." : ""),
                "Daelink", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            Phone(serial =>
            {
                int gone = 0;
                foreach (var e in sel)
                {
                    Adb.Shell(serial, (e.Dir ? "rm -rf " : "rm -f ") + Q(e.Path));
                    if (!Adb.Shell(serial, "[ -e " + Q(e.Path) + " ] && echo yes").Contains("yes")) { gone++; Scan(serial, e.Path); }
                }
                return "Deleted " + gone + " of " + sel.Count + " from the phone.";
            });
        }

        void NewFolder()
        {
            if (results || running) return;
            var name = Prompt("New folder", "Folder name:", "New folder");
            if (string.IsNullOrWhiteSpace(name) || name.IndexOf('/') >= 0) return;
            var target = cwd + "/" + name.Trim();
            Phone(serial =>
            {
                Adb.Shell(serial, "mkdir -p " + Q(target));
                return Adb.Shell(serial, "[ -d " + Q(target) + " ] && echo yes").Contains("yes") ? "Made " + name + "." : "The phone didn't make the folder.";
            });
        }

        /// <summary>Runs a quick phone change off the UI thread, then reports and refreshes.</summary>
        void Phone(Func<string, string> work)
        {
            var dir = view;
            Task.Run(() =>
            {
                var serial = Serial();
                if (serial == null) return "Connect to the phone first.";
                try { return work(serial); } catch (Exception ex) { return "Something went wrong: " + ex.Message; }
            }).ContinueWith(t => Ui(() =>
            {
                Say(t.Result);
                listCache.Clear();
                if (view == dir) { if (dir.StartsWith("*search")) DeepSearch(); else OpenDir(dir); }
            }));
        }

        string Prompt(string title, string label, string value)
        {
            using (var f = new Form { Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, ClientSize = new Size(380, 120), MinimizeBox = false, MaximizeBox = false, TopMost = true, Font = Font, BackColor = Brand.Ivory })
            {
                var l = new Label { Text = label, Location = new Point(14, 14), AutoSize = true };
                var t = new TextBox { Text = value, Location = new Point(14, 38), Size = new Size(352, 26) };
                var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Location = new Point(196, 76), Size = new Size(82, 32) };
                var no = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(284, 76), Size = new Size(82, 32) };
                f.Controls.AddRange(new Control[] { l, t, ok, no });
                f.AcceptButton = ok;
                f.CancelButton = no;
                Brand.Apply(f);
                Brand.Primary(ok);
                var dot = value.LastIndexOf('.');
                f.Shown += (s, e) => { t.Focus(); t.Select(0, dot > 0 ? dot : value.Length); };
                return f.ShowDialog(this) == DialogResult.OK ? t.Text.Trim() : null;
            }
        }

        /// <summary>Gets phone files into a temp folder for drag-out or Ctrl+C.</summary>
        List<string> Stage(List<Entry> picked)
        {
            if (picked.Sum(e => e.Size) > 500L * 1024 * 1024) { Say("That's a lot at once. Tick the files and use Copy to laptop instead."); return null; }
            var serial = Serial();
            if (serial == null) { Say("Connect to the phone first."); return null; }
            var dir = Path.Combine(Path.GetTempPath(), "Daelink-drag", DateTime.Now.Ticks.ToString());
            Directory.CreateDirectory(dir);
            UseWaitCursor = true;
            Say("Getting " + picked.Count + " file" + S(picked.Count) + " from the phone...");
            Application.DoEvents();
            var files = new List<string>();
            foreach (var e in picked)
            {
                var f = Path.Combine(dir, Leaf(e.Path));
                Adb.RunWait(Hours6, "-s", serial, "pull", "-a", e.Path, f);
                if (File.Exists(f) && new FileInfo(f).Length == e.Size) files.Add(f);
            }
            UseWaitCursor = false;
            if (files.Count == 0) { Say("Couldn't get those files from the phone."); return null; }
            return files;
        }

        void DragOut()
        {
            if (running) return;
            var files = Stage(Selected().Where(e => !e.Dir).ToList());
            if (files == null) return;
            Say("Drop them wherever you want them.");
            phoneList.DoDragDrop(new DataObject(DataFormats.FileDrop, files.ToArray()), DragDropEffects.Copy);
        }

        void CopyToClipboard()
        {
            if (running) return;
            var files = Stage(Chosen().Where(e => !e.Dir).ToList());
            if (files == null) return;
            var list = new System.Collections.Specialized.StringCollection();
            list.AddRange(files.ToArray());
            Clipboard.SetFileDropList(list);
            Say("Copied " + files.Count + " file" + S(files.Count) + ". Paste (Ctrl+V) in any folder, email or chat on the laptop.");
        }

        // ---------- phone to laptop ----------

        void Pull()
        {
            var items = Chosen();
            if (items.Count == 0) { Say("Tick or select the files you want first."); return; }
            var dest = saveTo.Text.Trim();
            try { Directory.CreateDirectory(dest); }
            catch (Exception ex) { Say("Can't save to that folder: " + ex.Message); return; }
            bool move = pullMove.Checked;
            if (move && MessageBox.Show(this, "Move " + items.Count + " item" + S(items.Count) + " to " + dest + "?\n\n" +
                    "Each one is deleted from the phone only after its copy on this laptop is checked.",
                    "Daelink", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            settings.SaveTo = dest;
            settings.Save();
            bool open = openWhenDone.Checked;

            Start(serial =>
            {
                foreach (var e in items.Where(x => x.Dir)) e.Size = RemoteTotal(serial, e.Path).Item2;
                long total = Math.Max(1, items.Sum(e => e.Size)), done = 0;
                int ok = 0, failed = 0, skipped = 0;
                string first = null;
                var clock = Stopwatch.StartNew();
                for (int i = 0; i < items.Count && !cancelled; i++)
                {
                    var e = items[i];
                    var target = Path.Combine(dest, Leaf(e.Path));
                    bool already = !e.Dir && File.Exists(target) && new FileInfo(target).Length == e.Size;
                    if (!already) target = UniqueLocal(target);
                    Say((move ? "Moving " : "Copying ") + (i + 1) + " of " + items.Count + ": " + Leaf(e.Path) + " (" + Bytes(e.Size) + ")" + Speed(done, clock));
                    if (!already) Adb.RunWait(Hours6, "-s", serial, "pull", "-a", e.Path, target);
                    bool good = e.Dir ? LocalMatches(target, RemoteTotal(serial, e.Path)) : File.Exists(target) && new FileInfo(target).Length == e.Size;
                    if (!good) { failed++; continue; }
                    if (already) skipped++; else ok++;
                    first = first ?? target;
                    if (move)
                    {
                        Adb.Shell(serial, (e.Dir ? "rm -rf " : "rm -f ") + Q(e.Path));
                        Scan(serial, e.Path);
                    }
                    done += e.Size;
                    Progress(done, total);
                }
                var secs = Math.Max(1, (int)clock.Elapsed.TotalSeconds);
                Say((cancelled ? "Stopped. " : "Done. ") + (move ? "Moved " : "Copied ") + ok + " item" + S(ok) +
                    " (" + Bytes(done) + ") to " + dest + " in " + secs + " s" +
                    (skipped > 0 ? "; " + skipped + " were already there" : "") +
                    (failed > 0 ? "; " + failed + " didn't check out and were left on the phone" : "") + ".");
                if (open && first != null) Process.Start("explorer.exe", "/select,\"" + first + "\"");
                if (move) Ui(() => { listCache.Clear(); Refresh(false); });
            });
        }

        static string Speed(long done, Stopwatch clock) =>
            done > 0 && clock.Elapsed.TotalSeconds > 1 ? " · " + Bytes((long)(done / clock.Elapsed.TotalSeconds)) + "/s" : "";

        /// <summary>File count and total bytes under a phone folder.</summary>
        static Tuple<int, long> RemoteTotal(string serial, string dir)
        {
            var o = Adb.RunWait(120000, "-s", serial, "shell", "find " + Q(dir) + " -type f -exec stat -c %s {} + 2>/dev/null");
            int n = 0; long sum = 0;
            foreach (var l in o.Split('\n')) { long v; if (long.TryParse(l.Trim(), out v)) { n++; sum += v; } }
            return Tuple.Create(n, sum);
        }

        static bool LocalMatches(string dir, Tuple<int, long> remote)
        {
            if (!Directory.Exists(dir)) return false;
            var files = new DirectoryInfo(dir).GetFiles("*", SearchOption.AllDirectories);
            return files.Length == remote.Item1 && files.Sum(f => f.Length) == remote.Item2;
        }

        static string UniqueLocal(string path)
        {
            if (!File.Exists(path) && !Directory.Exists(path)) return path;
            var dir = Path.GetDirectoryName(path);
            var stem = Path.GetFileNameWithoutExtension(path);
            var ext = Path.GetExtension(path);
            for (int i = 2; ; i++)
            {
                var p = Path.Combine(dir, stem + " (" + i + ")" + ext);
                if (!File.Exists(p) && !Directory.Exists(p)) return p;
            }
        }

        // ---------- laptop to phone ----------

        public void AddLocal(IEnumerable<string> paths)
        {
            foreach (var p in paths)
            {
                if (File.Exists(p)) AddOne(p, "");
                else if (Directory.Exists(p))
                {
                    var parent = Path.GetDirectoryName(p.TrimEnd('\\'));
                    foreach (var f in Directory.GetFiles(p, "*", SearchOption.AllDirectories))
                    {
                        var rel = Path.GetDirectoryName(f).Substring(parent.Length).Trim('\\').Replace('\\', '/');
                        AddOne(f, rel);
                    }
                }
            }
            tabs.SelectedTab = toTab;
            UpdateSend();
        }

        void AddOne(string file, string sub)
        {
            if (pcList.Items.Cast<ListViewItem>().Any(i => ((Local)i.Tag).File == file)) return;
            var l = new Local { File = file, Sub = sub, Size = new FileInfo(file).Length };
            pcList.Items.Add(new ListViewItem(new[] { (sub == "" ? "" : sub + "/") + Path.GetFileName(file), Bytes(l.Size), Path.GetDirectoryName(file) }, 1) { Tag = l });
        }

        List<Local> Queue() => pcList.Items.Cast<ListViewItem>().Select(i => (Local)i.Tag).ToList();

        void UpdateSend()
        {
            var q = Queue();
            pushGo.Enabled = q.Count > 0 && !running;
            if (!running) Say(q.Count == 0 ? "Add files or folders, drop them in, or paste them." : q.Count + " file" + S(q.Count) + " ready · " + Bytes(q.Sum(l => l.Size)));
        }

        string PhoneFolder(string text)
        {
            text = text.Trim().Trim('/');
            if (text.StartsWith("SD card", StringComparison.OrdinalIgnoreCase) && sdRoot != null) return (sdRoot + text.Substring(7)).TrimEnd('/');
            if (text.StartsWith("/")) return text;
            return text.Length == 0 ? Root + "/Download" : Root + "/" + text;
        }

        void Push()
        {
            var q = Queue();
            if (q.Count == 0) { Say("Add files or folders first."); return; }
            var folder = PhoneFolder(sendTo.Text);
            bool move = pushMove.Checked;
            if (move && MessageBox.Show(this, "Move " + q.Count + " file" + S(q.Count) + " to " + Pretty(folder) + "?\n\n" +
                    "Each laptop file goes to the Recycle Bin only after its copy on the phone is checked.",
                    "Daelink", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            settings.SendTo = sendTo.Text.Trim();
            settings.Save();

            Start(serial =>
            {
                long total = Math.Max(1, q.Sum(l => l.Size)), done = 0;
                int ok = 0, failed = 0, skipped = 0;
                var sent = new List<Local>();
                var clock = Stopwatch.StartNew();
                for (int i = 0; i < q.Count && !cancelled; i++)
                {
                    var l = q[i];
                    var dir = l.Sub == "" ? folder : folder + "/" + l.Sub;
                    Adb.Shell(serial, "mkdir -p " + Q(dir));
                    var target = dir + "/" + Path.GetFileName(l.File);
                    bool already = RemoteSize(serial, target) == l.Size;
                    if (!already) target = UniqueRemote(serial, target);
                    Say((move ? "Moving " : "Sending ") + (i + 1) + " of " + q.Count + ": " + Path.GetFileName(l.File) + " (" + Bytes(l.Size) + ")" + Speed(done, clock));
                    if (!already) Adb.RunWait(Hours6, "-s", serial, "push", l.File, target);
                    if (RemoteSize(serial, target) != l.Size) { failed++; continue; }
                    if (already) skipped++; else { ok++; Scan(serial, target); }
                    if (move)
                    {
                        try { Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(l.File, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin); }
                        catch { }
                    }
                    sent.Add(l);
                    done += l.Size;
                    Progress(done, total);
                }
                var secs = Math.Max(1, (int)clock.Elapsed.TotalSeconds);
                Ui(() =>
                {
                    foreach (ListViewItem it in pcList.Items.Cast<ListViewItem>().ToList())
                        if (sent.Contains((Local)it.Tag)) pcList.Items.Remove(it);
                    listCache.Clear();
                });
                Say((cancelled ? "Stopped. " : "Done. ") + (move ? "Moved " : "Sent ") + ok + " file" + S(ok) +
                    " (" + Bytes(done) + ") to " + Pretty(folder) + " in " + secs + " s" +
                    (skipped > 0 ? "; " + skipped + " were already on the phone" : "") +
                    (failed > 0 ? "; " + failed + " didn't check out and stay in the list" : "") + ".");
            });
        }

        static long RemoteSize(string serial, string path)
        {
            long v;
            return long.TryParse(Adb.Shell(serial, "stat -c %s " + Q(path) + " 2>/dev/null").Trim(), out v) ? v : -1;
        }

        static string UniqueRemote(string serial, string path)
        {
            if (RemoteSize(serial, path) < 0) return path;
            int slash = path.LastIndexOf('/'), dot = path.LastIndexOf('.');
            if (dot < slash) dot = path.Length;
            for (int i = 2; ; i++)
            {
                var p = path.Substring(0, dot) + " (" + i + ")" + path.Substring(dot);
                if (RemoteSize(serial, p) < 0) return p;
            }
        }

        /// <summary>Tells the phone's media library about a new or removed file, so the Gallery and music apps update.</summary>
        static void Scan(string serial, string path)
        {
            var uri = "file://" + string.Join("/", path.Split('/').Select(Uri.EscapeDataString));
            Adb.Shell(serial, "am broadcast -a android.intent.action.MEDIA_SCANNER_SCAN_FILE -d " + Q(uri) + " >/dev/null 2>&1");
        }

        // ---------- shared ----------

        void Start(Action<string> work)
        {
            if (running) return;
            running = true;
            cancelled = false;
            SetBusy(true);
            Progress(0, 1);
            Task.Run(() =>
            {
                var serial = Serial();
                if (serial == null) { Say("Connect to the phone first (Connect by cable in the Daelink panel)."); return; }
                try { work(serial); }
                catch (Exception ex) { Say("Stopped: " + ex.Message); }
            }).ContinueWith(t => Ui(() => { running = false; SetBusy(false); UpdatePick(); pushGo.Enabled = pcList.Items.Count > 0; }));
        }

        void SetBusy(bool busy)
        {
            cancel.Enabled = busy;
            UseWaitCursor = busy;
            foreach (Control c in fromTab.Controls.Cast<Control>().Concat(toTab.Controls.Cast<Control>()))
                if (c is Button || c is RadioButton || c is TextBox) c.Enabled = !busy;
        }

        void Ui(Action a)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { if (InvokeRequired) BeginInvoke(a); else a(); } catch (ObjectDisposedException) { } catch (InvalidOperationException) { }
        }

        void Say(string text) => Ui(() => state.Text = text);

        void Progress(long done, long total) => Ui(() => bar.Value = (int)Math.Min(1000, done * 1000 / Math.Max(1, total)));

        static string S(int n) => n == 1 ? "" : "s";

        static string Bytes(long b)
        {
            if (b < 1024) return b + " B";
            if (b < 1024 * 1024) return (b / 1024.0).ToString("0") + " KB";
            if (b < 1024L * 1024 * 1024) return (b / 1048576.0).ToString("0.0") + " MB";
            return (b / 1073741824.0).ToString("0.00") + " GB";
        }

        Button Btn(string text, int x, int y, int w, Action click)
        {
            var b = new Button { Text = text, Location = new Point(x, y), Size = new Size(w, 30) };
            b.Click += (s, e) => click();
            return b;
        }

        static Label Lbl(string text, int x, int y) => new Label { Text = text, Location = new Point(x, y), AutoSize = true, Anchor = AnchorStyles.Bottom | AnchorStyles.Left };

        static Label Hint(string text, int x, int y, int w) =>
            new Label { Text = text, Location = new Point(x, y), Size = new Size(w, 34), ForeColor = Brand.Muted, Font = new Font("Segoe UI", 8.5f), Anchor = y > 300 ? AnchorStyles.Bottom | AnchorStyles.Left : AnchorStyles.Top | AnchorStyles.Left };

        static ListView NewList(Point at, Size size, params object[] cols)
        {
            var l = new ListView { Location = at, Size = size, View = View.Details, CheckBoxes = true, FullRowSelect = true, HideSelection = false, BorderStyle = BorderStyle.FixedSingle,
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right };
            for (int i = 0; i < cols.Length; i += 2) l.Columns.Add((string)cols[i], (int)cols[i + 1]);
            return l;
        }

        const int EM_SETCUEBANNER = 0x1501;
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, string l);
        static void SetCue(TextBox t, string cue) => t.HandleCreated += (s, e) => SendMessage(t.Handle, EM_SETCUEBANNER, (IntPtr)1, cue);

        // ---------- images ----------

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int ExtractIconEx(string file, int index, IntPtr[] large, IntPtr[] small, int n);

        static ImageList Icons(int px)
        {
            var list = new ImageList { ColorDepth = ColorDepth.Depth32Bit, ImageSize = new Size(px, px) };
            foreach (var index in new[] { 3, 0 }) // folder, document
            {
                var big = new IntPtr[1]; var small = new IntPtr[1];
                IntPtr h = IntPtr.Zero;
                if (ExtractIconEx("shell32.dll", index, big, small, 1) > 0) h = px > 16 ? big[0] : small[0];
                list.Images.Add(h != IntPtr.Zero ? new Bitmap(Icon.FromHandle(h).ToBitmap(), px, px) : new Bitmap(px, px));
            }
            return list;
        }

        static Bitmap Center(Image img, int px)
        {
            var b = new Bitmap(px, px);
            using (var g = Graphics.FromImage(b))
            {
                float k = Math.Min(1f, Math.Min((float)px / img.Width, (float)px / img.Height));
                int w = (int)(img.Width * k), h = (int)(img.Height * k);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(img, (px - w) / 2, (px - h) / 2, w, h);
            }
            return b;
        }

        /// <summary>A copy turned the right way up (camera EXIF orientation) and no larger than max px.</summary>
        static Bitmap Upright(Image img, int max)
        {
            const int Orientation = 0x0112;
            var turn = RotateFlipType.RotateNoneFlipNone;
            if (img.PropertyIdList.Contains(Orientation))
            {
                var o = img.GetPropertyItem(Orientation).Value[0];
                turn = o == 3 ? RotateFlipType.Rotate180FlipNone : o == 6 ? RotateFlipType.Rotate90FlipNone : o == 8 ? RotateFlipType.Rotate270FlipNone : turn;
            }
            float k = Math.Min(1f, (float)max / Math.Max(img.Width, img.Height));
            var b = new Bitmap(Math.Max(1, (int)(img.Width * k)), Math.Max(1, (int)(img.Height * k)));
            using (var g = Graphics.FromImage(b)) { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.DrawImage(img, 0, 0, b.Width, b.Height); }
            b.RotateFlip(turn);
            return b;
        }

        static Bitmap MakeThumb(string file, int px)
        {
            try
            {
                using (var fs = File.OpenRead(file))
                using (var img = Image.FromStream(fs))
                using (var up = Upright(img, px * 2))
                    return Center(up, px);
            }
            catch { }
            var shell = ShellThumb(file, px * 2, false); // videos, HEIC, PDFs: whatever Windows can thumbnail
            return shell == null ? null : Center(shell, px);
        }

        [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItemImageFactory { [PreserveSig] int GetImage(NativeSize size, int flags, out IntPtr bitmap); }
        [StructLayout(LayoutKind.Sequential)] struct NativeSize { public int cx, cy; }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        static extern void SHCreateItemFromParsingName(string path, IntPtr bc, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory item);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);

        /// <summary>The thumbnail Windows itself would show in File Explorer (video frame, PDF page, ...), or null.</summary>
        static Bitmap ShellThumb(string file, int px, bool iconOk)
        {
            IShellItemImageFactory f = null;
            try
            {
                SHCreateItemFromParsingName(file, IntPtr.Zero, typeof(IShellItemImageFactory).GUID, out f);
                IntPtr h;
                if (f.GetImage(new NativeSize { cx = px, cy = px }, iconOk ? 0 : 0x8 /* SIIGBF_THUMBNAILONLY */, out h) != 0 || h == IntPtr.Zero) return null;
                try { return Image.FromHbitmap(h); } finally { DeleteObject(h); }
            }
            catch { return null; }
            finally { if (f != null) Marshal.ReleaseComObject(f); }
        }
    }
}
