// The window: the USB drives on the left; on the right what is known about the selected one, what the program
// advises to do with it (one main button, the rest as small links) and the test that is running.
// Tests run as separate hidden processes of this same exe, so that each one survives the others' troubles; they stop
// when the window closes (it asks first). A full test resumes later, also after the PC was turned off.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace MyFlashTest
{
    class RowView
    {
        public string State = "", Progress = "", Speed = "", Result = "", ResultKind = "";
        public double Percent = -1;
        public Dictionary<string, object> Live, Last;
        public List<string> Lines = new List<string>();
    }

    // What the program advises for the selected drive.
    class Advice
    {
        public string Text = "";
        public bool Warning;
        public string Main = "";                  // the main button; "" = none
        public Action MainAction;
        public bool Formats, ChoosesSize;         // some action formats (the options apply), one at a size to choose
        public readonly List<KeyValuePair<string, Action>> Others = new List<KeyValuePair<string, Action>>();
        public void Other(string text, Action action) { Others.Add(new KeyValuePair<string, Action>(text, action)); }
        public string Signature { get { return Text + "|" + Main + "|" + string.Join("|", Others.Select(o => o.Key)); } }
    }

    class MainForm : Form
    {
        readonly IDrives drives;
        readonly ListView list = new ListView();
        readonly RichTextBox facts = new RichTextBox();
        readonly TextBox linesText = new TextBox();          // the last lines of the test's log: selectable too      // the name and the facts: selectable, the ids can be copied
        readonly Panel factsArea = new Panel();              // the facts, with the files box over their right side
        readonly Label adviceText = new Label(), progressText = new Label(), statusLine = new Label();
        readonly Button mainButton = new Button();
        readonly FlowLayoutPanel optionsLine = new FlowLayoutPanel(), others = new FlowLayoutPanel();
        readonly Label optionsText = new Label(), filesTitle = new Label();
        readonly ListView files = new ListView();
        readonly ImageList icons = new ImageList();
        readonly FlowLayoutPanel filesBox = new FlowLayoutPanel();
        readonly LinkLabel optionsChange = new LinkLabel();
        readonly TableLayoutPanel optionsPanel = new TableLayoutPanel();
        readonly ComboBox fileSystem = new ComboBox();
        readonly TextBox volumeLabel = new TextBox();
        readonly RadioButton sizeFound = new RadioButton(), sizeDeclared = new RadioButton(), sizeCustom = new RadioButton();
        readonly NumericUpDown sizeMB = new NumericUpDown();
        readonly ProgressBar progress = new ProgressBar();
        readonly CheckBox autoResume = new CheckBox();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();

        readonly Dictionary<string, DateTime> lastAutoStart = new Dictionary<string, DateTime>();
        List<DeviceRow> devices = new List<DeviceRow>();
        Dictionary<string, RowView> views = new Dictionary<string, RowView>();
        Advice advice;
        string adviceSignature = "", optionsFor = "";
        bool exiting, catalogWarned;
        int tick;

        public MainForm(IDrives drives, EventWaitHandle showRequest)
        {
            this.drives = drives;
            ShowTitle(0);
            Font = new Font("Segoe UI", 9.5f);
            ClientSize = new Size(874, 560);
            MinimumSize = new Size(800, 480);
            Height = MinimumSize.Height;           // it opens as low as it can be: all of it still shows
            StartPosition = FormStartPosition.CenterScreen;
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);

            list.View = View.Details; list.FullRowSelect = true; list.MultiSelect = false; list.HideSelection = false;
            list.Dock = DockStyle.Fill;
            list.Columns.Add("Drive", 56); list.Columns.Add("Name", 130); list.Columns.Add("Size", 64); list.Columns.Add("State", 180);
            list.SelectedIndexChanged += delegate { ShowSelected(); };
            // taller rows: an empty image list sets their height
            ImageList rowHeight = new ImageList(); rowHeight.ImageSize = new Size(1, 32); list.SmallImageList = rowHeight;
            // a click on a column sorts by it, a second click the other way round
            list.ColumnClick += delegate(object o, ColumnClickEventArgs e)
            {
                RowSorter s = list.ListViewItemSorter as RowSorter;
                list.ListViewItemSorter = new RowSorter(e.Column, s != null && s.Column == e.Column ? !s.Descending : false);
            };

            SplitContainer split = new SplitContainer();
            split.Dock = DockStyle.Fill; split.Panel1.Controls.Add(list); split.Panel2.Controls.Add(BuildSide());
            split.FixedPanel = FixedPanel.Panel1;
            Load += delegate { split.SplitterDistance = 440; };

            FlowLayoutPanel bottom = new FlowLayoutPanel();
            bottom.Dock = DockStyle.Bottom; bottom.Height = 40; bottom.Padding = new Padding(6, 4, 6, 4);
            Button catalog = new Button(); catalog.Text = "Catalog"; catalog.AutoSize = true;
            catalog.Click += delegate { OpenPath(drives.CatalogFile()); };
            Button log = new Button(); log.Text = "Log"; log.AutoSize = true;
            log.Click += delegate { OpenPath(drives.LogFile()); };
            autoResume.Text = "Resume half-done tests automatically"; autoResume.AutoSize = true; autoResume.Checked = true;
            ToolTip tip = new ToolTip(); tip.AutoPopDelay = 30000;
            tip.SetToolTip(autoResume,
                "A test that stopped halfway (window closed, PC turned off, drive unplugged)\r\n" +
                "goes on from where it was as soon as the drive is plugged in again.\r\n\r\n" +
                "Only tests started by this program: the full test keeps its progress in a MyFlashTest\r\n" +
                "folder on the drive, the low-level test in a file next to the program.\r\n" +
                "A test you stopped with Stop does not resume by itself: use its Resume button.");
            autoResume.Margin = new Padding(16, 7, 3, 3);
            bottom.Controls.Add(catalog); bottom.Controls.Add(log); bottom.Controls.Add(autoResume);
            statusLine.Dock = DockStyle.Bottom; statusLine.Height = 22; statusLine.Padding = new Padding(8, 0, 0, 0);

            Controls.Add(split); Controls.Add(bottom); Controls.Add(statusLine);


            timer.Interval = 1000;
            timer.Tick += delegate
            {
                tick++;
                try { RefreshView(tick % 4 == 0); } catch (Exception e) { statusLine.Text = "Refresh error: " + e.Message; }
            };
            Shown += delegate
            {
                RefreshView(true);
                if (list.Items.Count > 0) list.Items[0].Selected = true;
                ShowSelected();
                timer.Start();
            };
            FormClosing += OnClosing;

            // a second launch of the program asks this window to come forward
            Thread listener = new Thread(delegate ()
            {
                while (true)
                {
                    showRequest.WaitOne();
                    try { BeginInvoke(new Action(ShowAgain)); } catch { return; }
                }
            });
            listener.IsBackground = true;
            listener.Start();
        }

        Control BuildSide()
        {
            TableLayoutPanel side = new TableLayoutPanel();
            side.Dock = DockStyle.Fill; side.Padding = new Padding(10, 6, 10, 6); side.ColumnCount = 1; side.AutoScroll = true;
            const int width = 400;
            titleFont = new Font(Font.FontFamily, 12f, FontStyle.Bold);
            facts.ReadOnly = true; facts.BorderStyle = BorderStyle.None; facts.BackColor = SystemColors.Control; facts.TabStop = false;
            facts.ScrollBars = RichTextBoxScrollBars.None; facts.WordWrap = true; facts.DetectUrls = false;
            facts.Location = new Point(0, 0); facts.Width = width;
            facts.ContentsResized += delegate(object o, ContentsResizedEventArgs e) { facts.Height = e.NewRectangle.Height + 2; PlaceFiles(); };
            factsArea.Width = width; factsArea.Margin = new Padding(3, 0, 3, 0);

            // the user's files, like in Explorer: what an erase would destroy
            filesTitle.AutoSize = true; filesTitle.ForeColor = Color.Firebrick; filesTitle.Font = new Font(Font, FontStyle.Bold); filesTitle.Margin = new Padding(0, 0, 0, 2);
            SetUpFilesList(files, 190, 78);
            files.DoubleClick += delegate { DeviceRow d = Selected(); if (d != null && !drives.Demo && d.Drive.Letter != "") OpenPath(d.Drive.Root); };
            icons.ColorDepth = ColorDepth.Depth32Bit; icons.ImageSize = new Size(16, 16);
            filesBox.AutoSize = true; filesBox.FlowDirection = FlowDirection.TopDown; filesBox.WrapContents = false; filesBox.Margin = new Padding(0);
            filesBox.Controls.Add(filesTitle); filesBox.Controls.Add(files);
            factsArea.Controls.Add(filesBox); factsArea.Controls.Add(facts);
            adviceText.AutoSize = true; adviceText.MaximumSize = new Size(width, 0); adviceText.Margin = new Padding(3, 4, 3, 6);

            mainButton.AutoSize = true; mainButton.Font = new Font(Font.FontFamily, 10f, FontStyle.Bold); mainButton.Padding = new Padding(8, 3, 8, 3);
            mainButton.Click += delegate { if (advice != null && advice.MainAction != null) advice.MainAction(); };

            // the options of the format: one line, opened on the spot by "change"
            optionsLine.AutoSize = true; optionsLine.WrapContents = false; optionsLine.Margin = new Padding(0);
            optionsText.AutoSize = true; optionsText.Margin = new Padding(3, 4, 3, 3); optionsText.ForeColor = SystemColors.GrayText;
            optionsChange.Text = "change"; optionsChange.AutoSize = true; optionsChange.Margin = new Padding(3, 4, 3, 3);
            optionsChange.LinkClicked += delegate { optionsPanel.Visible = !optionsPanel.Visible; optionsChange.Text = optionsPanel.Visible ? "close" : "change"; };
            optionsLine.Controls.Add(optionsText); optionsLine.Controls.Add(optionsChange);

            optionsPanel.AutoSize = true; optionsPanel.ColumnCount = 2; optionsPanel.Visible = false; optionsPanel.Margin = new Padding(12, 0, 3, 6);
            fileSystem.DropDownStyle = ComboBoxStyle.DropDownList; fileSystem.Items.AddRange(new object[] { "exFAT", "FAT32", "NTFS" }); fileSystem.SelectedIndex = 0; fileSystem.Width = 90;
            volumeLabel.Width = 140; volumeLabel.MaxLength = 11;
            sizeMB.Minimum = 1; sizeMB.Maximum = 1; sizeMB.ThousandsSeparator = true; sizeMB.Width = 110;
            foreach (RadioButton r in new[] { sizeFound, sizeDeclared, sizeCustom }) { r.AutoSize = true; r.CheckedChanged += delegate { sizeMB.Enabled = sizeCustom.Checked; UpdateOptionsText(); }; }
            sizeCustom.Text = "Custom (MB):";
            fileSystem.SelectedIndexChanged += delegate { UpdateOptionsText(); };
            volumeLabel.TextChanged += delegate { UpdateOptionsText(); };
            sizeMB.ValueChanged += delegate { UpdateOptionsText(); };
            optionsPanel.Controls.Add(Caption("File system"), 0, 0); optionsPanel.Controls.Add(fileSystem, 1, 0);
            optionsPanel.Controls.Add(Caption("Label"), 0, 1); optionsPanel.Controls.Add(volumeLabel, 1, 1);
            optionsPanel.Controls.Add(Caption("Size"), 0, 2); optionsPanel.Controls.Add(sizeFound, 1, 2);
            optionsPanel.Controls.Add(sizeDeclared, 1, 3);
            FlowLayoutPanel custom = new FlowLayoutPanel(); custom.AutoSize = true; custom.WrapContents = false; custom.Margin = new Padding(0);
            custom.Controls.Add(sizeCustom); custom.Controls.Add(sizeMB);
            optionsPanel.Controls.Add(custom, 1, 4);

            others.AutoSize = true; others.MaximumSize = new Size(width, 0); others.Margin = new Padding(0, 2, 0, 6);

            progress.Height = 16; progress.Width = width; progress.Maximum = 1000;
            progressText.AutoSize = true; progressText.MaximumSize = new Size(width, 0);
            linesText.Font = new Font("Consolas", 8.5f); linesText.ForeColor = SystemColors.GrayText; linesText.BackColor = SystemColors.Control;
            linesText.ReadOnly = true; linesText.Multiline = true; linesText.WordWrap = false; linesText.BorderStyle = BorderStyle.None; linesText.TabStop = false;
            linesText.Width = width; linesText.Height = WorkerStatus.LineCount * linesText.Font.Height + 4;
            linesText.KeyDown += delegate(object o, KeyEventArgs e) { if (e.Control && e.KeyCode == Keys.A) { linesText.SelectAll(); e.SuppressKeyPress = true; } };

            foreach (Control c in new Control[] { factsArea, Rule(), adviceText, mainButton, optionsLine, optionsPanel, others, Rule(), progress, progressText, linesText })
                side.Controls.Add(c);
            return side;
        }

        const int PBM_SETSTATE = 0x410, PBST_NORMAL = 1, PBST_PAUSED = 3;
        int barState = PBST_NORMAL;

        // A test that is not running: a still, yellow bar (Windows' paused state), not the moving green one.
        // The state goes first: a value set before it is not drawn (and the value is set again to be redrawn).
        void SetBar(int state, int value)
        {
            if (state != barState)
            {
                Native.SendMessage(progress.Handle, PBM_SETSTATE, (IntPtr)state, IntPtr.Zero);
                barState = state;
                if (value > 0) progress.Value = value - 1;
            }
            progress.Value = value;
        }

        // Sorts the list by a column: sizes as numbers, the rest as text with the numbers in it in order (disk 9 before disk 10)
        sealed class RowSorter : System.Collections.IComparer
        {
            public readonly int Column;
            public readonly bool Descending;
            public RowSorter(int column, bool descending) { Column = column; Descending = descending; }

            public int Compare(object x, object y)
            {
                ListViewItem a = (ListViewItem)x, b = (ListViewItem)y;
                int r = Column == 2 ? ((DeviceRow)a.Tag).Drive.DiskSize.CompareTo(((DeviceRow)b.Tag).Drive.DiskSize) : Natural(a.SubItems[Column].Text, b.SubItems[Column].Text);
                if (r == 0) r = Natural(a.Name, b.Name);
                return Descending ? -r : r;
            }

            static int Natural(string a, string b)
            {
                return string.Compare(PadNumbers(a), PadNumbers(b), StringComparison.OrdinalIgnoreCase);
            }

            static string PadNumbers(string s) { return System.Text.RegularExpressions.Regex.Replace(s, @"\d+", m => m.Value.PadLeft(12, '0')); }
        }

        // The title says what the program can do (several drives at once, tests that go on later) and how many tests run:
        // it shows also on the taskbar button.
        void ShowTitle(int running)
        {
            string text = "MyFlashTest - parallel, resumable tests" +
                (running == 1 ? " - 1 test running" : running > 1 ? string.Format(" - {0} tests running", running) : "") +
                (drives.Demo ? " - DEMO: made-up drives, nothing is written" : "");
            if (Text != text) Text = text;
        }

        static Label Caption(string text) { Label l = new Label(); l.Text = text; l.AutoSize = true; l.Margin = new Padding(3, 6, 6, 3); return l; }
        static Label Rule() { Label l = new Label(); l.BorderStyle = BorderStyle.Fixed3D; l.AutoSize = false; l.Height = 2; l.Width = 400; l.Margin = new Padding(3, 6, 3, 6); return l; }

        // --- data ---------------------------------------------------------------------------
        static object Get(Dictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) ? v : null; }
        static string Str(Dictionary<string, object> d, string k) { return Convert.ToString(Get(d, k) ?? ""); }
        static double Num(Dictionary<string, object> d, string k) { object v = Get(d, k); return v == null ? 0 : Convert.ToDouble(v); }

        static string FormatMB(double mb) { return mb >= 1024 ? string.Format("{0:N1} GB", mb / 1024) : string.Format("{0:N0} MB", mb); }
        static string FormatEta(double seconds)
        {
            if (seconds <= 0 || double.IsInfinity(seconds) || double.IsNaN(seconds)) return "";
            TimeSpan t = TimeSpan.FromSeconds(seconds);
            return t.TotalHours >= 1 ? string.Format("{0}h {1:D2}m", (int)t.TotalHours, t.Minutes) : string.Format("{0}m {1:D2}s", t.Minutes, t.Seconds);
        }
        static readonly Dictionary<string, string> phaseNames = new Dictionary<string, string> { { "write", "writing" }, { "verify", "verifying" }, { "done", "result to be written" } };

        // the partition's end in MB: what the volume covers of the disk
        static long PartitionEndMB(FlashDrive f) { return (f.PartitionOffset + f.PartitionSize) >> 20; }
        // formatted beyond the capacity that holds data (1 MB of slack for the partition's start)
        static bool TooBig(DeviceRow d) { return d.Tested != null && d.Drive.Letter != "" && PartitionEndMB(d.Drive) > d.Tested.GoodMB + 1; }

        RowView MakeView(DeviceRow dev, List<Dictionary<string, object>> statuses, List<string> currentLetters)
        {
            string letter = dev.Drive.Letter;
            // same device (PnpId) and same letter; if the test's letter is gone (drive plugged in again) the device is enough.
            // The low-level test and the format have no letter: they belong to every volume of their disk.
            List<Dictionary<string, object>> mine = statuses.Where(s =>
            {
                string sl = Str(s, "Letter"), pnp = Str(s, "PnpId");
                if (pnp != "") return pnp == dev.Drive.PnpId && (sl == letter || sl == "" || !currentLetters.Contains(sl));
                return letter != "" && sl == letter;
            }).OrderByDescending(s => (DateTime)s["FileTime"]).ToList();
            RowView v = new RowView();
            v.Live = mine.FirstOrDefault(s => (bool)s["Alive"]);
            // last real result (not 'stopped' nor a process that died halfway: the state says those)
            v.Last = mine.FirstOrDefault(s => !(bool)s["Alive"] && Convert.ToBoolean(Get(s, "Ended") ?? false) && !Str(s, "Result").StartsWith("STOPPED"));
            if (v.Last != null)
            {
                v.Result = Str(v.Last, "Result"); v.ResultKind = Str(v.Last, "Kind");
                if (Get(v.Last, "WriteMBs") != null) v.Speed = string.Format("write {0:N1} MB/s, read {1:N1} MB/s", Num(v.Last, "WriteMBs"), Num(v.Last, "ReadMBs"));
            }
            Dictionary<string, object> latest = v.Live ?? mine.FirstOrDefault();
            IEnumerable lines = Get(latest, "Lines") as IEnumerable;
            if (lines != null) foreach (object o in lines) v.Lines.Add(Convert.ToString(o));

            if (!dev.Media) { v.State = "no card"; return v; }
            if (v.Live != null)
            {
                string kind = Str(v.Live, "Kind"), phase = Str(v.Live, "Phase"), message = Str(v.Live, "Message");
                double done = Num(v.Live, "DoneMB"), total = Num(v.Live, "TotalMB"), mbs = Num(v.Live, "MBs");
                v.State = kind + ": " + phase;
                if (total > 0)
                {
                    v.Percent = done / total;
                    v.State += string.Format(" {0:N0}%", 100 * v.Percent);
                }
                if (message != "") v.Progress = message;
                else if (total > 0) v.Progress = kind == "quick" ? string.Format("{0} / {1} points", done, total) : string.Format("{0} / {1}", FormatMB(done), FormatMB(total));
                v.Speed = "";
                if (mbs > 0)
                {
                    v.Speed = string.Format("{0:N1} MB/s", mbs);
                    // full test while writing: the whole read-back is still to come (estimated at the same speed)
                    double left = (total - done) / mbs;
                    if (kind == "full" && phase == "writing") left += total / mbs;
                    string eta = FormatEta(left);
                    if (eta != "") v.Speed += ", " + eta + " left";
                }
                return v;
            }
            LowLevelState low = dev.LowLevel;
            if (low != null && low.HalfDone)
            {
                v.State = "low-level half done" + (low.Paused ? ", stopped" : "");
                v.Progress = string.Format("Stopped while {0}: {1:N0} of {2:N0} MB", low.Phase == "write" ? "writing" : "reading", low.NextBlock, low.Blocks);
                v.Percent = low.Blocks > 0 ? (double)low.NextBlock / low.Blocks : -1;
                return v;
            }
            if (dev.State != null)
            {
                FullState s = dev.State;
                long files = s.Phase == "verify" ? s.FilesVerified : s.FilesWritten;
                long done = Math.Min(files * s.FileMB, s.TotalBlocks);
                v.State = "full test half done" + (s.Paused ? ", stopped" : "");
                string pn; phaseNames.TryGetValue(s.Phase ?? "", out pn);
                v.Progress = string.Format("Stopped while {0}: {1} of {2}", pn, FormatMB(done), FormatMB(s.TotalBlocks));
                v.Percent = s.TotalBlocks > 0 ? (double)done / s.TotalBlocks : -1;
                return v;
            }
            TestedDrive t = dev.Tested;
            if (v.Result.StartsWith("ERROR") || v.Result.StartsWith("NOT STARTED")) v.State = "error";
            else if (TooBig(dev)) v.State = string.Format("{0}: format to {1:N0} MB", t.Verdict, t.GoodMB);
            else if (t != null) v.State = t.Verdict == "OK" ? "OK" : string.Format("{0}, {1} real", t.Verdict, FormatMB(t.GoodMB));
            else if (v.Result.StartsWith("OK") && (v.ResultKind == "quick" || v.ResultKind == "full")) v.State = "OK (free space)";
            else if (v.Result.StartsWith("FAKE") || v.Result.StartsWith("FAULTY")) v.State = "FAKE OR FAULTY";
            else if (letter == "") v.State = "no partition";
            else if (!dev.Drive.Readable) v.State = "file system not readable";
            else v.State = dev.Empty ? "empty, not tested" : "has files, not tested";
            return v;
        }

        void RefreshView(bool rescan)
        {
            if (rescan)
            {
                devices = drives.Scan();
                foreach (DeviceRow d in devices) if (d.Media) d.Tested = drives.Tested(d.Drive);
            }
            List<Dictionary<string, object>> statuses = drives.Statuses();
            WarnCatalogBusy(drives.CatalogBusy);
            List<string> currentLetters = devices.Select(d => d.Drive.Letter).Where(l => l != "").ToList();
            views = devices.ToDictionary(d => d.Key, d => MakeView(d, statuses, currentLetters));

            // automatic resume of half-done full tests
            if (autoResume.Checked && rescan)
            {
                foreach (DeviceRow d in devices)
                {
                    FullState s = d.State;
                    if (s == null || s.Paused || views[d.Key].Live != null) continue;
                    DateTime t;
                    if (lastAutoStart.TryGetValue(d.Drive.Letter, out t) && (DateTime.Now - t).TotalSeconds < 60) continue;
                    if (TestMutex.IsRunning(s.Seed)) continue;      // a worker whose status file was not readable just now
                    lastAutoStart[d.Drive.Letter] = DateTime.Now;
                    drives.Start("full " + d.Drive.Letter + ":");
                }
                foreach (DeviceRow d in devices.Where(x => x.LowLevel != null && x.LowLevel.HalfDone && !x.LowLevel.Paused))
                {
                    if (DiskBusyLive(d)) continue;
                    string key = "low-level " + d.Drive.PnpId;
                    DateTime t;
                    if (lastAutoStart.TryGetValue(key, out t) && (DateTime.Now - t).TotalSeconds < 60) continue;
                    lastAutoStart[key] = DateTime.Now;
                    drives.Start("lowlevel " + d.Drive.DiskNumber + " --yes-erase");
                }
            }

            ShowTitle(views.Values.Count(x => x.Live != null));
            // A test that erases a drive changes its row (R: becomes disk 24, then R: again): the new row takes the old
            // one's place and stays selected, it does not jump to the end of the list.
            int selectedDisk = list.SelectedItems.Count > 0 ? ((DeviceRow)list.SelectedItems[0].Tag).Drive.DiskNumber : -1;
            list.BeginUpdate();
            foreach (ListViewItem item in list.Items.Cast<ListViewItem>().ToList())
                if (!devices.Any(d => d.Key == item.Name)) list.Items.Remove(item);
            foreach (DeviceRow d in devices)
            {
                RowView v = views[d.Key];
                string name = d.Drive.Label != "" ? d.Drive.Label : d.Drive.Model;
                string[] texts = { d.Key, name, d.Drive.DiskSize > 0 ? FormatMB(d.Drive.SizeMB) : "", v.State };
                ListViewItem item = list.Items[d.Key];
                if (item == null)
                {
                    item = new ListViewItem(texts); item.Name = d.Key;
                    list.Items.Insert(Math.Min(devices.IndexOf(d), list.Items.Count), item);
                }
                else for (int i = 1; i < texts.Length; i++) if (item.SubItems[i].Text != texts[i]) item.SubItems[i].Text = texts[i];
                Color c = v.Live != null ? SystemColors.WindowText
                    : v.State.StartsWith("FAKE") || v.State.StartsWith("FAULTY") || v.State == "error" ? Color.Firebrick
                    : v.State.StartsWith("OK") ? Color.DarkGreen : SystemColors.WindowText;
                if (item.ForeColor != c) item.ForeColor = c;
                item.Tag = d;
            }
            if (list.ListViewItemSorter != null) list.Sort();
            list.EndUpdate();
            if (list.SelectedItems.Count == 0 && list.Items.Count > 0)
            {
                ListViewItem same = list.Items.Cast<ListViewItem>().FirstOrDefault(x => ((DeviceRow)x.Tag).Drive.DiskNumber == selectedDisk);
                (same ?? list.Items[0]).Selected = true;
            }
            ShowSelected();
        }

        // A test is waiting because the catalog is open in another program: say it once, without blocking the refresh.
        void WarnCatalogBusy(bool busy)
        {
            if (!busy) { catalogWarned = false; return; }
            if (catalogWarned) return;
            catalogWarned = true;
            BeginInvoke(new Action(delegate { MessageBox.Show(this, Catalog.BusyMessage + "\r\n\r\n" + Paths.Catalog, "MyFlashTest", MessageBoxButtons.OK, MessageBoxIcon.Warning); }));
        }

        DeviceRow Selected()
        {
            if (list.SelectedItems.Count == 0) return null;
            string key = list.SelectedItems[0].Name;
            return devices.FirstOrDefault(d => d.Key == key);
        }

        // --- the right side -------------------------------------------------------------------
        void ShowSelected()
        {
            DeviceRow d = Selected();
            RowView v = d == null || !views.ContainsKey(d.Key) ? null : views[d.Key];
            if (d == null || v == null)
            {
                filesBox.Visible = false; ShowFacts("Select a drive", new List<string>()); ShowAdvice(new Advice());
                progress.Visible = false; progressText.Text = ""; linesText.Text = ""; linesText.Visible = false;
                return;
            }
            FlashDrive f = d.Drive;
            ShowFiles(d);
            ShowFacts(d.Key + "  " + (f.Label != "" ? f.Label : f.Model), Facts(d, v));
            if (optionsFor != d.Key) ResetOptions(d);
            ShowAdvice(Advise(d, v));

            progress.Visible = v.Percent >= 0;
            if (v.Percent >= 0) SetBar(v.Live != null ? PBST_NORMAL : PBST_PAUSED, Math.Max(0, Math.Min(1000, (int)(v.Percent * 1000))));
            progressText.Text = v.Live != null || d.State != null || (d.LowLevel != null && d.LowLevel.HalfDone) ? string.Join("   ", new[] { v.Progress, v.Speed }.Where(s => s != "")) : "";
            string lines = string.Join("\r\n", v.Lines);
            if (linesText.Text != lines) linesText.Text = lines;      // only when it changes: a selection stays
            linesText.Visible = lines != "";
        }

        // the list of files, rebuilt only when the drive or its files change
        string filesShown = "";
        void ShowFiles(DeviceRow d)
        {
            filesBox.Visible = !d.Empty;
            string key = d.Key + "|" + string.Join("|", d.Files);
            if (key == filesShown) return;
            filesShown = key;
            filesTitle.Text = string.Format("Your files on {0} ({1})", d.Key, d.Files.Count);
            FillFilesList(files, d);
        }

        // A list of files like Explorer's: one per line, folders first, Windows' icons.
        void SetUpFilesList(ListView lv, int width, int height)
        {
            lv.View = View.Details; lv.HeaderStyle = ColumnHeaderStyle.None; lv.SmallImageList = icons; lv.MultiSelect = false; lv.FullRowSelect = true;
            lv.Size = new Size(width, height); lv.Margin = new Padding(0);
            lv.Columns.Add("", width - SystemInformation.VerticalScrollBarWidth - 4);
        }

        void FillFilesList(ListView lv, DeviceRow d)
        {
            lv.BeginUpdate();
            lv.Items.Clear();
            foreach (string name in d.Files.OrderBy(n => d.Folders.Contains(n) ? 0 : 1).ThenBy(n => n, StringComparer.OrdinalIgnoreCase))
                lv.Items.Add(name, IconFor(name, d.Folders.Contains(name)));
            lv.EndUpdate();
        }

        // Windows' own small icon for a folder or for the file's type (by its extension: the file is not read)
        string IconFor(string name, bool folder)
        {
            string key = folder ? "<folder>" : Path.GetExtension(name).ToLowerInvariant();
            if (icons.Images.ContainsKey(key)) return key;
            Native.SHFILEINFO info = new Native.SHFILEINFO();
            IntPtr found = Native.SHGetFileInfo(folder ? "folder" : "file" + key, folder ? Native.FILE_ATTRIBUTE_DIRECTORY : Native.FILE_ATTRIBUTE_NORMAL,
                ref info, (uint)System.Runtime.InteropServices.Marshal.SizeOf(info), Native.SHGFI_ICON | Native.SHGFI_SMALLICON | Native.SHGFI_USEFILEATTRIBUTES);
            if (found != IntPtr.Zero && info.hIcon != IntPtr.Zero)
            {
                using (Icon i = Icon.FromHandle(info.hIcon)) icons.Images.Add(key, (Icon)i.Clone());
                Native.DestroyIcon(info.hIcon);
            }
            return key;
        }

        // The name in bold, then the facts. The first line (model, USB id, serial) is long and has the whole width;
        // the next ones leave room on the right for the files box, which lies over them.
        // Rewritten only when something changes, so that a selection is not lost every second.
        Font titleFont;
        string factsShown;
        int filesTop;
        void ShowFacts(string head, List<string> lines)
        {
            string key = head + "\n" + string.Join("\n", lines) + "\n" + filesBox.Visible;
            if (key == factsShown) return;
            factsShown = key;
            facts.Clear();
            facts.SelectionFont = titleFont;
            facts.AppendText(head);
            if (lines.Count > 0) { facts.SelectionFont = Font; facts.AppendText("\n" + lines[0]); }
            int rest = facts.TextLength + 1;
            if (lines.Count > 1)
            {
                facts.AppendText("\n" + string.Join("\n", lines.Skip(1)));
                facts.Select(rest, facts.TextLength - rest);
                facts.SelectionRightIndent = filesBox.Visible ? filesBox.Width + 12 : 0;
            }
            facts.Select(0, 0);
            filesTop = lines.Count > 1 ? facts.GetPositionFromCharIndex(rest).Y : facts.Height;
            PlaceFiles();
        }

        void PlaceFiles()
        {
            filesBox.Location = new Point(factsArea.Width - filesBox.Width, filesTop);
            factsArea.Height = Math.Max(facts.Height, filesBox.Visible ? filesBox.Bottom + 2 : 0);
        }

        List<string> Facts(DeviceRow d, RowView v)
        {
            FlashDrive f = d.Drive;
            List<string> lines = new List<string>();
            lines.Add(f.Model + ", USB " + (f.VidPid != "" ? f.VidPid : "?") + (f.Serial != "" ? ", serial " + f.Serial : ", no serial"));
            if (!d.Media) return lines;
            lines.Add("Declared " + FormatMB(f.SizeMB));
            if (f.Letter == "") lines.Add("No partition");
            else if (!f.Readable) lines.Add("Partition of " + FormatMB(PartitionEndMB(f)) + ", file system not readable");
            else
            {
                lines.Add(string.Format("{0}, {1}, {2} used{3}", f.FileSystem, FormatMB(f.VolumeSize >> 20), FormatMB((f.VolumeSize - f.VolumeFree) >> 20), d.Empty ? ", empty" : ""));
            }
            TestedDrive t = d.Tested;
            if (t != null)
            {
                string what = t.Verdict == "OK" ? "OK, all of it holds data" : string.Format("{0}, only {1:N0} MB hold data", t.Verdict, t.GoodMB);
                lines.Add("Tested on " + t.Date.ToString("d MMM yyyy", CultureInfo.InvariantCulture) + ": " + what);
            }
            else if (d.LowLevel == null || !d.LowLevel.HalfDone) lines.Add("Never tested low-level");
            if (d.LowLevel != null && d.LowLevel.Phase == "hung")
                lines.Add(string.Format("Last low-level test: it stopped working at {0:N0} MB; the next one writes only below", d.LowLevel.HangLimit >> 20));
            if (v.Live == null && v.Result != "" && (v.ResultKind == "quick" || v.ResultKind == "full"))
                lines.Add("Last " + v.ResultKind + " test: " + v.Result + (v.Speed != "" ? " (" + v.Speed + ")" : ""));
            return lines;
        }

        const string TimeNote = "It takes about an hour every 20 GB that hold data.";

        Advice Advise(DeviceRow d, RowView v)
        {
            Advice a = new Advice();
            FlashDrive f = d.Drive;
            if (!d.Media) { a.Text = "No card in the reader: put one in."; return a; }
            if (v.Live != null)
            {
                string kind = Str(v.Live, "Kind");
                if (kind == "format") { a.Text = "Formatting: it takes a few seconds."; return a; }
                a.Text = kind == "full" ? "The full test is running. You can stop it and resume it later."
                    : kind == "low-level" ? "The low-level test is running. If you stop it, it can go on later from where it is."
                    : "The quick test is running.";
                a.Main = "Stop"; a.MainAction = delegate { StopTest(d); };
                return a;
            }
            if (DiskBusy(d, true)) { a.Text = "A test is running on another volume of this disk."; return a; }
            LowLevelState low = d.LowLevel;
            if (low != null && low.HalfDone)
            {
                a.Text = string.Format("A low-level test started on {0} stopped halfway, {1} {2:N0} of {3:N0} MB. It goes on from there{4}.{5}",
                    StampText(low.Stamp), low.Phase == "write" ? "writing" : "reading", low.NextBlock, low.Blocks,
                    low.FormatFs != "" ? ", then formats the drive (" + low.FormatFs + (low.FormatLabel != "" ? ", label \"" + low.FormatLabel + "\"" : "") + ")" : "",
                    low.Paused ? "" : " It resumes by itself in a moment.");
                a.Main = "Resume the low-level test"; a.MainAction = delegate { drives.Start("lowlevel " + d.Drive.DiskNumber + " --yes-erase"); Started(); };
                a.Other("Start it over (ERASES)", delegate { TestAndFormat(d, true); });
                a.Other("Forget the half-done test", delegate { ForgetLowLevel(d); });
                return a;
            }
            if (d.State != null)
            {
                a.Text = d.State.Paused ? "A full test is half done and stopped: resume it when you want." : "A full test is half done: it resumes by itself in a moment.";
                a.Main = "Resume the full test"; a.MainAction = delegate { StartFull(d, false); };
                a.Other("Start it over", delegate { StartFull(d, true); });
                a.Other("Delete the half-done test", delegate { DeleteHalf(d); });
                return a;
            }

            TestedDrive t = d.Tested;
            if (t != null && (f.Letter == "" || !f.Readable))
            {
                a.Text = string.Format("It is not formatted. I can format it to the {0:N0} MB that hold data.", t.GoodMB);
                a.Main = string.Format("Format to {0:N0} MB (ERASES)", t.GoodMB); a.MainAction = delegate { Format(d); };
                a.Formats = a.ChoosesSize = true;
                a.Other("Test it again (ERASES)", delegate { TestAndFormat(d, false); });
                return a;
            }
            if (TooBig(d))
            {
                a.Warning = true;
                a.Text = string.Format("It is formatted to {0:N0} MB but only {1:N0} MB hold data: what is written beyond gets lost.", f.PartitionSize >> 20, t.GoodMB)
                    + (d.Empty ? "" : " Copy your files elsewhere first: formatting erases them.");
                a.Main = string.Format("Format to {0:N0} MB (ERASES)", t.GoodMB); a.MainAction = delegate { Format(d); };
                a.Formats = a.ChoosesSize = true;
                a.Other("Test it again (ERASES)", delegate { TestAndFormat(d, false); });
                return a;
            }
            if (t != null)
            {
                a.Text = t.Verdict == "OK" ? "It holds all its declared capacity. Nothing to do." : "It is formatted to the capacity that holds data. Nothing to do.";
                a.Other("Quick test", delegate { StartQuick(d); });
                a.Other("Full test of the free space", delegate { StartFull(d, false); });
                a.Other("Test it again (ERASES)", delegate { TestAndFormat(d, false); });
                a.Other("Format (ERASES)", delegate { Format(d); });
                a.Formats = a.ChoosesSize = true;
                return a;
            }
            if (f.Letter == "" || !f.Readable)
            {
                a.Text = (f.Letter == "" ? "It has no partition" : "Windows cannot read its file system") +
                    ": there is nothing to keep. I can erase it, test every MB and format it to the capacity that holds data. " + TimeNote;
                a.Main = "Test and format (ERASES)"; a.MainAction = delegate { TestAndFormat(d, false); };
                a.Formats = true;
                return a;
            }
            if (d.Empty)
            {
                a.Text = "It is empty: I can erase it, test every MB and format it to the capacity that holds data. " + TimeNote;
                a.Main = "Test and format (ERASES)"; a.MainAction = delegate { TestAndFormat(d, false); };
                a.Formats = true;
                a.Other("Quick test (about a minute, erases nothing)", delegate { StartQuick(d); });
                return a;
            }
            a.Text = string.Format("It has your files. I can test the free space, {0}, without touching them. " +
                "To test it thoroughly, copy the files elsewhere first.", FormatMB(f.VolumeFree >> 20));
            a.Main = "Test the free space"; a.MainAction = delegate { StartFull(d, false); };
            a.Other("Quick test (about a minute)", delegate { StartQuick(d); });
            a.Other("Erase it, test and format (ERASES)", delegate { TestAndFormat(d, false); });   // with the drive's file system and label
            return a;
        }

        void ShowAdvice(Advice a)
        {
            advice = a;
            string sig = optionsFor + "|" + a.Signature;
            if (sig == adviceSignature) return;          // the same: no flicker, the links keep the focus
            adviceSignature = sig;
            adviceText.Text = a.Text;
            adviceText.ForeColor = a.Warning ? Color.Firebrick : SystemColors.ControlText;
            mainButton.Text = a.Main; mainButton.Visible = a.Main != "";
            optionsLine.Visible = a.Formats;
            if (!a.Formats) { optionsPanel.Visible = false; optionsChange.Text = "change"; }
            sizeFound.Visible = sizeDeclared.Visible = sizeCustom.Visible = sizeMB.Visible = a.ChoosesSize;
            foreach (Control c in optionsPanel.Controls) if (optionsPanel.GetRow(c) == 2 && optionsPanel.GetColumn(c) == 0) c.Visible = a.ChoosesSize;
            UpdateOptionsText();
            others.SuspendLayout();
            foreach (Control c in others.Controls.Cast<Control>().ToList()) c.Dispose();
            foreach (KeyValuePair<string, Action> o in a.Others)
            {
                LinkLabel l = new LinkLabel(); l.Text = o.Key; l.AutoSize = true; l.Margin = new Padding(3, 2, 10, 2);
                Action act = o.Value;
                l.LinkClicked += delegate { act(); };
                others.Controls.Add(l);
            }
            others.ResumeLayout();
        }

        // the options start from the drive: its file system and label, the size found by the test
        void ResetOptions(DeviceRow d)
        {
            optionsFor = d.Key;
            FlashDrive f = d.Drive;
            int fs = fileSystem.Items.IndexOf(f.FileSystem.ToUpperInvariant() == "EXFAT" ? "exFAT" : f.FileSystem.ToUpperInvariant());
            fileSystem.SelectedIndex = fs >= 0 ? fs : 0;
            volumeLabel.Text = f.Label.Replace("\"", "");
            sizeMB.Maximum = Math.Max(1, f.SizeMB); sizeMB.Value = Math.Max(1, f.SizeMB);
            sizeDeclared.Text = string.Format("Declared: {0:N0} MB (not verified)", f.SizeMB);
            if (d.Tested != null)
            {
                sizeFound.Enabled = true; sizeFound.Text = string.Format("Found by the test: {0:N0} MB", Math.Min(d.Tested.GoodMB, f.SizeMB));
                sizeFound.Checked = true; sizeMB.Value = Math.Max(1, Math.Min(d.Tested.GoodMB, f.SizeMB));
            }
            else { sizeFound.Enabled = false; sizeFound.Text = "Found by the test: test it first"; sizeDeclared.Checked = true; }
            sizeMB.Enabled = sizeCustom.Checked;
            optionsPanel.Visible = false; optionsChange.Text = "change";
            adviceSignature = "";
        }

        void UpdateOptionsText()
        {
            string text = (string)fileSystem.SelectedItem + (volumeLabel.Text != "" ? ", label \"" + volumeLabel.Text + "\"" : ", no label");
            if (advice != null && advice.ChoosesSize) text = string.Format("{0:N0} MB, ", ChosenMB(Selected())) + text;
            optionsText.Text = "Format: " + text;
        }

        long ChosenMB(DeviceRow d)
        {
            if (d == null) return 0;
            if (sizeFound.Checked && d.Tested != null) return Math.Min(d.Tested.GoodMB, d.Drive.SizeMB);
            if (sizeCustom.Checked) return (long)sizeMB.Value;
            return d.Drive.SizeMB;
        }

        // --- actions -------------------------------------------------------------------------
        bool Confirm(string text) { return MessageBox.Show(this, text, "MyFlashTest", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes; }

        bool DiskBusyLive(DeviceRow d)
        {
            return devices.Where(x => x.Drive.DiskNumber == d.Drive.DiskNumber).Any(x => views.ContainsKey(x.Key) && views[x.Key].Live != null);
        }

        // a test on the disk, or a half-done full test on one of its volumes; otherVolumes: only on the other volumes
        bool DiskBusy(DeviceRow d, bool otherVolumes)
        {
            return devices.Where(x => x.Drive.DiskNumber == d.Drive.DiskNumber && (!otherVolumes || x.Key != d.Key))
                .Any(x => x.State != null || (views.ContainsKey(x.Key) && views[x.Key].Live != null));
        }

        // Erasing needs a last confirmation that says what is on the whole disk, with the files that would be lost
        // shown like in Explorer. Cancel is the default.
        bool ConfirmErase(DeviceRow d, string what)
        {
            FlashDrive f = d.Drive;
            using (Form dlg = new Form())
            {
                dlg.Text = "MyFlashTest - erase " + d.Key; dlg.FormBorderStyle = FormBorderStyle.FixedDialog; dlg.MinimizeBox = dlg.MaximizeBox = false;
                dlg.StartPosition = FormStartPosition.CenterParent; dlg.Font = Font; dlg.AutoSize = true; dlg.AutoSizeMode = AutoSizeMode.GrowAndShrink; dlg.ShowInTaskbar = false;
                TableLayoutPanel t = new TableLayoutPanel(); t.AutoSize = true; t.Padding = new Padding(12); t.ColumnCount = 1;
                t.Controls.Add(DialogText(what));
                Label erases = DialogText(string.Format("This ERASES everything on {0}, {1:N1} GB (disk {2}):", f.Model, f.SizeMB / 1024.0, f.DiskNumber));
                erases.Font = new Font(Font, FontStyle.Bold); erases.Margin = new Padding(3, 12, 3, 4);
                t.Controls.Add(erases);
                foreach (DeviceRow x in devices.Where(x => x.Drive.DiskNumber == f.DiskNumber))
                {
                    string name = x.Drive.Letter == "" ? "No partition" : x.Key + (x.Drive.Label != "" ? " \"" + x.Drive.Label + "\"" : "");
                    if (x.Drive.Letter == "") { t.Controls.Add(DialogText(name)); continue; }
                    if (!x.Drive.Readable) { t.Controls.Add(DialogText(name + ": file system not readable")); continue; }
                    if (x.Empty) { t.Controls.Add(DialogText(name + ": empty")); continue; }
                    Label lost = DialogText(string.Format("{0}: YOUR FILES WILL BE LOST ({1})", name, x.Files.Count));
                    lost.ForeColor = Color.Firebrick; lost.Font = new Font(Font, FontStyle.Bold);
                    t.Controls.Add(lost);
                    ListView lv = new ListView();
                    SetUpFilesList(lv, 360, Math.Min(160, 22 + 18 * x.Files.Count));
                    lv.Margin = new Padding(3, 2, 3, 8);
                    FillFilesList(lv, x);
                    t.Controls.Add(lv);
                }
                FlowLayoutPanel b = new FlowLayoutPanel(); b.AutoSize = true; b.Margin = new Padding(0, 12, 0, 0);
                Button erase = new Button(); erase.Text = "Erase " + d.Key; erase.AutoSize = true; erase.DialogResult = DialogResult.OK;
                Button cancel = new Button(); cancel.Text = "Cancel"; cancel.AutoSize = true; cancel.DialogResult = DialogResult.Cancel;
                b.Controls.Add(erase); b.Controls.Add(cancel);
                t.Controls.Add(b);
                dlg.Controls.Add(t);
                dlg.AcceptButton = cancel; dlg.CancelButton = cancel;
                dlg.Shown += delegate { cancel.Focus(); };
                return dlg.ShowDialog(this) == DialogResult.OK;
            }
        }

        static Label DialogText(string text) { Label l = new Label(); l.Text = text; l.AutoSize = true; l.MaximumSize = new Size(440, 0); return l; }

        static string Quote(string s) { return "\"" + s.Replace("\"", "") + "\""; }
        string FileSystemChosen { get { return (string)fileSystem.SelectedItem; } }

        void TestAndFormat(DeviceRow d, bool restart)
        {
            if (DiskBusy(d, false)) return;
            string what = string.Format("The low-level test writes every MB of the drive and reads it back, then formats it ({0}{1}) to the capacity that holds data.",
                FileSystemChosen, volumeLabel.Text != "" ? ", label \"" + volumeLabel.Text + "\"" : "");
            if (!ConfirmErase(d, what)) return;
            drives.Start(string.Format("lowlevel {0} --yes-erase --format-after {1} {2}{3}", d.Drive.DiskNumber, FileSystemChosen, Quote(volumeLabel.Text), restart ? " --restart" : ""));
            Started();
        }

        void Format(DeviceRow d)
        {
            if (DiskBusy(d, false)) return;
            long mb = ChosenMB(d);
            string what = string.Format("Partition and format: {0:N0} MB, {1}{2}.", mb, FileSystemChosen, volumeLabel.Text != "" ? ", label \"" + volumeLabel.Text + "\"" : "");
            if (d.Tested != null && mb > d.Tested.GoodMB) what += string.Format("\r\n\r\nCareful: the test found that only {0:N0} MB hold data.", d.Tested.GoodMB);
            if (!ConfirmErase(d, what)) return;
            drives.Start(string.Format("format {0} {1} {2} {3} --yes-erase", d.Drive.DiskNumber, mb >= d.Drive.SizeMB ? "all" : mb.ToString(), FileSystemChosen, Quote(volumeLabel.Text)));
            Started();
        }

        void StartQuick(DeviceRow d)
        {
            if (!d.Drive.Readable) return;
            if (!d.Empty && !ConfirmFilesAtRisk(d, "The quick test checks much more often on a drive with files, so it takes a few minutes instead of about one.")) return;
            drives.Start("quick " + d.Drive.Letter + ":");
            Started();
        }

        void StartFull(DeviceRow d, bool restart)
        {
            if (!d.Drive.Readable) return;
            string args = "full " + d.Drive.Letter + ":";
            if (restart)
            {
                if (!Confirm("Throw away the half-done test on " + d.Key + " and start over?")) return;
                args += " --restart";
            }
            if ((restart || d.State == null) && !d.Empty)
            {
                if (!ConfirmFilesAtRisk(d, null)) return;
                args += " --allow-non-empty";
            }
            lastAutoStart[d.Drive.Letter] = DateTime.Now;
            drives.Start(args);
            Started();
        }

        void Started() { drives.Forget(); RefreshView(true); }

        void StopTest(DeviceRow d)
        {
            RowView v = views[d.Key];
            if (v.Live != null)
            {
                drives.Stop(Convert.ToInt32(v.Live["Pid"]));
                statusLine.Text = "Stopping " + d.Key + ": it stops within a few seconds.";
            }
            else if (d.State != null && !d.State.Paused)
            {
                d.State.Paused = true;            // stops the automatic resume
                d.State.Save(d.Drive.TestDir);
                RefreshView(true);
            }
        }

        void ForgetLowLevel(DeviceRow d)
        {
            if (!Confirm("Forget the half-done low-level test of " + d.Key + "? The drive stays erased: test it again to know its capacity.")) return;
            drives.ForgetLowLevel(d);
            RefreshView(true);
        }

        static string StampText(string stamp)
        {
            DateTime t;
            return DateTime.TryParseExact(stamp, "yyyy-MM-dd HH.mm.ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t)
                ? t.ToString("d MMM yyyy, HH:mm", CultureInfo.InvariantCulture) : stamp;
        }

        void DeleteHalf(DeviceRow d)
        {
            if (d.State == null || views[d.Key].Live != null) return;
            if (!Confirm("Delete the half-done test on " + d.Key + " (folder " + d.Drive.TestDir + ")?")) return;
            drives.DeleteHalfDone(d);
            RefreshView(true);
        }

        // Tests write only in the free space, but some fake drives put writes beyond their real capacity on top of
        // data already there: the user is told to back up the files first.
        bool ConfirmFilesAtRisk(DeviceRow d, string note)
        {
            string text = d.Key + " has files on it.\r\n\r\n" +
                "The test writes only in the free space, but some fake drives lose or overwrite data anywhere when they are written to, " +
                "also in the parts that are full. Copy your files somewhere else first, or empty the drive if they are not important.\r\n\r\n" +
                (note != null ? note + "\r\n\r\n" : "") +
                "Are your files backed up? Run the test?";
            return Confirm(text);
        }

        // --- closing: the tests running stop with the program ------------------------------------
        void OnClosing(object sender, FormClosingEventArgs e)
        {
            if (exiting) return;
            List<RowView> live = views.Values.Where(v => v.Live != null).ToList();
            if (live.Count == 0) return;
            if (e.CloseReason != CloseReason.WindowsShutDown)
            {
                if (!AskClose(live.Count)) { e.Cancel = true; return; }
            }
            foreach (RowView v in live) drives.Stop(Convert.ToInt32(v.Live["Pid"]));
            exiting = true;
        }

        bool AskClose(int count)
        {
            using (Form f = new Form())
            {
                f.Text = "MyFlashTest"; f.FormBorderStyle = FormBorderStyle.FixedDialog; f.MinimizeBox = f.MaximizeBox = false;
                f.StartPosition = FormStartPosition.CenterParent; f.Font = Font; f.AutoSize = true; f.AutoSizeMode = AutoSizeMode.GrowAndShrink; f.ShowInTaskbar = false;
                TableLayoutPanel t = new TableLayoutPanel(); t.AutoSize = true; t.Padding = new Padding(12); t.ColumnCount = 1;
                Label l = new Label(); l.AutoSize = true; l.MaximumSize = new Size(420, 0);
                l.Text = (count == 1 ? "A test is running: closing stops it." : count + " tests are running: closing stops them.") + "\r\n\r\n" +
                    "They go on later from where they are, also after turning the PC off: open MyFlashTest again with the drive plugged in.";
                FlowLayoutPanel b = new FlowLayoutPanel(); b.AutoSize = true; b.Margin = new Padding(0, 12, 0, 0);
                Button stop = new Button(); stop.Text = count == 1 ? "Stop it and close" : "Stop them and close"; stop.AutoSize = true; stop.DialogResult = DialogResult.OK;
                Button cancel = new Button(); cancel.Text = "Cancel"; cancel.AutoSize = true; cancel.DialogResult = DialogResult.Cancel;
                b.Controls.Add(stop); b.Controls.Add(cancel);
                t.Controls.Add(l); t.Controls.Add(b);
                f.Controls.Add(t);
                f.AcceptButton = cancel; f.CancelButton = cancel;
                return f.ShowDialog(this) == DialogResult.OK;
            }
        }

        // a second launch of the program brings this window forward
        void ShowAgain()
        {
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        static void OpenPath(string path) { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); }
    }
}
