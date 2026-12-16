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
        // Everything lives next to the program, in files named after the machine: the folder may be shared by
        // several machines through a cloud folder. If the program's folder is read-only, in the temp folder.
        public static readonly string DataDir = ChooseDataDir();
        public static readonly string Machine = SafeName(Environment.MachineName);
        public static string Log { get { return Path.Combine(DataDir, "MyFlashTest " + Machine + ".log"); } }
        public static string Catalog { get { return Path.Combine(DataDir, "MyFlashTest catalog " + Machine + ".csv"); } }
        // Status of a running test, read by the GUI. Rewritten every second: named ~*.tmp, which Dropbox never
        // syncs (its rule for the temporary files of Office), so the cloud folder stays quiet.
        public static string StatusFile(int pid) { return Path.Combine(DataDir, "~MyFlashTest " + Machine + " " + pid + ".tmp"); }
        public static string StatusPattern { get { return "~MyFlashTest " + Machine + " *.tmp"; } }
        static string ChooseDataDir()
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            try
            {
                string probe = Path.Combine(dir, "write test " + Guid.NewGuid().ToString("N") + ".tmp");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return dir;
            }
            catch { return Path.Combine(Path.GetTempPath(), "MyFlashTest"); }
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
            string json = Json.Write(Values);
            Retry.Run(delegate { File.WriteAllText(Paths.StatusFile(pid), json, Encoding.UTF8); }, 20, 50);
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

        public static IEnumerable<string> StatusFiles() { return Directory.GetFiles(Paths.DataDir, Paths.StatusPattern); }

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

    static class Catalog
    {
        public static readonly string[] Columns = { "Date", "Machine", "Test", "Verdict", "Drive", "Label", "Model", "VidPid", "Serial",
            "DeclaredMB", "GoodMB", "FirstErrorMB", "WriteMBs", "ReadMBs", "Notes" };
        public const string BusyMessage = "The catalog is open in another program (Excel?): close it, a test is waiting to write its result.";

        // The last finished low-level test of this drive (same serial, USB id and declared size), or null.
        // A drive without a serial cannot be recognised. "OK (limited)" rows are skipped: they do not say the capacity.
        public static TestedDrive LastLowLevel(FlashDrive d)
        {
            if (d.Serial == "" || !File.Exists(Paths.Catalog)) return null;
            string[] lines;
            try
            {
                using (FileStream s = new FileStream(Paths.Catalog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (StreamReader r = new StreamReader(s, Encoding.UTF8))
                    lines = r.ReadToEnd().Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            }
            catch (IOException) { return null; }
            if (lines.Length < 2) return null;
            List<string> head = ParseLine(lines[0]);
            int date = head.IndexOf("Date"), test = head.IndexOf("Test"), verdict = head.IndexOf("Verdict"), vidPid = head.IndexOf("VidPid"),
                serial = head.IndexOf("Serial"), declared = head.IndexOf("DeclaredMB"), good = head.IndexOf("GoodMB");
            if (new[] { date, test, verdict, vidPid, serial, declared, good }.Min() < 0) return null;
            TestedDrive found = null;
            foreach (string line in lines.Skip(1))
            {
                List<string> f = ParseLine(line);
                if (f.Count != head.Count) continue;
                if (f[test] != "low-level" || f[serial] != d.Serial || f[vidPid] != d.VidPid || f[declared] != d.SizeMB.ToString()) continue;
                if (f[verdict] != "OK" && f[verdict] != "FAKE" && f[verdict] != "FAULTY") continue;
                long mb;
                if (!long.TryParse(f[good], out mb) || mb <= 0) continue;
                found = new TestedDrive();          // the last row wins
                found.Verdict = f[verdict]; found.GoodMB = mb;
                DateTime.TryParseExact(f[date], "yyyy-MM-dd HH.mm.ss", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out found.Date);
            }
            return found;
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
    // Works for the thread that creates it: dispose it on the same thread.
    sealed class KeepAwake : IDisposable
    {
        public KeepAwake() { Native.SetThreadExecutionState(Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED); }
        public void Dispose() { Native.SetThreadExecutionState(Native.ES_CONTINUOUS); }
    }

    // A USB disk, and optionally one of its volumes.
    class FlashDrive
    {
        public int DiskNumber;
        public long DiskSize;
        public string Model = "", PnpId = "", VidPid = "", Serial = "";
        public bool UsbBus, IsSystem;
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
                if (d.Serial == "" && dd["SerialNumber"] != null) d.Serial = Convert.ToString(dd["SerialNumber"]).Trim();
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
