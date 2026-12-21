// What the window shows for each drive (its row, its facts), from the drives and the tests' status files.
// Shared by the window and by the command line (list, report).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace MyFlashTest
{
    class RowView
    {
        public string State = "", Progress = "", Speed = "", Result = "", ResultKind = "";
        public double Percent = -1;
        public Dictionary<string, object> Live, Last;
        public DateTime StuckSince = DateTime.MinValue;    // the running test has not moved since then (a write that does not return)
        public bool Stuck { get { return StuckSince != DateTime.MinValue; } }
        public List<string> Lines = new List<string>();
    }


    static class RowViews
    {
        // --- data ---
        public static object Get(Dictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) ? v : null; }
        public static string Str(Dictionary<string, object> d, string k) { return Convert.ToString(Get(d, k) ?? ""); }
        public static double Num(Dictionary<string, object> d, string k) { object v = Get(d, k); return v == null ? 0 : Convert.ToDouble(v); }

        public static string FormatMB(double mb) { return mb >= 1024 ? string.Format("{0:N1} GB", mb / 1024) : string.Format("{0:N0} MB", mb); }
        public static string FormatEta(double seconds)
        {
            if (seconds <= 0 || double.IsInfinity(seconds) || double.IsNaN(seconds)) return "";
            TimeSpan t = TimeSpan.FromSeconds(seconds);
            return t.TotalHours >= 1 ? string.Format("{0}h {1:D2}m", (int)t.TotalHours, t.Minutes) : string.Format("{0}m {1:D2}s", t.Minutes, t.Seconds);
        }
        public static readonly Dictionary<string, string> phaseNames = new Dictionary<string, string> { { "write", "writing" }, { "verify", "verifying" }, { "done", "result to be written" } };

        // the partition's end in MB: what the volume covers of the disk
        public static long PartitionEndMB(FlashDrive f) { return (f.PartitionOffset + f.PartitionSize) >> 20; }
        // formatted beyond the capacity that holds data (1 MB of slack for the partition's start)
        public static bool TooBig(DeviceRow d) { return d.Tested != null && d.Drive.Letter != "" && PartitionEndMB(d.Drive) > d.Tested.GoodMB + 1; }

        // A test still running whose drive is not there (unplugged, or dropped off the USB by itself) has no drive row:
        // it gets a row of its own, so it can be seen and stopped. No disk number: the drive may come back as another one,
        // and another drive may have taken its number.
        public static List<DeviceRow> GoneDrives(List<DeviceRow> present, List<Dictionary<string, object>> statuses)
        {
            List<DeviceRow> gone = new List<DeviceRow>();
            foreach (Dictionary<string, object> s in statuses)
            {
                string pnp = Str(s, "PnpId");
                if (!(bool)s["Alive"] || pnp == "" || present.Any(d => d.Drive.PnpId == pnp)) continue;
                DeviceRow r = new DeviceRow();
                r.Key = "gone " + Str(s, "Pid"); r.Gone = true; r.Media = true;
                r.Drive = new FlashDrive();
                r.Drive.DiskNumber = -1; r.Drive.PnpId = pnp;
                r.Drive.Model = Str(s, "Model") != "" ? Str(s, "Model") : "drive not connected";
                r.Drive.DiskSize = (long)Num(s, "SizeMB") << 20;
                gone.Add(r);
            }
            return gone;
        }

        public static Dictionary<string, RowView> MakeAll(List<DeviceRow> devices, List<Dictionary<string, object>> statuses)
        {
            List<string> currentLetters = devices.Select(d => d.Drive.Letter).Where(l => l != "").ToList();
            return devices.ToDictionary(d => d.Key, d => Make(d, statuses, currentLetters));
        }

        public static RowView Make(DeviceRow dev, List<Dictionary<string, object>> statuses, List<string> currentLetters)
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
            // a finished test leaves no status file: its result is in the catalog
            else if (dev.Last != null)
            {
                v.Result = dev.Last.Result; v.ResultKind = dev.Last.Kind; v.Speed = dev.Last.Speed;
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
                // a test writes its status every few seconds: silence means it is stuck inside Windows, in a write
                // to a drive that does not answer (a format may take minutes)
                DateTime updated = (DateTime)v.Live["FileTime"];
                if (DateTime.Now - updated > TimeSpan.FromSeconds(kind == "format" || phase.Contains("format") ? 600 : 120))
                {
                    v.StuckSince = updated;
                    v.State = kind + ": NOT RESPONDING";
                    v.Percent = total > 0 ? done / total : -1;
                    v.Progress = string.Format("Not responding since {0:HH:mm}: the drive hangs", updated);
                    return v;
                }
                if (dev.Gone)
                {
                    DateTime since;
                    bool known = DateTime.TryParse(Str(v.Live, "WaitingSince"), CultureInfo.InvariantCulture, DateTimeStyles.None, out since);
                    v.State = kind + ": DRIVE GONE";
                    v.Progress = "Waiting for the drive" + (known ? " since " + since.ToString(since.Date == DateTime.Today ? "HH:mm" : "d MMM HH:mm", CultureInfo.InvariantCulture) : "");
                    v.Percent = total > 0 && phase != "waiting for the drive" ? done / total : -1;
                    v.Speed = "";
                    return v;
                }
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
            if (dev.Drive.ReadOnly) { v.State = "WRITE-PROTECTED"; return v; }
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
            else v.State = (dev.Empty ? "empty" : "has files") + (dev.Drive.Serial == "" ? ", no serial" : ", not tested");
            return v;
        }

        public static List<string> Facts(DeviceRow d, RowView v)
        {
            FlashDrive f = d.Drive;
            List<string> lines = new List<string>();
            if (d.Gone)
            {
                lines.Add(f.Model + (f.DiskSize > 0 ? ", declared " + FormatMB(f.SizeMB) : ""));
                lines.Add("Not connected: a test of it is waiting for it to come back");
                return lines;
            }
            lines.Add(f.Model + ", USB " + (f.VidPid != "" ? f.VidPid : "?") + (f.Serial != "" ? ", serial " + f.Serial : ", no serial"));
            if (!d.Media) return lines;
            if (f.ReadOnly) lines.Add(FlashDrive.ReadOnlyText);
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
            else if (f.Serial == "") lines.Add("No serial: a low-level result can't be tied to it, so it isn't remembered");
            else if (d.LowLevel == null || !d.LowLevel.HalfDone) lines.Add("Never tested low-level");
            if (d.LowLevel != null && d.LowLevel.Phase == "hung")
                lines.Add(string.Format("Last low-level test: it stopped working at {0:N0} MB; the next one writes only below", d.LowLevel.HangLimit >> 20));
            if (v.Live == null && v.Result != "" && (v.ResultKind == "quick" || v.ResultKind == "full"))
                lines.Add("Last " + v.ResultKind + " test: " + v.Result + (v.Speed != "" ? " (" + v.Speed + ")" : ""));
            return lines;
        }

    }
}