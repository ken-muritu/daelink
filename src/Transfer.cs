using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Daelink
{
    /// <summary>
    /// Files both ways. Browse the phone and tick what to bring over, or add laptop files and folders (or drop them in),
    /// pick where they go, and copy or move. Every file is checked by size before a move removes the original:
    /// phone files are deleted, laptop files go to the Recycle Bin. Nothing goes through the internet.
    /// </summary>
    sealed class TransferForm : Form
    {
        const string Root = "/storage/emulated/0";
        const int Hours6 = 6 * 3600 * 1000;

        static readonly string[][] Places =
        {
            new[] { "Camera", "DCIM/Camera" },
            new[] { "Screenshots", "DCIM/Screenshots" },
            new[] { "Downloads", "Download" },
            new[] { "Documents", "Documents" },
            new[] { "WhatsApp images", "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Images" },
            new[] { "WhatsApp video", "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Video" },
            new[] { "WhatsApp documents", "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Documents" },
            new[] { "Recordings", "Recordings" },
            new[] { "Music", "Music" },
            new[] { "Movies", "Movies" },
            new[] { "Pictures", "Pictures" },
            new[] { "All phone storage", "" },
        };
        static readonly string[] SendPlaces = { "Download", "Documents", "Pictures/Daelink", "Movies", "Music" };

        sealed class Entry { public string Path; public bool Dir; public long Size; public DateTime Time; }
        sealed class Local { public string File; public string Sub; public long Size; }

        readonly Func<string> getSerial;
        readonly Settings settings;
        readonly TabControl tabs = new TabControl { Location = new Point(12, 12), Size = new Size(596, 428) };
        readonly TabPage fromTab = new TabPage("From phone to laptop"), toTab = new TabPage("From laptop to phone");

        readonly ComboBox place = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(8, 11), Size = new Size(170, 26) };
        readonly Label pathLabel = new Label { Location = new Point(342, 15), Size = new Size(236, 20), ForeColor = Brand.Muted, AutoEllipsis = true };
        readonly ListView phoneList = NewList(new Point(8, 46), new Size(570, 214), "Name", 330, "Size", 90, "Date", 130);
        readonly Label pickInfo = new Label { Location = new Point(278, 276), Size = new Size(300, 20), ForeColor = Brand.Muted };
        readonly TextBox saveTo = new TextBox { Location = new Point(74, 311), Size = new Size(416, 26) };
        readonly RadioButton pullCopy = new RadioButton { Text = "Copy", Location = new Point(8, 348), AutoSize = true, Checked = true };
        readonly RadioButton pullMove = new RadioButton { Text = "Move", Location = new Point(76, 348), AutoSize = true };
        readonly CheckBox openWhenDone = new CheckBox { Text = "Open the folder when done", Location = new Point(150, 348), AutoSize = true, Checked = true };
        readonly Button pullGo = new Button { Text = "Copy to laptop", Location = new Point(420, 342), Size = new Size(158, 38) };

        readonly ListView pcList = NewList(new Point(8, 46), new Size(570, 236), "Name", 250, "Size", 90, "From", 210);
        readonly ComboBox sendTo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDown, Location = new Point(74, 297), Size = new Size(300, 26) };
        readonly RadioButton pushCopy = new RadioButton { Text = "Copy", Location = new Point(8, 348), AutoSize = true, Checked = true };
        readonly RadioButton pushMove = new RadioButton { Text = "Move", Location = new Point(76, 348), AutoSize = true };
        readonly Button pushGo = new Button { Text = "Send to phone", Location = new Point(420, 342), Size = new Size(158, 38) };

        readonly ProgressBar bar = new ProgressBar { Location = new Point(12, 452), Size = new Size(470, 20), Maximum = 1000 };
        readonly Button cancel = new Button { Text = "Stop", Location = new Point(494, 448), Size = new Size(114, 30), Enabled = false };
        readonly Label state = new Label { Location = new Point(12, 480), Size = new Size(596, 44) };

        string cwd = Root, sdRoot;
        volatile bool cancelled;
        bool running;

        public TransferForm(Func<string> getSerial, Settings settings)
        {
            this.getSerial = getSerial;
            this.settings = settings;
            Text = "Daelink · Files";
            Icon = Program.AppIcon;
            Font = new Font("Segoe UI", 9.5f);
            BackColor = Brand.Ivory;
            ClientSize = new Size(620, 530);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;

            // From phone
            foreach (var p in Places) place.Items.Add(p[0]);
            place.SelectedIndexChanged += (s, e) => Browse(PlacePath(place.SelectedIndex));
            var up = Btn("Up", 184, 9, 70, () => { if (cwd != Root && cwd != sdRoot) Browse(cwd.Substring(0, cwd.LastIndexOf('/'))); });
            var refresh = Btn("Refresh", 260, 9, 76, () => Browse(cwd));
            phoneList.DoubleClick += (s, e) => OpenEntry();
            phoneList.ItemCheck += (s, e) => BeginInvoke(new Action(UpdatePick));
            phoneList.ItemDrag += (s, e) => DragOut();
            var newest = Btn("Newest 10", 8, 270, 96, () => Pick(10));
            var all = Btn("All", 108, 270, 76, () => Pick(int.MaxValue));
            var none = Btn("None", 188, 270, 80, () => Pick(0));
            var saveLabel = new Label { Text = "Save to", Location = new Point(8, 314), AutoSize = true };
            saveTo.Text = string.IsNullOrWhiteSpace(settings.SaveTo) ? DefaultSaveTo : settings.SaveTo;
            var change = Btn("Change...", 496, 309, 82, () =>
            {
                using (var d = new FolderBrowserDialog { SelectedPath = saveTo.Text, Description = "Where should the phone's files go?" })
                    if (d.ShowDialog(this) == DialogResult.OK) saveTo.Text = d.SelectedPath;
            });
            pullMove.CheckedChanged += (s, e) => pullGo.Text = pullMove.Checked ? "Move to laptop" : "Copy to laptop";
            pullGo.Click += (s, e) => Pull();
            fromTab.Controls.AddRange(new Control[] { place, up, refresh, pathLabel, phoneList, newest, all, none, pickInfo,
                saveLabel, saveTo, change, pullCopy, pullMove, openWhenDone, pullGo,
                Hint("Move deletes each file from the phone once its copy here is checked. Drag files out to drop them anywhere.", 8, 374) });

            // To phone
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
            pcList.AllowDrop = toTab.AllowDrop = true;
            foreach (Control c in new Control[] { pcList, toTab })
            {
                c.DragEnter += (s, e) => e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
                c.DragDrop += (s, e) => AddLocal((string[])e.Data.GetData(DataFormats.FileDrop));
            }
            pcList.KeyDown += (s, e) => { if (e.KeyCode == Keys.Delete) remove.PerformClick(); };
            var sendLabel = new Label { Text = "Send to", Location = new Point(8, 300), AutoSize = true };
            foreach (var p in SendPlaces) sendTo.Items.Add(p);
            sendTo.Text = string.IsNullOrWhiteSpace(settings.SendTo) ? "Download" : settings.SendTo;
            pushMove.CheckedChanged += (s, e) => pushGo.Text = pushMove.Checked ? "Move to phone" : "Send to phone";
            pushGo.Click += (s, e) => Push();
            toTab.Controls.AddRange(new Control[] { add, addDir, remove, clear, Hint("or drag files and folders here", 404, 15),
                pcList, sendLabel, sendTo, Hint("Pick a folder or type one, e.g. Documents/School", 382, 300),
                pushCopy, pushMove, pushGo,
                Hint("Photos and videos show up in the phone's Gallery. Move sends each laptop file to the Recycle Bin once its phone copy is checked.", 8, 374) });

            tabs.TabPages.Add(fromTab);
            tabs.TabPages.Add(toTab);
            cancel.Click += (s, e) => { cancelled = true; Say("Stopping after the current file..."); };
            Controls.AddRange(new Control[] { tabs, bar, cancel, state });
            Brand.Apply(this);
            Brand.Primary(pullGo);
            Brand.Primary(pushGo);
            phoneList.SmallImageList = Icons();
            pcList.SmallImageList = phoneList.SmallImageList;

            Shown += (s, e) =>
            {
                var i = Array.FindIndex(Places, p => p[0] == settings.LastPlace);
                place.SelectedIndex = i < 0 ? 0 : i;
                FindSdCard();
            };
            FormClosing += (s, e) =>
            {
                if (!running) { settings.Save(); return; }
                e.Cancel = true;
                cancelled = true;
                Say("Finishing the current file, then you can close this window.");
            };
        }

        static string DefaultSaveTo => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Daelink");

        public void ShowSendTab() => tabs.SelectedTab = toTab;

        // ---------- browsing the phone ----------

        string PlacePath(int i)
        {
            if (i >= Places.Length) return sdRoot ?? Root; // "SD card"
            return Places[i][1] == "" ? Root : Root + "/" + Places[i][1];
        }

        void FindSdCard()
        {
            Task.Run(() =>
            {
                var serial = getSerial();
                if (serial == null) return null;
                var o = Adb.Shell(serial, "ls -d /storage/*-* 2>/dev/null");
                return o.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("/storage/"));
            }).ContinueWith(t => BeginInvoke(new Action(() =>
            {
                if (t.Result == null || sdRoot != null) return;
                sdRoot = t.Result;
                place.Items.Add("SD card");
                sendTo.Items.Add("SD card/Daelink");
            })));
        }

        static string Q(string s) => "'" + s.Replace("'", "'\\''") + "'";
        static string Leaf(string path) => path.Substring(path.TrimEnd('/').LastIndexOf('/') + 1);

        string Pretty(string p)
        {
            if (sdRoot != null && p.StartsWith(sdRoot)) return "SD card" + p.Substring(sdRoot.Length).Replace("/", " › ");
            return "Phone" + (p.StartsWith(Root) ? p.Substring(Root.Length) : p).Replace("/", " › ");
        }

        void Browse(string dir)
        {
            cwd = dir;
            pathLabel.Text = Pretty(dir);
            phoneList.Items.Clear();
            UpdatePick();
            Say("Reading " + Pretty(dir) + "...");
            if (place.SelectedIndex >= 0 && place.SelectedIndex < Places.Length) { settings.LastPlace = Places[place.SelectedIndex][0]; }
            Task.Run(() =>
            {
                var serial = getSerial();
                if (serial == null) return (string)null;
                return Adb.RunWait(60000, "-s", serial, "shell",
                    "find " + Q(dir) + " -mindepth 1 -maxdepth 1 -exec stat -c '%F|%Y|%s|%n' {} + 2>/dev/null");
            }).ContinueWith(t => BeginInvoke(new Action(() => Fill(dir, t.Result))));
        }

        void Fill(string dir, string output)
        {
            if (dir != cwd) return; // the user moved on
            if (output == null) { Say("Connect to the phone first (Connect by cable in the Daelink panel)."); return; }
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
                list.Add(new Entry { Path = p[3], Dir = isDir, Size = isDir ? 0 : size, Time = DateTimeOffset.FromUnixTimeSeconds(secs).LocalDateTime });
            }
            phoneList.BeginUpdate();
            foreach (var e in list.OrderByDescending(x => x.Dir).ThenByDescending(x => x.Time))
                phoneList.Items.Add(new ListViewItem(new[] { Leaf(e.Path), e.Dir ? "Folder" : Bytes(e.Size), e.Time.ToString("d MMM yyyy, HH:mm") }, e.Dir ? 0 : 1) { Tag = e });
            phoneList.EndUpdate();
            int files = list.Count(x => !x.Dir), dirs = list.Count - files;
            Say(list.Count == 0 ? "This folder is empty, or this phone doesn't have it." :
                files + " file" + (files == 1 ? "" : "s") + (dirs > 0 ? " and " + dirs + " folder" + (dirs == 1 ? "" : "s") : "") +
                ", newest first. Tick what you want, or double-click a folder to open it.");
            UpdatePick();
        }

        void Pick(int n)
        {
            int i = 0;
            foreach (ListViewItem it in phoneList.Items)
                it.Checked = !((Entry)it.Tag).Dir && i++ < n;
            UpdatePick();
        }

        List<Entry> Ticked() => phoneList.CheckedItems.Cast<ListViewItem>().Select(i => (Entry)i.Tag).ToList();

        void UpdatePick()
        {
            var t = Ticked();
            pickInfo.Text = t.Count == 0 ? "Nothing ticked yet" :
                t.Count + " ticked · " + Bytes(t.Sum(e => e.Size)) + (t.Any(e => e.Dir) ? " + folders" : "");
            pullGo.Enabled = t.Count > 0 && !running;
        }

        void OpenEntry()
        {
            if (phoneList.SelectedItems.Count == 0 || running) return;
            var e = (Entry)phoneList.SelectedItems[0].Tag;
            if (e.Dir) { Browse(e.Path); return; }
            // Preview: copy to a temp folder and open with the laptop's default app.
            Say("Opening " + Leaf(e.Path) + "...");
            Task.Run(() =>
            {
                var serial = getSerial();
                if (serial == null) return null;
                var dir = Path.Combine(Path.GetTempPath(), "Daelink-preview");
                Directory.CreateDirectory(dir);
                var f = Path.Combine(dir, Leaf(e.Path));
                Adb.RunWait(Hours6, "-s", serial, "pull", e.Path, f);
                return File.Exists(f) ? f : null;
            }).ContinueWith(t => BeginInvoke(new Action(() =>
            {
                if (t.Result == null) { Say("Couldn't open that file."); return; }
                try { Process.Start(t.Result); Say("Opened a preview copy. Use Copy to laptop to keep it."); }
                catch (Exception ex) { Say("No app on this laptop opens that file: " + ex.Message); }
            })));
        }

        /// <summary>Drag files out of the phone list straight into Explorer, the desktop, an email or a chat.</summary>
        void DragOut()
        {
            if (running) return;
            var picked = phoneList.SelectedItems.Cast<ListViewItem>().Select(i => (Entry)i.Tag).Where(e => !e.Dir).ToList();
            if (picked.Count == 0) return;
            if (picked.Sum(e => e.Size) > 300L * 1024 * 1024) { Say("That's a lot to drag. Tick the files and use Copy to laptop instead."); return; }
            var serial = getSerial();
            if (serial == null) { Say("Connect to the phone first."); return; }
            var dir = Path.Combine(Path.GetTempPath(), "Daelink-drag", DateTime.Now.Ticks.ToString());
            Directory.CreateDirectory(dir);
            UseWaitCursor = true;
            Say("Getting " + picked.Count + " file" + (picked.Count == 1 ? "" : "s") + " ready to drop...");
            Application.DoEvents();
            var files = new List<string>();
            foreach (var e in picked)
            {
                var f = Path.Combine(dir, Leaf(e.Path));
                Adb.RunWait(Hours6, "-s", serial, "pull", "-a", e.Path, f);
                if (File.Exists(f) && new FileInfo(f).Length == e.Size) files.Add(f);
            }
            UseWaitCursor = false;
            if (files.Count == 0) { Say("Couldn't get those files from the phone."); return; }
            Say("Drop them wherever you want them.");
            phoneList.DoDragDrop(new DataObject(DataFormats.FileDrop, files.ToArray()), DragDropEffects.Copy);
        }

        // ---------- phone to laptop ----------

        void Pull()
        {
            var items = Ticked();
            if (items.Count == 0) { Say("Tick the files you want first."); return; }
            var dest = saveTo.Text.Trim();
            try { Directory.CreateDirectory(dest); }
            catch (Exception ex) { Say("Can't save to that folder: " + ex.Message); return; }
            bool move = pullMove.Checked;
            if (move && MessageBox.Show(this, "Move " + items.Count + " item" + (items.Count == 1 ? "" : "s") + " to " + dest + "?\n\n" +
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
                    Say((move ? "Moving " : "Copying ") + (i + 1) + " of " + items.Count + ": " + Leaf(e.Path) + " (" + Bytes(e.Size) + ")");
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
                Say((cancelled ? "Stopped. " : "Done. ") + (move ? "Moved " : "Copied ") + ok + " item" + (ok == 1 ? "" : "s") +
                    " (" + Bytes(done) + ") to " + dest + " in " + secs + " s" +
                    (skipped > 0 ? "; " + skipped + " were already there" : "") +
                    (failed > 0 ? "; " + failed + " didn't check out and were left on the phone" : "") + ".");
                if (open && first != null) Process.Start("explorer.exe", "/select,\"" + first + "\"");
                if (move) BeginInvoke(new Action(() => Browse(cwd)));
            });
        }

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
            if (!running) Say(q.Count == 0 ? "Add files or folders, or drag them in." : q.Count + " file" + (q.Count == 1 ? "" : "s") + " ready · " + Bytes(q.Sum(l => l.Size)));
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
            if (move && MessageBox.Show(this, "Move " + q.Count + " file" + (q.Count == 1 ? "" : "s") + " to " + Pretty(folder) + "?\n\n" +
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
                    Say((move ? "Moving " : "Sending ") + (i + 1) + " of " + q.Count + ": " + Path.GetFileName(l.File) + " (" + Bytes(l.Size) + ")");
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
                BeginInvoke(new Action(() =>
                {
                    foreach (ListViewItem it in pcList.Items.Cast<ListViewItem>().ToList())
                        if (sent.Contains((Local)it.Tag)) pcList.Items.Remove(it);
                }));
                Say((cancelled ? "Stopped. " : "Done. ") + (move ? "Moved " : "Sent ") + ok + " file" + (ok == 1 ? "" : "s") +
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
                var serial = getSerial();
                if (serial == null) { Say("Connect to the phone first (Connect by cable in the Daelink panel)."); return; }
                try { work(serial); }
                catch (Exception ex) { Say("Stopped: " + ex.Message); }
            }).ContinueWith(t => BeginInvoke(new Action(() => { running = false; SetBusy(false); UpdatePick(); pushGo.Enabled = pcList.Items.Count > 0; })));
        }

        void SetBusy(bool busy)
        {
            cancel.Enabled = busy;
            UseWaitCursor = busy;
            foreach (Control c in fromTab.Controls.Cast<Control>().Concat(toTab.Controls.Cast<Control>()))
                if (c is Button || c is RadioButton || c is ComboBox || c is TextBox) c.Enabled = !busy;
        }

        void Say(string text)
        {
            if (IsDisposed) return;
            if (InvokeRequired) { BeginInvoke(new Action(() => Say(text))); return; }
            state.Text = text;
        }

        void Progress(long done, long total)
        {
            if (InvokeRequired) { BeginInvoke(new Action(() => Progress(done, total))); return; }
            bar.Value = (int)Math.Min(1000, done * 1000 / Math.Max(1, total));
        }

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

        static Label Hint(string text, int x, int y) =>
            new Label { Text = text, Location = new Point(x, y), Size = new Size(570 - x + 8, 34), ForeColor = Brand.Muted, Font = new Font("Segoe UI", 8.5f) };

        static ListView NewList(Point at, Size size, params object[] cols)
        {
            var l = new ListView { Location = at, Size = size, View = View.Details, CheckBoxes = true, FullRowSelect = true, HideSelection = false, BorderStyle = BorderStyle.FixedSingle };
            for (int i = 0; i < cols.Length; i += 2) l.Columns.Add((string)cols[i], (int)cols[i + 1]);
            return l;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int ExtractIconEx(string file, int index, IntPtr[] large, IntPtr[] small, int n);

        static ImageList Icons()
        {
            var list = new ImageList { ColorDepth = ColorDepth.Depth32Bit, ImageSize = new Size(16, 16) };
            foreach (var index in new[] { 3, 0 }) // folder, document
            {
                var small = new IntPtr[1];
                if (ExtractIconEx("shell32.dll", index, null, small, 1) > 0 && small[0] != IntPtr.Zero)
                    list.Images.Add(Icon.FromHandle(small[0]).ToBitmap());
                else list.Images.Add(new Bitmap(16, 16));
            }
            return list;
        }
    }
}
