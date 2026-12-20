// Shared pieces: paths, log, status files for the GUI, catalog, drive information, one-worker-per-test mutex.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace MyFlashTest
{
    static class Paths
    {
        // The log, the catalog and the half-done tests live next to the program, in files named after the machine:
        // the folder may be shared by several machines through a cloud folder. If the program's folder is read-only
        // (a CD, a write-protected drive), in the user's local application data, which no cleaner empties.
        public static readonly string ProgramDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
        static readonly string LocalDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyFlashTest");
        public static readonly string DataDir = ChooseDataDir();
        public static readonly string Machine = SafeName(Environment.MachineName);
        public static string Log { get { return Path.Combine(DataDir, "MyFlashTest " + Machine + ".log"); } }
        public static string Catalog { get { return Path.Combine(DataDir, "MyFlashTest catalog " + Machine + ".csv"); } }
        // Status of a running test, read by the GUI: a message between the two, rewritten every second and deleted
        // when the test ends (the result stays in the catalog and the log). Not in %TEMP%: the tests are started
        // through WMI, which may give them another %TEMP% than the window's.
        public static readonly string StatusDir = Path.Combine(LocalDir, "status");
        public static string StatusFile(int pid) { return Path.Combine(StatusDir, "test " + pid + ".json"); }
        public const string StatusPattern = "test *.json";
        static string ChooseDataDir()
        {
            try
            {
                string probe = Path.Combine(ProgramDir, "write test " + Guid.NewGuid().ToString("N") + ".tmp");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return ProgramDir;
            }
            catch
            {
                Directory.CreateDirectory(LocalDir);
                return LocalDir;
            }
        }
        public const string TestDirName = "MyFlashTest";                             // test folder on the drive under test

        public static string Stamp() { return DateTime.Now.ToString("yyyy-MM-dd HH.mm.ss"); }
        public static string SafeName(string s) { return Regex.Replace(s, "[\\\\/:*?\"<>|]", "_"); }
    }

    static class Json
    {
        static readonly JavaScriptSerializer serializer = new JavaScriptSerializer();
        public static string Write(object o) { return serializer.Serialize(o); }
        public static T Read<T>(string s) { return serializer.Deserialize<T>(s); }
    }

    // Retries for files that Dropbox, Excel or the GUI keep busy for a moment.
    static class Retry
    {
        public static bool Run(Action action, int attempts, int sleepMs)
        {
            for (int i = 0; i < attempts; i++)
            {
                try { action(); return true; }
                catch (IOException) { Thread.Sleep(sleepMs); }
                catch (UnauthorizedAccessException) { Thread.Sleep(sleepMs); }
            }
            return false;
        }
    }

    // One log per machine: every test appends its lines, each with the time and the test it comes from.
    class TestLog
    {
        public string File { get { return Paths.Log; } }
        readonly string tag;
        public TestLog(string tag) { this.tag = tag; }

        public void Line(string text)
        {
            text = text.Replace("\r\n", "\n").Replace('\r', '\n');      // DiskPart writes its progress with lone CRs
            Console.WriteLine(text);
            if (WorkerStatus.Current != null) WorkerStatus.Current.AddLine(text);
            string prefix = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + tag + "  ";
            string lines = string.Join("\r\n", text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None).Select(l => prefix + l)) + "\r\n";
            if (!Retry.Run(delegate
            {
                bool exists = System.IO.File.Exists(File);
                using (FileStream fs = new FileStream(File, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                {
                    byte[] bytes = new UTF8Encoding(!exists).GetPreamble().Concat(Encoding.UTF8.GetBytes(lines)).ToArray();
                    fs.Write(bytes, 0, bytes.Length);
                }
            }, 100, 100))
                Console.WriteLine("(log line not written: file busy)");
        }
    }

    // Status of a worker for the GUI: one small JSON file per process, rewritten in place (the GUI skips a read
    // that finds it half written). The GUI asks a worker to stop through a named Windows event.
    class WorkerStatus
    {
        public static WorkerStatus Current;      // the status of this process, if it is a worker
        public readonly Dictionary<string, object> Values = new Dictionary<string, object>();
        public object this[string key] { get { object v; return Values.TryGetValue(key, out v) ? v : null; } set { Values[key] = value; } }
        public WorkerStatus() { Current = this; }

        public void Save()
        {
            int pid = Process.GetCurrentProcess().Id;
            Values["Pid"] = pid;
            Values["Updated"] = DateTime.Now.ToString("s");
            KeepAwake.Progress();
            string json = Json.Write(Values);
            try { Directory.CreateDirectory(Paths.StatusDir); } catch { }
            Retry.Run(delegate { File.WriteAllText(Paths.StatusFile(pid), json, Encoding.UTF8); }, 20, 50);
        }

        // The test is over: its result is in the catalog and the log, the status file goes away. An error is not in
        // the catalog: its status stays for the window to show (the window deletes it after two days).
        public void Discard()
        {
            bool ended = Values.ContainsKey("Ended") && Convert.ToBoolean(Values["Ended"]);
            string result = Convert.ToString(this["Result"] ?? "");
            if (!ended || result.StartsWith("ERROR") || result.StartsWith("NOT STARTED")) return;
            int pid = Process.GetCurrentProcess().Id;
            Retry.Run(delegate { File.Delete(Paths.StatusFile(pid)); }, 20, 50);
        }

        // The last lines of the test's log, for the window.
        readonly List<string> lines = new List<string>();
        public void AddLine(string text)
        {
            lines.AddRange(text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None));
            if (lines.Count > LineCount) lines.RemoveRange(0, lines.Count - LineCount);
            Values["Lines"] = lines.ToArray();
            Save();
        }
        public const int LineCount = 4;

        // A worker process that is running. A process killed while Windows is stuck in one of its writes stays
        // listed, with HasExited true, until the write ends (maybe never): it does not count.
        public static bool Running(int pid)
        {
            Process p;
            try { p = Process.GetProcessById(pid); } catch { return false; }
            if (!p.ProcessName.Equals("MyFlashTest", StringComparison.OrdinalIgnoreCase)) return false;
            try { return !p.HasExited; } catch { return true; }
        }

        public static IEnumerable<string> StatusFiles() { return Directory.Exists(Paths.StatusDir) ? Directory.GetFiles(Paths.StatusDir, Paths.StatusPattern) : new string[0]; }

        static string StopEventName(int pid) { return "Global\\MyFlashTest-stop-" + pid; }
        static EventWaitHandle stopEvent;
        static EventWaitHandle StopEvent
        {
            get
            {
                if (stopEvent == null) stopEvent = new EventWaitHandle(false, EventResetMode.ManualReset, StopEventName(Process.GetCurrentProcess().Id));
                return stopEvent;
            }
        }
        public static void ListenForStop() { StopEvent.Reset(); }
        public static bool StopRequested() { return StopEvent.WaitOne(0); }
        public static void ClearStop() { StopEvent.Reset(); }
        public static bool RequestStop(int pid)
        {
            EventWaitHandle h;
            if (!EventWaitHandle.TryOpenExisting(StopEventName(pid), out h)) return false;
            using (h) h.Set();
            return true;
        }
    }
    // What the catalog says about a drive: its last low-level test.
    class TestedDrive
    {
        public DateTime Date;
        public string Verdict = "";     // OK, FAKE or FAULTY
        public long GoodMB;             // the capacity that holds data
    }

    // What the catalog says about a drive: its last test of any kind.
    class LastTest
    {
        public DateTime Date;
        public string Kind = "", Result = "", Speed = "";
    }

    static class Catalog
    {
        public static readonly string[] Columns = { "Date", "Machine", "Test", "Verdict", "Drive", "Label", "Model", "VidPid", "Serial",
            "DeclaredMB", "GoodMB", "FirstErrorMB", "WriteMBs", "ReadMBs", "Notes" };
        public const string BusyMessage = "The catalog is open in another program (Excel?): close it, a test is waiting to write its result.";

        // The rows of this drive (same serial, USB id and declared size), oldest first, each as column -> value.
        // A drive without a serial cannot be recognised.
        static List<Dictionary<string, string>> RowsOf(FlashDrive d)
        {
            List<Dictionary<string, string>> rows = new List<Dictionary<string, string>>();
            if (d.Serial == "" || !File.Exists(Paths.Catalog)) return rows;
            string[] lines;
            try
            {
                using (FileStream s = new FileStream(Paths.Catalog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (StreamReader r = new StreamReader(s, Encoding.UTF8))
                    lines = r.ReadToEnd().Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            }
            catch (IOException) { return rows; }
            if (lines.Length < 2) return rows;
            List<string> head = ParseLine(lines[0]);
            if (new[] { "Date", "Test", "Verdict", "VidPid", "Serial", "DeclaredMB", "GoodMB" }.Any(c => !head.Contains(c))) return rows;
            foreach (string line in lines.Skip(1))
            {
                List<string> f = ParseLine(line);
                if (f.Count != head.Count) continue;
                Dictionary<string, string> row = new Dictionary<string, string>();
                for (int i = 0; i < head.Count; i++) row[head[i]] = f[i];
                if (row["Serial"] == d.Serial && row["VidPid"] == d.VidPid && row["DeclaredMB"] == d.SizeMB.ToString()) rows.Add(row);
            }
            return rows;
        }

        static DateTime DateOf(Dictionary<string, string> row)
        {
            DateTime t;
            DateTime.TryParseExact(row["Date"], "yyyy-MM-dd HH.mm.ss", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out t);
            return t;
        }

        // The last finished low-level test of this drive, or null. "OK (limited)" rows are skipped: they do not say the capacity.
        public static TestedDrive LastLowLevel(FlashDrive d)
        {
            TestedDrive found = null;
            foreach (Dictionary<string, string> row in RowsOf(d))
            {
                string verdict = row["Verdict"];
                if (row["Test"] != "low-level" || (verdict != "OK" && verdict != "FAKE" && verdict != "FAULTY")) continue;
                long mb;
                if (!long.TryParse(row["GoodMB"], out mb) || mb <= 0) continue;
                found = new TestedDrive();          // the last row wins
                found.Verdict = verdict; found.GoodMB = mb; found.Date = DateOf(row);
            }
            return found;
        }

        // The last test of this drive, of any kind, or null: what the window shows once the test's status file is gone.
        public static LastTest Last(FlashDrive d)
        {
            Dictionary<string, string> row = RowsOf(d).LastOrDefault();
            if (row == null) return null;
            LastTest t = new LastTest();
            t.Date = DateOf(row);
            t.Kind = row["Test"].StartsWith("quick") ? "quick" : row["Test"];
            string notes;
            row.TryGetValue("Notes", out notes);
            notes = notes ?? "";
            // the low-level test's notes start with its verdict; the others' say only what went wrong
            t.Result = notes.StartsWith(row["Verdict"]) ? notes : row["Verdict"] + (notes != "" ? ": " + notes : "");
            string w, r;
            double write, read;
            System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
            if (row.TryGetValue("WriteMBs", out w) && row.TryGetValue("ReadMBs", out r)
                && double.TryParse(w, System.Globalization.NumberStyles.Float, inv, out write) && double.TryParse(r, System.Globalization.NumberStyles.Float, inv, out read))
                t.Speed = string.Format("write {0:N1} MB/s, read {1:N1} MB/s", write, read);
            return t;
        }

        // One catalog line: fields in double quotes, separated by ';', a quote inside doubled.
        static List<string> ParseLine(string line)
        {
            List<string> fields = new List<string>();
            StringBuilder cur = new StringBuilder();
            bool quoted = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (quoted)
                {
                    if (c != '"') cur.Append(c);
                    else if (i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; }
                    else quoted = false;
                }
                else if (c == '"') quoted = true;
                else if (c == ';') { fields.Add(cur.ToString()); cur.Clear(); }
                else cur.Append(c);
            }
            fields.Add(cur.ToString());
            return fields;
        }

        static string Quote(object v) { return "\"" + Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture).Replace("\"", "\"\"") + "\""; }

        // The catalog may be open in Excel: the row waits until it can be written, and the GUI tells the user.
        public static void Add(Dictionary<string, object> row, Action<string> say)
        {
            row["Machine"] = Paths.Machine;
            string line = string.Join(";", Columns.Select(c => Quote(row.ContainsKey(c) ? row[c] : ""))) + "\r\n";
            string header = string.Join(";", Columns.Select(c => Quote(c))) + "\r\n";
            bool told = false;
            while (!Retry.Run(delegate
            {
                bool exists = File.Exists(Paths.Catalog);
                File.AppendAllText(Paths.Catalog, (exists ? "" : header) + line, new UTF8Encoding(!exists));
            }, 50, 100))
            {
                if (!told)
                {
                    told = true;
                    if (say != null) say(BusyMessage);
                    if (WorkerStatus.Current != null) { WorkerStatus.Current["CatalogBusy"] = true; WorkerStatus.Current.Save(); }
                }
            }
            if (told && WorkerStatus.Current != null) { WorkerStatus.Current["CatalogBusy"] = false; WorkerStatus.Current.Save(); }
        }
    }
    // One worker per full test: a named mutex per test (its seed). Windows releases it when the
    // process dies, even if killed.
    static class TestMutex
    {
        public static Mutex TryLock(string seed)
        {
            Mutex m = new Mutex(false, "Global\\MyFlashTest-" + seed);
            try { if (m.WaitOne(0)) return m; }
            catch (AbandonedMutexException) { return m; }        // previous owner died: now it is ours
            m.Dispose();
            return null;
        }

        public static bool IsRunning(string seed)
        {
            Mutex m = TryLock(seed);
            if (m == null) return true;
            m.ReleaseMutex(); m.Dispose();
            return false;
        }
    }

    // While a test runs the PC does not go to sleep by itself (it still can if the user asks: the tests survive that).
    // The request is held by a thread of its own that does nothing else. A test stuck inside Windows (a drive that does
    // not answer a write) cannot be ended: a request held by its thread kept the PC awake until a restart. This thread
    // lets go when the test has not moved for 10 minutes, and it ends with the process even when the stuck thread cannot.
    sealed class KeepAwake : IDisposable
    {
        static long lastProgress = DateTime.UtcNow.Ticks;
        public static void Progress() { Interlocked.Exchange(ref lastProgress, DateTime.UtcNow.Ticks); }     // called on every status save
        // The test waits for its drive to come back (unplugged, or dropped off the bus): nothing to keep the PC awake for.
        // It saves its status meanwhile, so the window sees it waiting: that is not progress.
        static volatile bool waiting;
        public static bool Waiting { set { waiting = value; } }
        const int StillMinutes = 10;
        const int StuckMinutes = 2;          // as the window's "NOT RESPONDING"

        readonly ManualResetEvent done = new ManualResetEvent(false);
        public KeepAwake() : this(null) { }
        // stuckChanged: called on this class's own thread when the test stops moving (true) and when it moves again (false)
        public KeepAwake(Action<bool> stuckChanged)
        {
            Progress();
            Thread holder = new Thread(delegate ()
            {
                bool held = false, stuck = false;
                do
                {
                    long still = DateTime.UtcNow.Ticks - Interlocked.Read(ref lastProgress);
                    bool moving = !waiting && still < TimeSpan.FromMinutes(StillMinutes).Ticks;
                    if (moving != held)
                    {
                        Native.SetThreadExecutionState(moving ? Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED : Native.ES_CONTINUOUS);
                        held = moving;
                    }
                    bool nowStuck = still >= TimeSpan.FromMinutes(StuckMinutes).Ticks;
                    if (nowStuck != stuck && stuckChanged != null)
                    {
                        try { stuckChanged(nowStuck); } catch { }
                    }
                    stuck = nowStuck;
                } while (!done.WaitOne(30000));
                Native.SetThreadExecutionState(Native.ES_CONTINUOUS);
            });
            holder.IsBackground = true;
            holder.Start();
        }
        public void Dispose() { done.Set(); }
    }

    // A USB disk, and optionally one of its volumes.
    class FlashDrive
    {
        public int DiskNumber;
        public long DiskSize;
        public string Model = "", PnpId = "", VidPid = "", Serial = "";
        public bool UsbBus, IsSystem;
        public bool ReadOnly;                            // the drive refuses writes (worn-out drives lock themselves)
        public const string ReadOnlyText = "The drive is write-protected: it refuses every write. Unless it was set read-only in Windows (diskpart: attributes disk), its controller locked it, which drives do when they are worn out.";
        public void RefuseIfReadOnly() { if (ReadOnly) throw new Exception(ReadOnlyText + " Nothing can be written: no test, no format."); }
        public string Letter = "";                       // "" = no volume chosen
        public long PartitionOffset, PartitionSize;
        public string FileSystem = "", Label = "";
        public long VolumeSize, VolumeFree;

        public long SizeMB { get { return DiskSize / (1L << 20); } }
        public string Root { get { return Letter + ":\\"; } }
        public string TestDir { get { return Letter + ":\\" + Paths.TestDirName; } }

        static ManagementObjectSearcher Storage(string query) { return new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", query); }
        static ManagementObject First(ManagementObjectSearcher s) { foreach (ManagementObject o in s.Get()) return o; return null; }

        public static FlashDrive ForDisk(int number)
        {
            ManagementObject disk = First(Storage("SELECT * FROM MSFT_Disk WHERE Number=" + number));
            if (disk == null) throw new Exception("disk " + number + " not found");
            FlashDrive d = new FlashDrive();
            d.DiskNumber = number;
            d.DiskSize = Convert.ToInt64(disk["Size"]);
            d.UsbBus = Convert.ToInt32(disk["BusType"]) == 7;
            d.IsSystem = Convert.ToBoolean(disk["IsBoot"]) || Convert.ToBoolean(disk["IsSystem"]);
            d.ReadOnly = Convert.ToBoolean(disk["IsReadOnly"]);
            ManagementObject dd = First(new ManagementObjectSearcher("SELECT * FROM Win32_DiskDrive WHERE Index=" + number));
            if (dd != null)
            {
                d.Model = Regex.Replace(Convert.ToString(dd["Model"]) ?? "", " USB Device$", "");
                d.PnpId = Convert.ToString(dd["PNPDeviceID"]) ?? "";
                string parent = Native.GetParentDeviceId(d.PnpId);
                Match m = parent == null ? Match.Empty : Regex.Match(parent, @"VID_([0-9A-F]{4})&PID_([0-9A-F]{4})\\(.+)$", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    d.VidPid = m.Groups[1].Value + ":" + m.Groups[2].Value;
                    // a real serial has no '&': ids with '&' are made up by Windows (they change with the port)
                    if (!m.Groups[3].Value.Contains("&")) d.Serial = m.Groups[3].Value;
                }
                if (d.Serial == "" && dd["SerialNumber"] != null) d.Serial = Regex.Replace(Convert.ToString(dd["SerialNumber"]), @"\p{Cc}", "").Trim();   // some drives give a control character as serial
            }
            if (d.Model == "") d.Model = Convert.ToString(disk["FriendlyName"]);
            return d;
        }

        // Everything about a drive letter. Refuses non-USB and system disks.
        public static FlashDrive ForLetter(string letter)
        {
            letter = letter.TrimEnd(':', '\\').ToUpperInvariant();
            if (!Regex.IsMatch(letter, "^[A-Z]$")) throw new Exception("Invalid drive: " + letter + " (use e.g. F:)");
            ManagementObject part = First(Storage("SELECT * FROM MSFT_Partition WHERE DriveLetter='" + letter + "'"));
            if (part == null) throw new Exception(letter + ": not found");
            FlashDrive d = ForDisk(Convert.ToInt32(part["DiskNumber"]));
            if (!d.UsbBus) throw new Exception(letter + ": is on disk " + d.DiskNumber + " '" + d.Model + "', not connected via USB. Stopping.");
            if (d.IsSystem) throw new Exception(letter + ": is on the system disk. Stopping.");
            d.Letter = letter;
            d.PartitionOffset = Convert.ToInt64(part["Offset"]);
            d.PartitionSize = Convert.ToInt64(part["Size"]);
            d.RefreshVolume();
            return d;
        }

        // A copy of this disk's data with one of its volumes (no WMI query for the disk again).
        public FlashDrive WithVolume(string letter, long partitionOffset, long partitionSize)
        {
            FlashDrive d = (FlashDrive)MemberwiseClone();
            d.Letter = letter; d.PartitionOffset = partitionOffset; d.PartitionSize = partitionSize;
            try { d.RefreshVolume(); } catch { d.FileSystem = ""; d.Label = ""; d.VolumeSize = 0; d.VolumeFree = 0; }
            return d;
        }

        public bool Readable { get { return FileSystem != ""; } }
        public void RefreshVolume()
        {
            DriveInfo di = new DriveInfo(Letter);
            FileSystem = di.DriveFormat; Label = di.VolumeLabel;
            VolumeSize = di.TotalSize; VolumeFree = di.AvailableFreeSpace;
        }

        // The user's items at the top of the volume: not our test folder, not what Windows and macOS put there by themselves.
        public List<string> ForeignItems()
        {
            List<string> list = new List<string>();
            try
            {
                foreach (string e in Directory.EnumerateFileSystemEntries(Root))
                {
                    string n = Path.GetFileName(e);
                    if (!IsJunk(n)) list.Add(n);
                }
            }
            catch { }
            return list;
        }

        static readonly HashSet<string> junk = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            Paths.TestDirName, "System Volume Information", "$RECYCLE.BIN", "RECYCLER", "Thumbs.db", "desktop.ini",
            "IndexerVolumeGuid", "WPSettings.dat", ".Trashes", ".Spotlight-V100", ".fseventsd", ".TemporaryItems", ".DS_Store" };
        public static bool IsJunk(string name) { return junk.Contains(name) || name.StartsWith("._"); }

        public string SerialForName { get { return Serial != "" ? Serial : "no-serial"; } }
    }

    static class Errors
    {
        public static string Text(Exception e) { while (e.InnerException != null) e = e.InnerException; return e.Message; }
        public static int Code(Exception e)
        {
            for (; e != null; e = e.InnerException) { System.ComponentModel.Win32Exception w = e as System.ComponentModel.Win32Exception; if (w != null) return w.NativeErrorCode; }
            return 0;
        }
    }
}
