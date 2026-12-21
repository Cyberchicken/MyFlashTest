// What the window asks about the drives, in one place: the real drives and tests, or (--demo) made-up ones.
// The window does not know which: it lists, starts and stops tests the same way.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Text;
using System.Windows.Forms;

namespace MyFlashTest
{
    class DeviceRow
    {
        public string Key;                // "G:" or "disk 4"
        public FlashDrive Drive;          // disk data, plus the volume when Letter is set
        public bool Media;
        public List<string> Files = new List<string>();   // the user's items at the top of the volume
        public HashSet<string> Folders = new HashSet<string>();      // which of them are folders
        public bool Empty { get { return Files.Count == 0; } }
        public FullState State;           // half-done full test on this volume
        public TestedDrive Tested;        // its last low-level test, from the catalog
        public LastTest Last;             // its last test of any kind, from the catalog
        public LowLevelState LowLevel;    // a low-level test of its disk: half done, or where the drive stopped working
        public bool Gone;                 // not a drive: a test still running whose drive went away (it waits for it)
    }

    interface IDrives
    {
        bool Demo { get; }
        List<DeviceRow> Scan();
        // the tests' status files, each with "Alive" (the worker is running) and "FileTime" added
        List<Dictionary<string, object>> Statuses();
        bool CatalogBusy { get; }         // a test is waiting to write its row: the catalog is open in another program
        void Start(string arguments);     // a test, with the same arguments as the command line
        void Stop(int pid);
        void Kill(int pid);               // a test that does not answer (stuck in a write): its state is saved, Resume goes on
        TestedDrive Tested(FlashDrive d);
        LastTest Last(FlashDrive d);
        void Forget();                    // after a format: read the disks again
        void DeleteHalfDone(DeviceRow d);
        void ForgetLowLevel(DeviceRow d); // throw away a half-done low-level test
        string LogFile();                 // the files the window's buttons open
        string CatalogFile();
    }

    class RealDrives : IDrives
    {
        readonly Dictionary<string, FlashDrive> diskCache = new Dictionary<string, FlashDrive>();   // the WMI queries are slow
        public bool Demo { get { return false; } }
        public bool CatalogBusy { get; private set; }

        public List<DeviceRow> Scan()
        {
            List<DeviceRow> rows = new List<DeviceRow>();
            ManagementObjectCollection disks = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT Number, Size, Path FROM MSFT_Disk WHERE BusType=7").Get();
            foreach (ManagementObject disk in disks.Cast<ManagementObject>().OrderBy(d => Convert.ToInt32(d["Number"])))
            {
                int number = Convert.ToInt32(disk["Number"]);
                string cacheKey = disk["Path"] + "|" + disk["Size"] + "|" + number;      // the same drive can come back with another number
                FlashDrive drive;
                lock (diskCache) diskCache.TryGetValue(cacheKey, out drive);     // not locked during the slow query: Forget must not wait for it
                if (drive == null) { drive = FlashDrive.ForDisk(number); lock (diskCache) diskCache[cacheKey] = drive; }
                LowLevelState low = drive.DiskSize > 0 ? LowLevelState.Read(drive.PnpId, drive.DiskSize) : null;
                List<ManagementObject> parts = new List<ManagementObject>();
                foreach (ManagementObject p in new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT DriveLetter, Offset, Size FROM MSFT_Partition WHERE DiskNumber=" + number).Get())
                {
                    char c = Convert.ToChar(p["DriveLetter"]);
                    if (c >= 'A' && c <= 'Z') parts.Add(p);
                }
                if (parts.Count == 0)
                {
                    DeviceRow r = new DeviceRow(); r.Key = "disk " + number; r.Drive = drive; r.Media = drive.DiskSize > 0; r.LowLevel = low;
                    rows.Add(r);
                    continue;
                }
                foreach (ManagementObject p in parts)
                {
                    string l = Convert.ToChar(p["DriveLetter"]).ToString();
                    DeviceRow r = new DeviceRow(); r.Key = l + ":"; r.Media = true; r.LowLevel = low;
                    r.Drive = drive.WithVolume(l, Convert.ToInt64(p["Offset"]), Convert.ToInt64(p["Size"]));
                    if (r.Drive.Readable)
                    {
                        r.State = FullState.Read(r.Drive.TestDir);
                        r.Files = r.Drive.ForeignItems();
                        r.Folders = new HashSet<string>(r.Files.Where(n => Directory.Exists(Path.Combine(r.Drive.Root, n))));
                    }
                    rows.Add(r);
                }
            }
            return rows;
        }

        public List<Dictionary<string, object>> Statuses()
        {
            List<Dictionary<string, object>> all = new List<Dictionary<string, object>>();
            bool busy = false;
            foreach (string f in WorkerStatus.StatusFiles())
            {
                Dictionary<string, object> s;
                try { s = Json.Read<Dictionary<string, object>>(File.ReadAllText(f)); } catch { continue; }
                bool alive = false;
                try { alive = WorkerStatus.Running(Convert.ToInt32(s["Pid"])); } catch { }
                DateTime time = File.GetLastWriteTime(f);
                bool ended = s.ContainsKey("Ended") && Convert.ToBoolean(s["Ended"]);
                // a test that died halfway (its state file says where it was) or an error older than two days
                if (!alive && (!ended || time < DateTime.Now.AddDays(-2))) { try { File.Delete(f); } catch { } continue; }
                s["Alive"] = alive && !ended;
                if (alive && s.ContainsKey("CatalogBusy") && Convert.ToBoolean(s["CatalogBusy"])) busy = true;
                s["FileTime"] = time;
                all.Add(s);
            }
            CatalogBusy = busy;
            return all;
        }

        public void Start(string arguments) { StartWorker(arguments); }

        // A test as a hidden process of this same exe: it runs on its own, the window and the command line follow it.
        // Started through WMI, so it is nobody's child: it goes on when whoever started it is closed (a terminal, an
        // agent's shell, a program that ends all its children). It has no console to write into either.
        public static Process StartWorker(string arguments)
        {
            using (ManagementClass processes = new ManagementClass("Win32_Process"))
            using (ManagementClass startupClass = new ManagementClass("Win32_ProcessStartup"))
            {
                ManagementObject startup = startupClass.CreateInstance();
                startup["ShowWindow"] = (ushort)0;
                ManagementBaseObject input = processes.GetMethodParameters("Create");
                input["CommandLine"] = "\"" + Application.ExecutablePath + "\" " + arguments;
                input["CurrentDirectory"] = Path.GetDirectoryName(Application.ExecutablePath);
                input["ProcessStartupInformation"] = startup;
                ManagementBaseObject output = processes.InvokeMethod("Create", input, null);
                uint result = Convert.ToUInt32(output["ReturnValue"]);
                if (result != 0) throw new Exception("the test could not be started (Win32_Process.Create returned " + result + ")");
                return Process.GetProcessById(Convert.ToInt32(output["ProcessId"]));
            }
        }

        public void Stop(int pid) { WorkerStatus.RequestStop(pid); }
        public void Kill(int pid) { try { Process.GetProcessById(pid).Kill(); } catch { } }
        public TestedDrive Tested(FlashDrive d) { return Catalog.LastLowLevel(d); }
        public LastTest Last(FlashDrive d) { return Catalog.Last(d); }
        public void Forget() { lock (diskCache) diskCache.Clear(); }      // the window scans on another thread
        public void DeleteHalfDone(DeviceRow d) { Directory.Delete(d.Drive.TestDir, true); }
        public void ForgetLowLevel(DeviceRow d) { LowLevelState.Delete(d.Drive.PnpId, d.Drive.DiskSize); }
        public string LogFile() { return File.Exists(Paths.Log) ? Paths.Log : Paths.DataDir; }
        public string CatalogFile() { return File.Exists(Paths.Catalog) ? Paths.Catalog : Paths.DataDir; }
    }

    // Made-up drives, one for each case the window handles, and tests that take seconds instead of hours.
    // Nothing is written anywhere: not the disks, not the log, not the catalog.
    class DemoDrives : IDrives
    {
        class Disk
        {
            public FlashDrive D = new FlashDrive();
            public long RealMB;                  // what it really holds
            public bool Media = true;
            public bool Present = true;          // false: unplugged, or dropped off the USB (its test waits for it)
            public string Letter = "", Fs = "", Label = "";
            public long PartMB, UsedMB;
            public string ServiceLetter = "";    // a small partition without a file system before the main one, as some drives come
            public List<string> Files = new List<string>();
            public LowLevelState Half;           // a low-level test stopped halfway
            public double HalfSeconds;           // how far it was, in the demo's seconds
        }

        class Worker
        {
            public int Pid;
            public string Kind;
            public Disk Disk;
            public DateTime Start = DateTime.Now;
            public bool StopAsked, Done;
            public string Fs = "", Label = "";
            public long FormatMB;
            public bool FormatAfter;
            public int Logged;                   // lines already in the log
            public readonly Dictionary<string, object> S = new Dictionary<string, object>();
        }

        readonly List<Disk> disks = new List<Disk>();
        readonly List<Worker> workers = new List<Worker>();
        readonly Dictionary<string, TestedDrive> tested = new Dictionary<string, TestedDrive>();
        int nextPid = 90001;

        public bool Demo { get { return true; } }
        public bool CatalogBusy { get { return false; } }

        public DemoDrives()
        {
            // case 4: tested, FAKE, but formatted at the declared size
            Disk a = Add(21, "Generic Flash Disk", "0000:7777", "F9E662C3", 60000, 14016, "P", "exFAT", "broken2", 60000, 0);
            tested[a.D.Serial] = new TestedDrive { Date = DateTime.Today, Verdict = "FAKE", GoodMB = 14016 };
            AddCatalogRow(a, "low-level", "FAKE", 14016, "FAKE: only 14,016 MB of the declared 60,000 MB hold data");
            // case 2: the user's files on it
            Disk b = Add(22, "SanDisk Cruzer Blade", "0781:5567", "4C530001230517", 15200, 15200, "Q", "FAT32", "SANDISK", 15200, 3100);
            b.Files.AddRange(new[] { "Photos 2019", "CV 2019.docx", "taxes 2020.xlsx", "music", "notes.txt" });
            // case 3: nothing readable on it
            Add(23, "USB DISK 2.0", "090C:1000", "AA00000000011", 31000, 7800, "", "", "", 0, 0);
            // case 1: empty, genuine
            Add(24, "Kingston DataTraveler", "0951:1666", "E0D55EA5741", 29500, 29500, "R", "exFAT", "KINGSTON", 29500, 0);
            // case 1: empty, a fake
            Add(25, "Intenso Rainbow Line", "1F75:0917", "1234567890", 128000, 7900, "S", "exFAT", "", 128000, 0);
            // a low-level test stopped halfway, while writing
            Disk h = Add(27, "Verbatim Store n Go", "18A5:0302", "07A80F1B2C3D", 32000, 32000, "", "", "", 0, 0);
            h.Half = new LowLevelState();
            h.Half.PnpId = h.D.PnpId; h.Half.DiskSize = h.D.DiskSize; h.Half.Stamp = DateTime.Today.AddHours(9).ToString("yyyy-MM-dd HH.mm.ss");
            h.Half.Phase = "write"; h.Half.Blocks = 32000; h.Half.NextBlock = 12800; h.Half.Paused = true; h.Half.FormatFs = "exFAT";
            h.HalfSeconds = Probe + 0.4 * Write;
            // two partitions on one disk: a 16 MB one with a letter but no file system, then a fake filled by another tool
            Disk p = Add(28, "Flash USB Disk", "1225:3238", "3727122C772D", 61000, 14848, "U", "exFAT", "blu1", 60984, 60984);
            p.ServiceLetter = "T";
            p.Files.Add("$chkflsh.tmp");
            // a card reader without a card
            Disk e = Add(26, "Mass Storage Device", "058F:6366", "058F63666485", 0, 0, "", "", "", 0, 0);
            e.Media = false;
            // a drive that dropped off the USB during its low-level test: the test waits for it
            Disk g = Add(29, "General UDisk", "048D:1234", "", 60000, 14336, "", "", "", 0, 0);
            g.Present = false;
            Worker gw = new Worker();
            gw.Pid = nextPid++; gw.Kind = "low-level"; gw.Disk = g;
            gw.S["Pid"] = gw.Pid; gw.S["Kind"] = "low-level"; gw.S["PnpId"] = g.D.PnpId; gw.S["DiskNumber"] = 29; gw.S["Letter"] = "";
            gw.S["Model"] = g.D.Model; gw.S["SizeMB"] = g.D.SizeMB; gw.S["Result"] = ""; gw.S["Ended"] = false;
            gw.S["Phase"] = "waiting for the drive"; gw.S["Message"] = "the drive is not there: waiting for it to come back";
            gw.S["DoneMB"] = 0; gw.S["TotalMB"] = 1; gw.S["WaitingSince"] = DateTime.Now.AddMinutes(-40).ToString("s");
            gw.S["Lines"] = new[] { "2. Writing and reading every MB of the disk, in order", "   Written 60,000 MB in 3 h 49 min (4.4 MB/s)",
                "   Error: A device which does not exist was specified. Opening the drive again and repeating",
                "   The drive is not there (sleep, hibernation, unplugged?): waiting for it to come back; the PC may sleep meanwhile" };
            gw.Logged = 4;
            workers.Add(gw);
        }

        Disk Add(int number, string model, string vidPid, string serial, long declaredMB, long realMB, string letter, string fs, string label, long partMB, long usedMB)
        {
            Disk k = new Disk();
            k.D.DiskNumber = number; k.D.Model = model; k.D.VidPid = vidPid; k.D.Serial = serial; k.D.PnpId = "DEMO\\" + number;
            k.D.DiskSize = declaredMB << 20; k.D.UsbBus = true;
            k.RealMB = realMB; k.Letter = letter; k.Fs = fs; k.Label = label; k.PartMB = partMB; k.UsedMB = usedMB;
            disks.Add(k);
            return k;
        }

        public List<DeviceRow> Scan()
        {
            List<DeviceRow> rows = new List<DeviceRow>();
            foreach (Disk k in disks)
            {
                if (!k.Present) continue;
                if (k.Media && k.ServiceLetter != "")
                {
                    DeviceRow s = new DeviceRow(); s.Key = k.ServiceLetter + ":"; s.Media = true; s.LowLevel = k.Half;
                    s.Drive = Copy(k.D); s.Drive.Letter = k.ServiceLetter; s.Drive.PartitionOffset = 1L << 20; s.Drive.PartitionSize = 16L << 20;
                    rows.Add(s);
                }
                DeviceRow r = new DeviceRow();
                r.Media = k.Media;
                r.LowLevel = k.Half;
                if (!k.Media || k.Letter == "")
                {
                    r.Key = "disk " + k.D.DiskNumber;
                    r.Drive = k.D;
                    rows.Add(r);
                    continue;
                }
                r.Key = k.Letter + ":";
                FlashDrive v = Copy(k.D);
                v.Letter = k.Letter; v.PartitionOffset = 1L << 20; v.PartitionSize = k.PartMB << 20;
                v.FileSystem = k.Fs; v.Label = k.Label; v.VolumeSize = k.PartMB << 20; v.VolumeFree = (k.PartMB - k.UsedMB) << 20;
                r.Drive = v;
                r.Files = new List<string>(k.Files);
                r.Folders = new HashSet<string>(k.Files.Where(n => Path.GetExtension(n) == ""));      // the demo's folders have no extension
                rows.Add(r);
            }
            return rows;
        }

        static FlashDrive Copy(FlashDrive d)
        {
            FlashDrive c = new FlashDrive();
            c.DiskNumber = d.DiskNumber; c.DiskSize = d.DiskSize; c.Model = d.Model; c.PnpId = d.PnpId; c.VidPid = d.VidPid; c.Serial = d.Serial; c.UsbBus = true;
            return c;
        }

        public void Start(string arguments)
        {
            List<string> a = Split(arguments);
            Worker w = new Worker();
            w.Pid = nextPid++;
            w.Kind = a[0] == "lowlevel" ? "low-level" : a[0];
            if (w.Kind == "low-level" || w.Kind == "format")
            {
                int number = int.Parse(a[1]);
                w.Disk = disks.First(k => k.D.DiskNumber == number);
                int f = a.IndexOf("--format-after");
                if (f > 0) { w.FormatAfter = true; w.Fs = a[f + 1]; w.Label = a[f + 2]; }
                // a half-done test goes on, unless --restart
                if (w.Kind == "low-level" && w.Disk.Half != null && !a.Contains("--restart"))
                {
                    w.Start = DateTime.Now.AddSeconds(-w.Disk.HalfSeconds);
                    if (f < 0 && w.Disk.Half.FormatFs != "") { w.FormatAfter = true; w.Fs = w.Disk.Half.FormatFs; w.Label = w.Disk.Half.FormatLabel; }
                }
                if (w.Kind == "low-level") w.Disk.Half = null;
                if (w.Kind == "format") { w.FormatMB = a[2] == "all" ? w.Disk.D.SizeMB : long.Parse(a[2]); w.Fs = a[3]; w.Label = a[4]; }
            }
            else
            {
                string letter = a[1].TrimEnd(':');
                w.Disk = disks.First(k => k.Letter == letter);
            }
            w.S["Pid"] = w.Pid; w.S["Kind"] = w.Kind; w.S["PnpId"] = w.Disk.D.PnpId; w.S["DiskNumber"] = w.Disk.D.DiskNumber;
            w.S["Letter"] = w.Kind == "quick" || w.Kind == "full" ? w.Disk.Letter : "";
            w.S["Result"] = ""; w.S["Ended"] = false; w.S["Message"] = ""; w.S["Phase"] = "starting";
            workers.Add(w);
        }

        // the arguments, with "..." for an empty or spaced label
        static List<string> Split(string s)
        {
            List<string> list = new List<string>();
            StringBuilder cur = new StringBuilder();
            bool quoted = false, any = false;
            foreach (char c in s)
            {
                if (c == '"') { quoted = !quoted; any = true; }
                else if (c == ' ' && !quoted) { if (any) list.Add(cur.ToString()); cur.Clear(); any = false; }
                else { cur.Append(c); any = true; }
            }
            if (any) list.Add(cur.ToString());
            return list;
        }

        public void Stop(int pid) { foreach (Worker w in workers.Where(x => x.Pid == pid)) w.StopAsked = true; }
        public void Kill(int pid) { Stop(pid); }
        public TestedDrive Tested(FlashDrive d) { TestedDrive t; return tested.TryGetValue(d.Serial, out t) ? t : null; }
        readonly Dictionary<string, LastTest> lastTests = new Dictionary<string, LastTest>();
        public LastTest Last(FlashDrive d) { LastTest t; return lastTests.TryGetValue(d.Serial, out t) ? t : null; }
        public void Forget() { }
        public void DeleteHalfDone(DeviceRow d) { }
        public void ForgetLowLevel(DeviceRow d) { foreach (Disk k in disks.Where(x => x.D.PnpId == d.Drive.PnpId)) k.Half = null; }

        // the demo's log and catalog: kept in memory, written to the temp folder when the window opens them
        readonly List<string> log = new List<string>();
        readonly List<string> catalog = new List<string> { "\"Date\";\"Test\";\"Verdict\";\"Model\";\"VidPid\";\"Serial\";\"DeclaredMB\";\"GoodMB\";\"Notes\"" };
        static string DemoFile(string name, IEnumerable<string> lines)
        {
            string dir = Path.Combine(Path.GetTempPath(), "MyFlashTest demo");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, name);
            File.WriteAllLines(path, lines, new UTF8Encoding(true));
            return path;
        }
        public string LogFile() { return DemoFile("MyFlashTest demo.log", log); }
        public string CatalogFile() { return DemoFile("MyFlashTest catalog demo.csv", catalog); }

        void AddCatalogRow(Disk k, string test, string verdict, long goodMB, string notes)
        {
            catalog.Add(string.Join(";", new object[] { DateTime.Now.ToString("yyyy-MM-dd HH.mm.ss"), test, verdict, k.D.Model, k.D.VidPid, k.D.Serial, k.D.SizeMB, goodMB, notes }
                .Select(v => "\"" + Convert.ToString(v).Replace("\"", "\"\"") + "\"")));
            lastTests[k.D.Serial] = new LastTest { Date = DateTime.Now, Kind = test, Result = notes };
        }

        public List<Dictionary<string, object>> Statuses()
        {
            foreach (Worker w in workers.Where(x => !x.Done)) Advance(w);
            return workers.Select(w =>
            {
                Dictionary<string, object> s = new Dictionary<string, object>(w.S);
                s["Alive"] = !w.Done; s["FileTime"] = w.Disk.Present ? w.Start : DateTime.Now;     // a waiting test still writes its status
                return s;
            }).ToList();
        }

        // --- the made-up tests: a few seconds for each phase ---------------------------------
        const double Probe = 6, Write = 20, Read = 8, Format = 3, Full = 20, Quick = 5;

        void Advance(Worker w)
        {
            if (!w.Disk.Present)
            {
                if (w.StopAsked) Finish(w, "STOPPED: the test can go on later from where it is", new List<string>());
                return;
            }
            double t = (DateTime.Now - w.Start).TotalSeconds;
            List<string> lines = new List<string>();
            Disk k = w.Disk;
            if (w.Kind == "low-level")
            {
                long fill = Math.Min(k.RealMB, k.D.SizeMB);
                bool fake = k.RealMB < k.D.SizeMB;
                string verdict = fake ? string.Format("FAKE: only {0:N0} MB of the declared {1:N0} MB hold data", fill, k.D.SizeMB)
                                      : string.Format("OK: all {0:N0} MB hold their data", k.D.SizeMB);
                lines.Add(string.Format("1. Probe: 1025 points of 64 KB, one every {0:N0} MB", k.D.SizeMB / 1024));
                if (t >= Probe)
                {
                    lines.Add(fake ? string.Format("   Points: ok {0}, lost {1}", 1025 * fill / k.D.SizeMB, 1025 - 1025 * fill / k.D.SizeMB) : "   Points: ok 1025");
                    lines.Add(string.Format("2. Writing and reading every MB up to {0:N0} MB, in order", fill));
                }
                if (t >= Probe + Write) lines.Add(string.Format("   Written {0:N0} MB in {1} (7.6 MB/s)", fill, Minutes(fill / 7.6)));
                if (t >= Probe + Write + Read) { lines.Add(string.Format("   Read {0:N0} MB in {1} (18.6 MB/s), 0 MB wrong", fill, Minutes(fill / 18.6))); lines.Add("RESULT: " + verdict); }
                double end = Probe + Write + Read + (w.FormatAfter ? Format : 0);
                if (w.StopAsked || t >= end)
                {
                    // what was written is lost in any case
                    k.Letter = ""; k.ServiceLetter = ""; k.Fs = ""; k.Label = ""; k.PartMB = 0; k.UsedMB = 0; k.Files.Clear();
                    if (w.StopAsked)
                    {
                        // stopped after the probe: it can go on later
                        if (t >= Probe)
                        {
                            LowLevelState h = new LowLevelState();
                            h.PnpId = k.D.PnpId; h.DiskSize = k.D.DiskSize; h.Stamp = w.Start.ToString("yyyy-MM-dd HH.mm.ss"); h.Paused = true;
                            h.Phase = t < Probe + Write ? "write" : "read"; h.Blocks = fill;
                            h.NextBlock = (long)(t < Probe + Write ? (t - Probe) / Write * fill : Math.Min(1, (t - Probe - Write) / Read) * fill);
                            h.FormatFs = w.FormatAfter ? w.Fs : ""; h.FormatLabel = w.FormatAfter ? w.Label : "";
                            k.Half = h; k.HalfSeconds = Math.Min(t, Probe + Write + Read - 0.5);
                        }
                        Finish(w, "STOPPED: the test can go on later from where it is", lines);
                        return;
                    }
                    tested[k.D.Serial] = new TestedDrive { Date = DateTime.Now, Verdict = fake ? "FAKE" : "OK", GoodMB = fill };
                    string result = verdict;
                    AddCatalogRow(k, "low-level", fake ? "FAKE" : "OK", fill, verdict);
                    if (w.FormatAfter) { result += ". " + DoFormat(k, fill, w.Fs, w.Label); lines.Add(result.Substring(verdict.Length + 2)); }
                    Finish(w, result, lines);
                    return;
                }
                if (t < Probe) Phase(w, "probe", "1. probe: writing", (int)(t / Probe * 1025), 1025);
                else if (t < Probe + Write)
                {
                    long done = (long)((t - Probe) / Write * fill);
                    Phase(w, "writing", string.Format("2. writing {0:N0} of {1:N0} MB, 7.6 MB/s, {2} left", done, fill, Minutes((fill - done) / 7.6)), (int)done, (int)fill);
                }
                else if (t < Probe + Write + Read)
                {
                    long done = (long)((t - Probe - Write) / Read * fill);
                    Phase(w, "reading", string.Format("2. reading {0:N0} of {1:N0} MB, 18.6 MB/s, {2} left", done, fill, Minutes((fill - done) / 18.6)), (int)done, (int)fill);
                }
                else Phase(w, "formatting", "Formatting", 0, 0);
            }
            else if (w.Kind == "format")
            {
                if (t >= Format) { string r = DoFormat(k, w.FormatMB, w.Fs, w.Label); lines.Add(r); Finish(w, r, lines); return; }
                Phase(w, "formatting", "Formatting", 0, 0);
            }
            else
            {
                double length = w.Kind == "quick" ? Quick : Full;
                long free = k.PartMB - k.UsedMB;
                bool fake = k.RealMB < k.PartMB;
                if (w.StopAsked) { Finish(w, w.Kind == "full" ? "STOPPED: can be resumed" : "STOPPED", lines); return; }
                if (t >= length)
                {
                    string verdict;
                    if (w.Kind == "quick")
                        verdict = fake ? string.Format("FAKE OR FAULTY (quick test): good capacity between {0:N0} and {1:N0} MB of the disk.", k.RealMB - 64, k.RealMB + 64)
                                       : string.Format("OK (quick test): all 1024 points in the free space, from {0:N0} to {1:N0} MB of the disk, hold their data.", k.UsedMB, k.PartMB);
                    else
                        verdict = fake ? string.Format("FAULTY OR FAKE: first error at MB {0:N0} of the free space. Estimated good capacity: about {1:N0} MB", k.RealMB - k.UsedMB, k.RealMB)
                                       : string.Format("OK: all {0:N0} MB written were read back correctly", free);
                    lines.Add("RESULT: " + verdict);
                    w.S["WriteMBs"] = 7.6; w.S["ReadMBs"] = 18.6;
                    AddCatalogRow(k, w.Kind, verdict.StartsWith("OK") ? "OK" : "FAKE OR FAULTY", fake ? k.RealMB : k.PartMB, verdict);
                    Finish(w, verdict, lines);
                    return;
                }
                if (w.Kind == "quick") Phase(w, "checking", "", (int)(t / length * 1024), 1024);
                else
                {
                    bool writing = t < length * 0.6;
                    long done = (long)((writing ? t / (length * 0.6) : (t - length * 0.6) / (length * 0.4)) * free);
                    Phase(w, writing ? "writing" : "verifying", "", (int)done, (int)free);
                    w.S["MBs"] = writing ? 7.6 : 18.6;
                }
            }
            Publish(w, lines);
        }

        // the last lines for the window; the new ones go to the log too
        void Publish(Worker w, List<string> lines)
        {
            string tag = w.Kind == "quick" || w.Kind == "full" ? w.S["Letter"] + ": " + w.Kind : "disk " + w.Disk.D.DiskNumber + ": " + w.Kind;
            foreach (string l in lines.Skip(w.Logged)) log.Add(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + tag + "  " + l);
            w.Logged = lines.Count;
            w.S["Lines"] = lines.Skip(Math.Max(0, lines.Count - WorkerStatus.LineCount)).ToArray();
        }

        string DoFormat(Disk k, long mb, string fs, string label)
        {
            k.ServiceLetter = ""; k.Letter = FreeLetter(); k.Fs = fs; k.Label = label; k.PartMB = Math.Min(mb, k.D.SizeMB); k.UsedMB = 0; k.Files.Clear();
            return string.Format("Formatted: {0:N0} MB, {1}{2}", k.PartMB, fs, label != "" ? ", label \"" + label + "\"" : "");
        }

        string FreeLetter()
        {
            for (char c = 'P'; c <= 'Z'; c++) if (!disks.Any(k => k.Letter == c.ToString() || k.ServiceLetter == c.ToString())) return c.ToString();
            return "Z";
        }

        static void Phase(Worker w, string phase, string message, int done, int total)
        {
            w.S["Phase"] = phase; w.S["Message"] = message; w.S["DoneMB"] = done; w.S["TotalMB"] = total;
        }

        void Finish(Worker w, string result, List<string> lines)
        {
            if (result.StartsWith("STOPPED")) lines.Add("Stopped by the user");
            Publish(w, lines);
            w.S["Result"] = result; w.S["Ended"] = true; w.Done = true;
        }

        static string Minutes(double seconds) { return seconds >= 3600 ? string.Format("{0} h {1:D2} min", (int)(seconds / 3600), (int)(seconds % 3600 / 60)) : string.Format("{0} min", Math.Max(1, (int)(seconds / 60))); }
    }
}
