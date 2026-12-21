// The command line's view and control of the tests, for whoever has a prompt and no mouse (or an agent).
// The tests are processes of their own: the window only shows them and sends them orders, and so does this.
// Whatever is done here shows in the window too, if it is open.
//
//   list [--json]              the drives, as the window's list
//   report X [--json]          one drive: facts, state, the test running, its last lines
//   start <test arguments>     a test in the background (quick F:, full F:, lowlevel N --yes-erase ...)
//   stop X                     stops the test on X (a test that does not answer is ended)
//   resume X                   goes on with the half-done test of X
//   wait [--hours N]           returns when no test is running (for a script that must not end them, e.g. before hibernating)
// X is a drive letter (J or J:) or a disk number (8 or "disk 8").
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;

namespace MyFlashTest
{
    static class Cli
    {
        public static readonly string[] Commands = { "list", "report", "start", "stop", "resume", "wait" };

        public const string Usage =
            "Following and controlling the tests (also those started from the window, which shows these too):\r\n" +
            "  MyFlashTest list [--json]          the drives and their state, as in the window\r\n" +
            "  MyFlashTest report X [--json]      one drive: facts, state, the test running, its last lines\r\n" +
            "  MyFlashTest start quick F:         any test above, in the background (returns at once)\r\n" +
            "  MyFlashTest stop X                 stops the test on X (one that does not answer is ended)\r\n" +
            "  MyFlashTest resume X               goes on with the half-done test of X\r\n" +
            "  MyFlashTest wait [--hours N]       returns when no test is running (exit 1 if still running after N hours)\r\n" +
            "  X = drive letter (F or F:) or disk number (8)\r\n";

        class Snapshot
        {
            public RealDrives Drives = new RealDrives();
            public List<DeviceRow> Rows;
            public Dictionary<string, RowView> Views;

            public Snapshot()
            {
                Rows = Drives.Scan();
                foreach (DeviceRow d in Rows) if (d.Media) { d.Tested = Drives.Tested(d.Drive); d.Last = Drives.Last(d.Drive); }
                List<Dictionary<string, object>> statuses = Drives.Statuses();
                Rows.AddRange(RowViews.GoneDrives(Rows, statuses));
                Views = RowViews.MakeAll(Rows, statuses);
            }

            // "J", "J:", "8", "disk 8"
            public DeviceRow Find(string what)
            {
                string w = what.Trim().TrimEnd(':').ToUpperInvariant();
                if (w.StartsWith("DISK")) w = w.Substring(4).Trim();
                int n;
                if (int.TryParse(w, out n)) return Rows.FirstOrDefault(r => r.Drive.DiskNumber == n);
                return Rows.FirstOrDefault(r => r.Key.Equals(w + ":", StringComparison.OrdinalIgnoreCase));
            }
        }

        public static int Run(string[] args)
        {
            string command = args[0].ToLowerInvariant();
            bool json = args.Any(a => a.ToLowerInvariant() == "--json");
            string[] rest = args.Skip(1).Where(a => a.ToLowerInvariant() != "--json").ToArray();

            if (command == "start") return Start(rest);
            if (command == "wait") return Wait(rest);
            Snapshot snap = new Snapshot();
            if (command == "list") return List(snap, json);
            if (rest.Length < 1) { Console.WriteLine(Usage); return 1; }
            DeviceRow d = snap.Find(rest[0]);
            if (d == null && command == "stop") return StopWithoutDrive(snap, rest[0]);
            if (d == null) { Console.WriteLine("No drive " + rest[0] + ": see MyFlashTest list"); return 1; }
            RowView v = snap.Views[d.Key];
            if (command == "report") return Report(d, v, json);
            if (command == "stop") return Stop(snap, d, v);
            return Resume(d, v);
        }

        // --- wait: until no test is running, or at most N hours --------------------------------------------
        // Not counted: a test that does not answer (stuck inside Windows, it may never end) and one waiting for a drive
        // that went away (it waits for a person): both would keep the caller waiting for nothing.
        static int Wait(string[] rest)
        {
            double hours = 0;
            int i = Array.FindIndex(rest, a => a.ToLowerInvariant() == "--hours");
            if (i >= 0 && (i + 1 >= rest.Length || !double.TryParse(rest[i + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out hours) || hours <= 0))
            { Console.WriteLine(Usage); return 1; }
            DateTime until = hours > 0 ? DateTime.Now.AddHours(hours) : DateTime.MaxValue;
            string said = null;
            while (true)
            {
                Snapshot snap = new Snapshot();
                List<string> running = new List<string>();
                HashSet<object> pids = new HashSet<object>();
                foreach (DeviceRow d in snap.Rows)
                {
                    RowView v = snap.Views[d.Key];
                    if (v.Live == null || v.Stuck || d.Gone || !pids.Add(RowViews.Get(v.Live, "Pid"))) continue;
                    running.Add(d.Key + " " + RowViews.Str(v.Live, "Kind"));
                }
                if (running.Count == 0) { Console.WriteLine("No test running."); return 0; }
                string now = "Waiting for: " + string.Join(", ", running);
                if (now != said) { Console.WriteLine(DateTime.Now.ToString("HH:mm") + "  " + now); said = now; }
                if (DateTime.Now >= until) { Console.WriteLine(string.Format("Still running after {0} hours.", hours)); return 1; }
                Thread.Sleep(30000);
            }
        }

        // --- what is said about a drive: the same words as the window ----------------------------------
        static Dictionary<string, object> Describe(DeviceRow d, RowView v, bool full)
        {
            FlashDrive f = d.Drive;
            Dictionary<string, object> o = new Dictionary<string, object>();
            o["Drive"] = f.Letter != "" ? f.Letter + ":" : "";
            o["Disk"] = f.DiskNumber >= 0 ? (object)f.DiskNumber : "";
            o["Name"] = f.Label != "" ? f.Label : f.Model;
            o["SizeMB"] = f.SizeMB;
            o["State"] = v.State;
            o["Progress"] = v.Progress;
            o["Speed"] = v.Speed;
            o["Percent"] = v.Percent >= 0 ? (object)Math.Round(v.Percent * 100, 1) : null;
            o["Running"] = v.Live != null ? RowViews.Str(v.Live, "Kind") : "";
            o["NotResponding"] = v.Stuck;
            o["HalfDone"] = d.LowLevel != null && d.LowLevel.HalfDone ? "low-level" : d.State != null ? "full" : "";
            if (!full) return o;
            o["Model"] = f.Model; o["VidPid"] = f.VidPid; o["Serial"] = f.Serial; o["PnpId"] = f.PnpId;
            o["FileSystem"] = f.FileSystem; o["Label"] = f.Label;
            o["Facts"] = RowViews.Facts(d, v);
            o["Files"] = d.Files;
            o["Pid"] = v.Live != null ? RowViews.Get(v.Live, "Pid") : null;
            o["NotRespondingSince"] = v.Stuck ? v.StuckSince.ToString("s") : "";
            o["LastResult"] = v.Result; o["LastKind"] = v.ResultKind;
            o["Lines"] = v.Lines;
            o["Log"] = Paths.Log; o["Catalog"] = Paths.Catalog;
            return o;
        }

        static int List(Snapshot snap, bool json)
        {
            List<Dictionary<string, object>> all = snap.Rows.Select(d => Describe(d, snap.Views[d.Key], false)).ToList();
            if (json) { Console.WriteLine(Json.Write(all)); return 0; }
            if (all.Count == 0) { Console.WriteLine("No USB drives."); return 0; }
            Console.WriteLine(string.Format("{0,-6}{1,-6}{2,-24}{3,10}  {4}", "Drive", "Disk", "Name", "Size", "State"));
            foreach (Dictionary<string, object> o in all)
            {
                Console.WriteLine(string.Format("{0,-6}{1,-6}{2,-24}{3,10}  {4}", o["Drive"], o["Disk"], Cut((string)o["Name"], 23),
                    RowViews.FormatMB(Convert.ToDouble(o["SizeMB"])), o["State"]));
                if ((string)o["Progress"] != "") Console.WriteLine("            " + o["Progress"] + ((string)o["Speed"] != "" ? "   " + o["Speed"] : ""));
            }
            return 0;
        }

        static int Report(DeviceRow d, RowView v, bool json)
        {
            Dictionary<string, object> o = Describe(d, v, true);
            if (json) { Console.WriteLine(Json.Write(o)); return 0; }
            StringBuilder b = new StringBuilder();
            b.AppendLine(d.Key + (d.Drive.Letter != "" ? "  (disk " + d.Drive.DiskNumber + ")" : ""));
            foreach (string line in (List<string>)o["Facts"]) b.AppendLine("  " + line);
            if (d.Files.Count > 0) b.AppendLine(string.Format("  Your files ({0}): {1}", d.Files.Count, string.Join(", ", d.Files.Take(10)) + (d.Files.Count > 10 ? ", ..." : "")));
            b.AppendLine("State:    " + v.State);
            if (v.Progress != "") b.AppendLine("Progress: " + v.Progress);
            if (v.Speed != "") b.AppendLine("Speed:    " + v.Speed);
            if (v.Live != null) b.AppendLine("Test:     " + o["Running"] + ", process " + o["Pid"] + (v.Stuck ? ", NOT RESPONDING" : ""));
            if (v.Result != "") b.AppendLine("Last result (" + v.ResultKind + "): " + v.Result);
            if (v.Lines.Count > 0) { b.AppendLine("Last lines:"); foreach (string l in v.Lines) b.AppendLine("  " + l); }
            b.AppendLine("Log:      " + Paths.Log);
            Console.Write(b.ToString());
            return 0;
        }

        // --- control ------------------------------------------------------------------------------------
        static int Start(string[] testArgs)
        {
            if (testArgs.Length < 2 || !new[] { "quick", "full", "lowlevel", "format" }.Contains(testArgs[0].ToLowerInvariant()))
            {
                Console.WriteLine("start what? e.g. MyFlashTest start quick F:");
                return 1;
            }
            string arguments = string.Join(" ", testArgs.Select(Quote));
            Process p = RealDrives.StartWorker(arguments);
            Console.WriteLine("Started (process " + p.Id + "): " + arguments);
            Console.WriteLine("Follow it with: MyFlashTest report " + testArgs[1]);
            return 0;
        }

        static int Stop(Snapshot snap, DeviceRow d, RowView v)
        {
            if (v.Live == null) { Console.WriteLine("No test is running on " + d.Key + "."); return 1; }
            int pid = Convert.ToInt32(v.Live["Pid"]);
            if (v.Stuck)
            {
                snap.Drives.Kill(pid);
                Console.WriteLine("The test on " + d.Key + " was not responding: ended. Unplug the drive and plug it back in, then: MyFlashTest resume " + d.Key);
                return 0;
            }
            snap.Drives.Stop(pid);
            for (int i = 0; i < 300 && WorkerStatus.Running(pid); i++) Thread.Sleep(100);
            if (WorkerStatus.Running(pid)) { Console.WriteLine("Asked the test on " + d.Key + " to stop: it is still running."); return 1; }
            Console.WriteLine("Stopped the test on " + d.Key + ". A half-done test goes on with: MyFlashTest resume " + d.Key);
            return 0;
        }

        // A test whose drive is gone (it waits for it to come back) has no row: it is found by the disk or letter it started on.
        static int StopWithoutDrive(Snapshot snap, string what)
        {
            string w = what.Trim().TrimEnd(':').ToUpperInvariant();
            if (w.StartsWith("DISK")) w = w.Substring(4).Trim();
            int n;
            bool isNumber = int.TryParse(w, out n);
            Dictionary<string, object> s = snap.Drives.Statuses().FirstOrDefault(x => (bool)x["Alive"] &&
                (isNumber ? RowViews.Str(x, "DiskNumber") == n.ToString() : RowViews.Str(x, "Letter").Equals(w, StringComparison.OrdinalIgnoreCase)));
            if (s == null) { Console.WriteLine("No drive " + what + ": see MyFlashTest list"); return 1; }
            int pid = Convert.ToInt32(s["Pid"]);
            snap.Drives.Stop(pid);
            for (int i = 0; i < 300 && WorkerStatus.Running(pid); i++) Thread.Sleep(100);
            if (WorkerStatus.Running(pid)) { Console.WriteLine("Asked the test of " + what + " (its drive is gone) to stop: it is still running."); return 1; }
            Console.WriteLine("Stopped the test of " + what + ", whose drive is gone.");
            return 0;
        }

        static int Resume(DeviceRow d, RowView v)
        {
            if (v.Live != null) { Console.WriteLine("A test is already running on " + d.Key + "."); return 3; }
            string arguments;
            if (d.LowLevel != null && d.LowLevel.HalfDone) arguments = "lowlevel " + d.Drive.DiskNumber + " --yes-erase";
            else if (d.State != null && d.Drive.Readable) arguments = "full " + d.Drive.Letter + ":";
            else { Console.WriteLine("Nothing half done on " + d.Key + "."); return 1; }
            Process p = RealDrives.StartWorker(arguments);
            Console.WriteLine("Resumed (process " + p.Id + "): " + arguments);
            return 0;
        }

        static string Quote(string a) { return a.Contains(" ") || a == "" ? "\"" + a + "\"" : a; }
        static string Cut(string s, int n) { return s.Length <= n ? s : s.Substring(0, n - 1) + "~"; }
    }
}
