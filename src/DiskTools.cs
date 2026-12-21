// Low-level disk operations for "Prepare drive": they work on \\.\PhysicalDriveN and ERASE the disk
// Only USB disks that are not the system disk.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace MyFlashTest
{
    // A locked and dismounted volume: Windows leaves it alone while we write to the disk.
    sealed class VolumeLock : IDisposable
    {
        SafeFileHandle handle;
        public readonly string Path;

        // Windows may hold a volume for a moment (just plugged in, being looked at): a few tries, a second apart.
        const int Tries = 10;

        public VolumeLock(string volumePath)      // e.g. \\.\E:  or  \\?\Volume{...}  (no trailing \)
        {
            Path = volumePath;
            for (int attempt = 1; ; attempt++)
            {
                try { LockOnce(); return; }
                catch (Exception)
                {
                    if (handle != null) { handle.Dispose(); handle = null; }
                    if (attempt == Tries) throw;
                    Thread.Sleep(1000);
                }
            }
        }

        void LockOnce()
        {
            handle = Native.CreateFileW(Path, Native.GENERIC_READ | Native.GENERIC_WRITE, Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE,
                IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
            if (handle.IsInvalid) throw Native.LastError();
            if (!Native.Ioctl(handle, Native.FSCTL_LOCK_VOLUME))
            {
                // someone has a file open (Explorer...): dismount anyway, then lock
                if (!Native.Ioctl(handle, Native.FSCTL_DISMOUNT_VOLUME)) throw Native.LastError();
                if (!Native.Ioctl(handle, Native.FSCTL_LOCK_VOLUME)) throw Native.LastError();
            }
            if (!Native.Ioctl(handle, Native.FSCTL_DISMOUNT_VOLUME)) throw Native.LastError();
        }

        public void Dispose()
        {
            if (handle == null) return;
            Native.Ioctl(handle, Native.FSCTL_UNLOCK_VOLUME);
            handle.Dispose(); handle = null;
        }

        // Locks and dismounts every volume of the disk (those without a letter too).
        public static List<VolumeLock> LockDisk(int diskNumber)
        {
            List<VolumeLock> locks = new List<VolumeLock>();
            foreach (ManagementObject p in new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT DriveLetter, AccessPaths FROM MSFT_Partition WHERE DiskNumber=" + diskNumber).Get())
            {
                string path = null;
                char c = Convert.ToChar(p["DriveLetter"]);
                if (c >= 'A' && c <= 'Z') path = @"\\.\" + c + ":";
                else
                {
                    string[] paths = p["AccessPaths"] as string[];
                    if (paths != null) path = paths.FirstOrDefault(x => x.StartsWith(@"\\?\Volume"));
                }
                if (path == null) continue;
                path = path.TrimEnd('\\');
                if (locks.Any(l => l.Path == path)) continue;
                try { locks.Add(new VolumeLock(path)); }
                catch (Exception e)
                {
                    foreach (VolumeLock l in locks) l.Dispose();
                    throw new Exception("Cannot lock volume " + path + " (is a program using it?): " + e.Message);
                }
            }
            return locks;
        }
    }

    static class DiskGuard
    {
        // The disk number must still be the same device: numbers can change when drives are plugged in.
        public static FlashDrive Check(int diskNumber, string pnpId, long size)
        {
            FlashDrive d = FlashDrive.ForDisk(diskNumber);
            if (!d.UsbBus) throw new Exception("disk " + diskNumber + " is not a USB disk. Stopping.");
            if (d.IsSystem) throw new Exception("disk " + diskNumber + " is the system disk. Stopping.");
            if (pnpId != null && (d.PnpId != pnpId || d.DiskSize != size))
                throw new Exception("disk " + diskNumber + " is not the same drive any more (unplugged or another one plugged in?). Stopping.");
            d.RefuseIfReadOnly();
            return d;
        }

        // The disk with this device id and size, if it is plugged in and still a USB disk that is not the system disk; otherwise -1.
        public static int FindDisk(string pnpId, long size)
        {
            try
            {
                string id = pnpId.Replace("\\", "\\\\").Replace("'", "\\'");
                foreach (ManagementObject dd in new ManagementObjectSearcher("SELECT Index FROM Win32_DiskDrive WHERE PNPDeviceID='" + id + "'").Get())
                {
                    FlashDrive d = FlashDrive.ForDisk(Convert.ToInt32(dd["Index"]));
                    if (d.UsbBus && !d.IsSystem && d.DiskSize == size) return d.DiskNumber;
                }
            }
            catch { }
            return -1;
        }

        public const uint IOCTL_DISK_UPDATE_PROPERTIES = 0x70140;
    }

    // Where a low-level test is, in a file next to the program, one per drive: the test goes on from there
    // after the PC was turned off or the program closed. It also remembers where a drive stopped working,
    // so that the next test writes only below. Named ~*.tmp: the cloud folder does not sync it (see Paths).
    class LowLevelState
    {
        public string PnpId = "", Stamp = "", Seed = "", FormatFs = "", FormatLabel = "", Notes = "", HangNote = "";
        public string Phase = "";            // write, read, or hung (the probe found a drive that stopped working)
        public long DiskSize, MaxBytes, SimulateCapacity, FillEnd, Blocks, NextBlock, HangLimit;
        public long FirstWriteError = -1, FirstBad = -1, BadMB, FoundInFirstBad = -1;
        public double WriteSeconds, ReadSeconds;
        public double TotalSeconds;          // the whole test so far, every run of it
        public bool LimitedByUser, Paused;   // Paused: stopped by the user, or the drive stopped answering: it does not resume by itself

        public bool HalfDone { get { return Phase == "write" || Phase == "read"; } }

        static string FileFor(string pnpId, long size)
        {
            string device = pnpId.Substring(pnpId.LastIndexOf('\\') + 1);
            return Path.Combine(Paths.DataDir, "~MyFlashTest low-level " + Paths.Machine + " " + Paths.SafeName(device) + " " + (size >> 20) + " MB.tmp");
        }

        public static LowLevelState Read(string pnpId, long size)
        {
            string path = FileFor(pnpId, size);
            if (!File.Exists(path)) return null;
            try
            {
                LowLevelState s = Json.Read<LowLevelState>(File.ReadAllText(path));
                return s.PnpId == pnpId && s.DiskSize == size ? s : null;
            }
            catch { return null; }
        }

        public void Save() { string json = Json.Write(this); Retry.Run(delegate { File.WriteAllText(FileFor(PnpId, DiskSize), json, Encoding.UTF8); }, 20, 50); }
        public static void Delete(string pnpId, long size) { try { File.Delete(FileFor(pnpId, size)); } catch { } }
    }

    // Low-level disk test: the whole declared capacity, under file system and partitions. ERASES the disk.
    // 1. Probe: 64 KB points spread over the declared capacity, written from the bottom up and read back.
    //    It finds quickly where the drive stops holding data, but on fakes the writes beyond the real capacity
    //    can damage single places below it: the probe only gives the part to test.
    // 2. Fill: every MB of that part written in order and read back, like h2testw; nothing is written beyond it.
    //    This gives the result. Its progress is saved (LowLevelState): a test that stopped goes on from there.
    class LowLevelTest
    {
        public int DiskNumber;
        public string PnpId;
        public long DiskSize;
        public Action<string> Log = delegate { };
        public Action<string, int, int> Progress = delegate { };
        public Func<bool> Cancelled = delegate { return false; };
        // The probe is there to catch a fake fast, so the fill does not write beyond its real capacity; the exact
        // boundary is the fill's job. On cheap drives each small scattered write costs 1-3 s (the drive rewrites one of
        // its internal blocks): 1024 points took up to 41 minutes, 128 take a few. A regular stride on purpose: fakes
        // wrap around at round sizes, so a write beyond the capacity lands exactly on another point.
        public int MaxSamples = 128;
        public long SimulateCapacity = 0;   // testing only: pretend the disk wraps around beyond this many bytes
        public long MaxBytes = 0;           // write only below this many bytes (0 = the whole disk)
        public bool Restart;                // throw away a half-done test of this drive instead of going on with it
        public string FormatFs = "", FormatLabel = "";   // the format after the test: kept with a half-done test
        long Map(long off) { return SimulateCapacity > 0 ? off % SimulateCapacity : off; }

        public long GoodBytes = -1;          // result: the capacity that holds data (0 = none or no result)
        public string Verdict = "";          // empty if the test did not finish
        string hangNote = "";
        long hungAt = -1;                    // the probe found that the drive stopped working here
        LowLevelState state;
        Stopwatch timer;
        double earlierSeconds;               // the time of the runs before this one, when it goes on with a test

        void SaveState() { lock (stateLock) { state.TotalSeconds = earlierSeconds + timer.Elapsed.TotalSeconds; state.Save(); } }
        readonly object stateLock = new object();   // the state is also saved by the watch on a drive that stopped answering
        bool stateDone;                             // the state file was deleted: the test is over

        // A drive that stops answering in the middle of a write holds the test inside Windows. Should the test end
        // there (killed, PC restarted), it must not go on by itself as soon as the drive is back: it waits for the user.
        void StuckChanged(bool stuck)
        {
            lock (stateLock)
            {
                if (stateDone || state == null || !state.HalfDone) return;
                state.Paused = stuck;
                SaveState();
            }
        }
        const int Size = QuickPattern.Size;
        const long MB = 1L << 20;
        const int HangErrors = 8;            // this many errors in a row: the drive stopped working
        const int SaveEvery = 64;            // MB between two saves of the progress

        public void Run()
        {
            FlashDrive d = DiskGuard.Check(DiskNumber, PnpId, DiskSize);

            string stamp = Paths.Stamp();
            TestLog log = new TestLog("disk " + d.DiskNumber + ": low-level");
            Action<string> say = s => { log.Line(s); Log(s); };
            say("MyFlashTest " + stamp + " - low-level disk test (erases the disk)");
            say(string.Format("Disk {0}: {1}, VID:PID {2}, serial {3}, declared {4:N0} MB", d.DiskNumber, d.Model, d.VidPid, d.SerialForName, d.SizeMB));

            // a test of this drive that stopped halfway goes on, with the same options; a drive that stopped
            // working last time is written only below that place
            LowLevelState old = LowLevelState.Read(d.PnpId, d.DiskSize);
            if (old != null && Restart)
            {
                say("Starting over: the test of " + old.Stamp + " is thrown away");
                LowLevelState.Delete(d.PnpId, d.DiskSize);
                old = null;
            }
            bool resume = old != null && old.HalfDone && old.MaxBytes == MaxBytes && old.SimulateCapacity == SimulateCapacity;
            if (old != null && old.HalfDone && !resume) say("The test of " + old.Stamp + " had other options: starting over");
            bool limitedByUser = MaxBytes > 0;      // a limit from a previous hang is not the user's
            if (old != null && old.Phase == "hung" && MaxBytes == 0)
            {
                MaxBytes = old.HangLimit;
                say(string.Format("Last time the drive stopped working at {0:N0} MB: this time only the part below is written", old.HangLimit / MB));
            }
            if (resume)
            {
                state = old;
                state.Paused = false;
                if (FormatFs == "") { FormatFs = state.FormatFs; FormatLabel = state.FormatLabel; }
                else { state.FormatFs = FormatFs; state.FormatLabel = FormatLabel; }
                limitedByUser = state.LimitedByUser;
                stamp = state.Stamp;
            }
            else
            {
                state = new LowLevelState();
                state.PnpId = d.PnpId; state.DiskSize = d.DiskSize; state.Stamp = stamp; state.MaxBytes = MaxBytes; state.SimulateCapacity = SimulateCapacity;
                state.LimitedByUser = limitedByUser; state.FormatFs = FormatFs; state.FormatLabel = FormatLabel;
            }
            long testSize = MaxBytes > 0 ? Math.Min(MaxBytes, d.DiskSize) : d.DiskSize;
            if (MaxBytes > 0) say(string.Format("Only the first {0:N0} MB are written", testSize / MB));
            if (SimulateCapacity > 0) say("SIMULATION: the disk pretends to wrap around beyond " + (SimulateCapacity / MB) + " MB");

            PnpId = d.PnpId; DiskSize = d.DiskSize;
            locks = VolumeLock.LockDisk(DiskNumber);
            KeepAwake awake = new KeepAwake(StuckChanged);
            timer = Stopwatch.StartNew();
            earlierSeconds = resume ? state.TotalSeconds : 0;
            string notes = "";
            double writeMBs = 0, readMBs = 0;
            try
            {
                long fillEnd;
                if (resume)
                {
                    fillEnd = state.FillEnd; notes = state.Notes;
                    say(string.Format("Going on with the test of {0}: {1} from {2:N0} of {3:N0} MB", state.Stamp,
                        state.Phase == "write" ? "writing" : "reading", state.NextBlock, state.Blocks));
                }
                else
                {
                    fillEnd = Probe(d, testSize, say, ref notes);
                    if (fillEnd >= 0)
                    {
                        state.FillEnd = fillEnd; state.Blocks = fillEnd / MB; state.NextBlock = 0; state.Notes = notes; state.Phase = "write";
                        state.Seed = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray(), 0).ToString();
                        SaveState();
                    }
                }
                if (fillEnd < 0)
                {
                    GoodBytes = 0;
                    Verdict = string.Format("NOT FINISHED: the drive stopped working at {0:N0} MB (some fakes do that when they are written beyond their real capacity). " +
                        "Unplug it, plug it back in and run this test again: it will write only below {0:N0} MB", hungAt / MB);
                    state.Phase = "hung"; state.HangLimit = hungAt; SaveState();
                }
                else
                {
                    if (fillEnd == 0) say("2. Nothing to write: no point of the probe holds data");
                    else if (fillEnd < d.DiskSize) say(string.Format("2. Writing and reading every MB up to {0:N0} MB, in order", fillEnd / MB));
                    else say("2. Writing and reading every MB of the disk, in order");
                    long firstBad = Fill(d, say, ref writeMBs, ref readMBs, ref notes);
                    // the fill may have stopped early, where the drive stopped working
                    long goodEnd = firstBad >= 0 ? firstBad : Math.Min(fillEnd, state.Blocks * MB);
                    if (firstBad < 0 && limitedByUser && goodEnd >= testSize)
                    {
                        GoodBytes = goodEnd;
                        // "OK (limited)" in the catalog: this is not the drive's capacity
                        Verdict = string.Format("OK (limited): the first {0:N0} MB hold their data (the test was limited to them)", goodEnd / MB);
                    }
                    else if (firstBad < 0 && goodEnd >= d.DiskSize)
                    {
                        GoodBytes = d.DiskSize;
                        Verdict = string.Format("OK: all {0:N0} MB hold their data", d.SizeMB);
                    }
                    else if (goodEnd == 0)
                    {
                        GoodBytes = 0;
                        Verdict = "FAULTY: the drive does not hold data even at its start";
                    }
                    else if (firstBad < 0)
                    {
                        GoodBytes = goodEnd;
                        Verdict = string.Format("FAKE: only {0:N0} MB of the declared {1:N0} MB hold data", goodEnd / MB, d.SizeMB);
                    }
                    else
                    {
                        GoodBytes = goodEnd;
                        Verdict = string.Format("FAULTY: data is lost from {0:N0} MB (declared {1:N0} MB)", goodEnd / MB, d.SizeMB);
                    }
                    Verdict += hangNote;
                    // done: the progress goes away; where the drive stopped working stays, for the next test
                    if (state.HangLimit > 0) { state.Phase = "hung"; SaveState(); }
                    else lock (stateLock) { stateDone = true; LowLevelState.Delete(d.PnpId, d.DiskSize); }
                }

                // clean start of the disk, so Windows sees an empty disk and not our test data
                using (AlignedIo zeroIo = new AlignedIo(Device, true, Native.OPEN_EXISTING))
                {
                    byte[] zero = new byte[Size];
                    for (long off = 0; off < MB && off + Size <= d.DiskSize; off += Size) { try { zeroIo.Write(off, zero); } catch { } }
                    Native.Ioctl(zeroIo.Handle, DiskGuard.IOCTL_DISK_UPDATE_PROPERTIES);
                }
            }
            catch (OperationCanceledException)
            {
                // stopped by the user: it can go on later, but not by itself
                if (state.HalfDone) { state.Paused = true; SaveState(); }
                say("Stopped by the user: the test can go on later from where it is");
                throw;
            }
            finally
            {
                foreach (VolumeLock l in locks) l.Dispose();
                awake.Dispose();
            }
            say(string.Format("Time {0}", Duration(earlierSeconds + timer.Elapsed.TotalSeconds)));
            say("RESULT: " + Verdict + (GoodBytes > 0 ? ". The disk is now empty: partition and format it." : "."));

            Dictionary<string, object> row = new Dictionary<string, object>();
            row["Date"] = stamp; row["Test"] = "low-level"; row["Verdict"] = Verdict.Split(':')[0]; row["Drive"] = "disk " + DiskNumber;
            row["Label"] = ""; row["Model"] = d.Model; row["VidPid"] = d.VidPid; row["Serial"] = d.Serial;
            row["DeclaredMB"] = d.SizeMB; row["GoodMB"] = GoodBytes / MB; row["FirstErrorMB"] = GoodBytes < d.DiskSize ? (GoodBytes / MB).ToString() : "";
            row["WriteMBs"] = writeMBs > 0 ? writeMBs.ToString("0.0") : ""; row["ReadMBs"] = readMBs > 0 ? readMBs.ToString("0.0") : "";
            row["Notes"] = Verdict + notes;
            Catalog.Add(row, say);
        }

        // Step 1. Returns where the fill must stop (bytes, a whole MB), or -1 if the drive hung.
        long Probe(FlashDrive d, long testSize, Action<string> say, ref string notes)
        {
            long stride = Size;
            while (testSize / stride > MaxSamples) stride *= 2;
            List<long> points = new List<long>();
            for (long p = 0; p + Size <= testSize; p += stride) points.Add(p);
            long last = (testSize - Size) / 4096 * 4096;
            if (points[points.Count - 1] != last) points.Add(last);
            int n = points.Count;
            say(string.Format("1. Probe: {0} points of 64 KB, one every {1}", n, stride >= MB ? (stride / MB).ToString("N0") + " MB" : (stride / 1024) + " KB"));

            raw = new AlignedIo(Device, true, Native.OPEN_EXISTING);
            try
            {
                ulong seed = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray(), 0);
                string[] result = new string[n];
                string firstWriteError = null;

                int consecutive = 0, hangAt = -1;
                for (int i = 0; i < n; i++)
                {
                    if (Cancelled()) throw new OperationCanceledException();
                    try { Again(() => { raw.Write(Map(points[i]), QuickPattern.Make(seed, i, points[i])); return true; }, ReopenRaw, say); consecutive = 0; }
                    catch (Exception e)
                    {
                        result[i] = "write error";
                        if (firstWriteError == null) firstWriteError = string.Format("{0:N0} MB: {1}", points[i] / MB, Errors.Text(e));
                        if (++consecutive == HangErrors) { hangAt = i - HangErrors + 1; break; }
                    }
                    if (i % 16 == 0) Progress("1. probe: writing", i, n);
                }
                if (hangAt >= 0)
                {
                    say("First write error at " + firstWriteError);
                    say(string.Format("The drive stopped working at {0:N0} MB: every write fails", points[hangAt] / MB));
                    hungAt = points[hangAt] / MB * MB;
                    return -1;
                }
                for (int i = 0; i < n; i++)
                {
                    if (Cancelled()) throw new OperationCanceledException();
                    if (result[i] != null) continue;
                    try
                    {
                        byte[] data = Again(() => raw.Read(Map(points[i])), ReopenRaw, say);
                        if (QuickPattern.Same(data, QuickPattern.Make(seed, i, points[i]))) result[i] = "ok";
                        else { int j = QuickPattern.FoundIndex(data, seed); result[i] = j >= 0 ? "alias:" + j : "lost"; }
                    }
                    catch { result[i] = "read error"; }
                    if (i % 16 == 0) Progress("1. probe: reading", i, n);
                }

                // A fake that wraps around at R puts a write at p on p - k*R. Every point that shows the data of
                // another one gives a multiple of R, and so does every one of our headers found between the
                // points of the first stride: R is their greatest common divisor.
                long wrapAt = 0;
                Func<long, long, long> gcd = null;
                gcd = (a, b) => b == 0 ? a : gcd(b, a % b);
                for (int i = 0; i < n; i++)
                    if (result[i].StartsWith("alias:")) wrapAt = gcd(wrapAt, Math.Abs(points[int.Parse(result[i].Substring(6))] - points[i]));
                Progress("1. probe: looking for wrapped data", 0, 1);
                for (long off = 0; off < stride && off + Size <= d.DiskSize; off += Size)
                {
                    byte[] chunk;
                    try { chunk = raw.Read(off); } catch { continue; }
                    for (int k = 0; k + 24 <= chunk.Length; k += 512)
                    {
                        if (BitConverter.ToUInt64(chunk, k) != QuickPattern.Magic || BitConverter.ToUInt64(chunk, k + 16) != seed) continue;
                        int j = (int)BitConverter.ToInt64(chunk, k + 8);
                        long x = off + k;
                        if (j >= 0 && j < n && points[j] > x) wrapAt = gcd(wrapAt, points[j] - x);
                    }
                }

                var kinds = result.GroupBy(r => r.Split(':')[0]).Select(g => g.Key + " " + g.Count());
                say("   Points: " + string.Join(", ", kinds));
                if (firstWriteError != null) say("   First write error at " + firstWriteError);
                if (result.Any(r => r != "ok"))
                    for (int a = 0; a < n; )
                    {
                        string kind = result[a].Split(':')[0]; int b = a;
                        while (b + 1 < n && result[b + 1].Split(':')[0] == kind) b++;
                        say(string.Format("  {0,8:N0} - {1,8:N0} MB  {2} ({3} points)", points[a] / MB, points[b] / MB, kind, b - a + 1));
                        a = b + 1;
                    }

                // Where the fill stops: on a wrap-around fake at R; otherwise after the last good point
                // (bad points below it are often damage done by the writes beyond the real capacity: the fill sees).
                long end;
                if (wrapAt > 0 && wrapAt < d.DiskSize)
                {
                    end = wrapAt / MB * MB;
                    say(string.Format("   The drive wraps around at {0:N0} MB: what is written beyond lands on the start", wrapAt / MB));
                    notes += string.Format(" (wraps around at {0:N0} MB)", wrapAt / MB);
                }
                else
                {
                    int t = n;
                    while (t > 0 && result[t - 1] != "ok") t--;
                    // A few good points far beyond a long bad stretch are not capacity: the last ones written are often
                    // read back because nothing wrote over them after. When at least 3 of 4 points after the first good
                    // stretch are bad, the fill stops there; otherwise (a bad area inside a good drive) it checks it all.
                    int first = 0;
                    while (first < n && result[first] == "ok") first++;
                    int after = n - first, okAfter = result.Skip(first).Count(r => r == "ok");
                    if (first > 0 && first < t && after > 0 && (after - okAfter) * 4 >= after * 3)
                    {
                        say(string.Format("   {0} good points beyond the bad stretch from {1:N0} MB are not capacity: the fill stops there", okAfter, points[first] / MB));
                        t = first;
                    }
                    end = t == n ? testSize : t == 0 ? 0 : (points[t - 1] + Size) / MB * MB;
                }
                return Math.Min(end, d.DiskSize);
            }
            finally { raw.Dispose(); }
        }

        // Step 2. Writes every MB below the probe's end in order, then reads it back. Returns the first bad MB (bytes),
        // or -1. Starts or goes on from the state, which it saves every few MB.
        long Fill(FlashDrive d, Action<string> say, ref double writeMBs, ref double readMBs, ref string notes)
        {
            LowLevelState s = state;
            if (s.Blocks == 0) return 0;
            ulong seed = ulong.Parse(s.Seed);
            file = BlockFile.OpenDisk(Device);
            try
            {
                int consecutive = 0;
                if (s.Phase == "write")
                {
                    Stopwatch w = Stopwatch.StartNew();
                    double before = s.WriteSeconds;
                    long from = s.NextBlock;
                    file.Seek(Map(from * MB));
                    for (long b = from; b < s.Blocks; b++)
                    {
                        // the state always says where the test is: saved now and then, and when it is stopped
                        s.NextBlock = b; s.WriteSeconds = before + w.Elapsed.TotalSeconds;
                        if (b > from && b % SaveEvery == 0) SaveState();
                        if (Cancelled()) throw new OperationCanceledException();
                        try { Again(() => { file.WriteBlock(seed, b); return true; }, () => ReopenFile(b), say); consecutive = 0; }
                        catch (Exception e)
                        {
                            if (s.FirstWriteError < 0) { s.FirstWriteError = b; say(string.Format("   First write error at {0:N0} MB: {1}", b, Errors.Text(e))); }
                            file.Seek(Map((b + 1) * MB));
                            if (++consecutive == HangErrors)
                            {
                                say(string.Format("   The drive stopped working at {0:N0} MB: every write fails", b - HangErrors + 1));
                                s.Blocks = b - HangErrors + 1;
                                s.HangLimit = s.Blocks * MB;
                                s.HangNote = string.Format(". The drive stopped working at {0:N0} MB: unplug it and plug it back in", s.Blocks);
                                break;
                            }
                        }
                        if (b % 16 == 0) Progress(FillText("2. writing", b, s.Blocks, b - from, w.Elapsed.TotalSeconds, s.Blocks), (int)b, (int)s.Blocks);
                    }
                    s.WriteSeconds = before + w.Elapsed.TotalSeconds;
                    s.Phase = "read"; s.NextBlock = 0; SaveState();
                    writeMBs = s.Blocks / Math.Max(s.WriteSeconds, 0.001);
                    say(string.Format("   Written {0:N0} MB in {1} ({2:N1} MB/s)", s.Blocks, Duration(s.WriteSeconds), writeMBs));
                }
                else writeMBs = s.Blocks / Math.Max(s.WriteSeconds, 0.001);
                hangNote = s.HangNote;
                long blocks = s.Blocks;

                Stopwatch r = Stopwatch.StartNew();
                double readBefore = s.ReadSeconds;
                long readFrom = s.NextBlock;
                consecutive = 0;
                file.Seek(Map(readFrom * MB));
                for (long b = readFrom; b < blocks; b++)
                {
                    s.NextBlock = b; s.ReadSeconds = readBefore + r.Elapsed.TotalSeconds;
                    if (b > readFrom && b % SaveEvery == 0) SaveState();
                    if (Cancelled()) throw new OperationCanceledException();
                    bool ok;
                    long found = -1;
                    try { ok = Again(() => file.ReadCheck(seed, b, out found), () => ReopenFile(b), say) == 0; consecutive = 0; }
                    catch { ok = false; file.Seek(Map((b + 1) * MB)); consecutive++; }
                    if (!ok)
                    {
                        s.BadMB++;
                        if (s.FirstBad < 0) { s.FirstBad = b; s.FoundInFirstBad = found; }
                    }
                    if (consecutive == HangErrors) { s.BadMB += blocks - b - 1; say(string.Format("   The drive stopped answering at {0:N0} MB", b - HangErrors + 1)); break; }
                    if (b % 16 == 0) Progress(FillText("2. reading", b, blocks, b - readFrom, r.Elapsed.TotalSeconds, 0), (int)b, (int)blocks);
                }
                s.ReadSeconds = readBefore + r.Elapsed.TotalSeconds;
                readMBs = blocks / Math.Max(s.ReadSeconds, 0.001);
                say(string.Format("   Read {0:N0} MB in {1} ({2:N1} MB/s), {3:N0} MB wrong", blocks, Duration(s.ReadSeconds), readMBs, s.BadMB));
                long firstBad = s.FirstBad, foundInFirstBad = s.FoundInFirstBad, firstWriteError = s.FirstWriteError;
                if (firstBad < 0) return -1;

                // The first bad MB holds one of our later MBs: the drive wraps around there (the probe missed it).
                if (foundInFirstBad > firstBad)
                {
                    long wrap = foundInFirstBad - firstBad;
                    say(string.Format("   MB {0:N0} holds what was written at MB {1:N0}: the drive wraps around at {2:N0} MB", firstBad, foundInFirstBad, wrap));
                    notes += string.Format(" (wraps around at {0:N0} MB)", wrap);
                    return wrap * MB;
                }
                say(string.Format("   First wrong MB: {0:N0}", firstBad));
                if (firstWriteError >= 0 && firstWriteError < firstBad) firstBad = firstWriteError;
                return firstBad * MB;
            }
            finally { file.Dispose(); }
        }

        // Sleep, hibernation and unplugging. After an error the operation is repeated once, on the same drive
        // opened again: Windows may need some seconds to find it, maybe as another disk number. A second error
        // is the drive's own.
        List<VolumeLock> locks;
        AlignedIo raw;
        BlockFile file;
        string Device { get { return @"\\.\PhysicalDrive" + DiskNumber; } }

        T Again<T>(Func<T> operation, Action reopen, Action<string> say)
        {
            Stopwatch took = Stopwatch.StartNew();
            try { return operation(); }
            catch (Exception e)
            {
                if (Cancelled()) throw new OperationCanceledException();
                // a drive that hangs on one operation for minutes and then drops off the bus is faulty, not unplugged
                if (took.Elapsed.TotalSeconds >= 60)
                    say(string.Format("   The drive did not answer for {0}, then failed: it is probably FAULTY", Duration(took.Elapsed.TotalSeconds)));
                say("   Error: " + Errors.Text(e) + ". Opening the drive again and repeating");
                WaitForDrive(say);
                reopen();
                return operation();
            }
        }

        void ReopenRaw() { raw.Dispose(); raw = new AlignedIo(Device, true, Native.OPEN_EXISTING); }
        void ReopenFile(long block) { file.Dispose(); file = BlockFile.OpenDisk(Device); file.Seek(Map(block * MB)); }

        void WaitForDrive(Action<string> say)
        {
            bool waited = false;
            try
            {
                while (true)
                {
                    int number = DiskGuard.FindDisk(PnpId, DiskSize);
                    if (number >= 0)
                    {
                        if (waited) say("   The drive is back" + (number != DiskNumber ? " as disk " + number : "") + ": going on");
                        DiskNumber = number;
                        foreach (VolumeLock l in locks) { try { l.Dispose(); } catch { } }
                        locks = VolumeLock.LockDisk(DiskNumber);
                        return;
                    }
                    if (!waited)
                    {
                        say("   The drive is not there (sleep, hibernation, unplugged?): waiting for it to come back; the PC may sleep meanwhile");
                        waited = true;
                        KeepAwake.Waiting = true;
                    }
                    Progress("the drive is not there: waiting for it to come back", 0, 1);
                    for (int i = 0; i < 30; i++) { if (Cancelled()) throw new OperationCanceledException(); Thread.Sleep(100); }
                }
            }
            finally { KeepAwake.Waiting = false; }
        }

        // done: where it is; doneNow: how much of that in this run (the speed), after a resume less than done.
        // toReadAfter: MB still to be read once this phase is over. The time left is for the whole test: the reading is
        // reckoned at the writing speed, a cautious guess (reading is usually 2-3 times faster), so the time left
        // drops faster than the clock once the reading starts.
        static string FillText(string phase, long done, long total, long doneNow, double seconds, long toReadAfter)
        {
            double speed = doneNow / Math.Max(seconds, 0.001);
            string left = doneNow > 16 && speed > 0 ? ", " + Duration((total - done + toReadAfter) / speed) + " left" + (toReadAfter > 0 ? " in all" : "") : "";
            return string.Format("{0} {1:N0} of {2:N0} MB, {3:N1} MB/s{4}", phase, done, total, speed, left);
        }

        static string Duration(double seconds)
        {
            TimeSpan t = TimeSpan.FromSeconds(seconds);
            if (t.TotalHours >= 1) return string.Format("{0} h {1:00} min", (int)t.TotalHours, t.Minutes);
            if (t.TotalMinutes >= 1) return string.Format("{0} min {1:00} s", (int)t.TotalMinutes, t.Seconds);
            return string.Format("{0} s", (int)t.TotalSeconds);
        }
    }

    // Partitions and formats a disk with diskpart (part of every Windows). ERASES the disk.
    static class DiskFormat
    {
        public static void Run(int diskNumber, string pnpId, long size, long partitionMB, string fileSystem, string label, Action<string> say)
        {
            DiskGuard.Check(diskNumber, pnpId, size);
            if (!Regex.IsMatch(fileSystem, "^(exFAT|FAT32|NTFS)$")) throw new Exception("unknown file system " + fileSystem);
            label = Regex.Replace(label ?? "", "[^A-Za-z0-9 _-]", "");
            string script = Path.Combine(Path.GetTempPath(), "MyFlashTest diskpart " + Process.GetCurrentProcess().Id + ".txt");
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("select disk " + diskNumber);
            sb.AppendLine("clean");
            sb.AppendLine("convert mbr");
            sb.AppendLine("create partition primary" + (partitionMB > 0 ? " size=" + partitionMB : ""));
            sb.AppendLine("format fs=" + fileSystem.ToLowerInvariant() + (label != "" ? " label=\"" + label + "\"" : "") + " quick");
            sb.AppendLine("assign");
            sb.AppendLine("exit");
            File.WriteAllText(script, sb.ToString(), Encoding.ASCII);
            try
            {
                say("diskpart: " + sb.ToString().Replace("\r\n", "; "));
                ProcessStartInfo psi = new ProcessStartInfo("diskpart.exe", "/s \"" + script + "\"");
                psi.UseShellExecute = false; psi.CreateNoWindow = true; psi.RedirectStandardOutput = true;
                using (Process p = Process.Start(psi))
                {
                    string output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit();
                    string previous = "";
                    foreach (string raw in output.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string line = raw.Trim();
                        if (line == "" || line == previous) continue;      // diskpart repeats its progress line many times
                        previous = line;
                        if (!line.StartsWith("Microsoft DiskPart") && !line.StartsWith("Copyright") && !line.StartsWith("On computer")) say("  " + line);
                    }
                    if (p.ExitCode != 0) throw new Exception("diskpart failed (exit code " + p.ExitCode + ")");
                }
            }
            finally { try { File.Delete(script); } catch { } }
        }
    }
}
