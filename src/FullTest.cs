// Full test, like h2testw: fills the free space with test files, reads everything back, can be stopped and resumed.
//
// 1. Fills the free space with test files in X:\MyFlashTest. Every 1 MB block holds its own number
//    and pseudo-random data derived from that number.
// 2. Reads everything back bypassing the Windows cache and checks every block. Beyond its real
//    capacity a fake drive loses data or returns the data of a lower block: the check finds the first bad MB.
// 3. Writes the result to the log and the catalog, then deletes the test files.
//
// INTERRUPTIONS: the state lives on the drive (X:\MyFlashTest\state.json), updated after every file.
// Running it again on the same drive (even under another letter, after a power off) resumes from
// there; at most the half-written file is lost. If the drive disappears while working (unplugged,
// hibernation) it waits for it to come back. One worker per test (named mutex): a second one exits.
// Only free space is touched. On a fake drive, writing beyond the real capacity can damage files
// already there: a non-empty drive is refused unless allowNonEmpty.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace MyFlashTest
{
    public class FullState
    {
        public string Seed { get; set; }
        public string Started { get; set; }
        public int FileMB { get; set; }
        public long TotalBlocks { get; set; }
        public long UsedBeforeBytes { get; set; }
        public string Phase { get; set; }               // write, verify, done
        public int FilesWritten { get; set; }
        public int FilesVerified { get; set; }
        public double WriteSeconds { get; set; }
        public double ReadSeconds { get; set; }
        public string WriteError { get; set; }
        public long Good { get; set; }
        public long Bad { get; set; }
        public long Aliased { get; set; }
        public long ReadErrors { get; set; }
        public long FirstBad { get; set; }
        public string FirstBadText { get; set; }
        public bool Paused { get; set; }
        public bool KeepFiles { get; set; }
        public string LogFile { get; set; }

        // Written to .new first, then swapped in: after a power loss at least one of the two copies is left.
        public void Save(string testDir)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(Json.Write(this));
            string newFile = Path.Combine(testDir, "state.new");
            using (FileStream fs = new FileStream(newFile, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }
            string target = Path.Combine(testDir, "state.json");
            if (File.Exists(target)) File.Delete(target);          // only state.new is left here: Read finds it
            File.Move(newFile, target);
        }

        public static FullState Read(string testDir)
        {
            foreach (string name in new[] { "state.json", "state.new" })
            {
                try
                {
                    string file = Path.Combine(testDir, name);
                    if (!File.Exists(file)) continue;
                    FullState s = Json.Read<FullState>(File.ReadAllText(file, Encoding.UTF8));
                    if (s != null && !string.IsNullOrEmpty(s.Seed)) return s;
                }
                catch { }
            }
            return null;
        }
    }

    class DriveGoneException : Exception { }
    class StopRequestedException : Exception { }

    class FullTest
    {
        public string Letter;
        public int MaxMB = 0;            // 0 = all the free space
        public int FileMB = 256;         // after a power off at most one file is rewritten
        public bool AllowNonEmpty, Restart, KeepFiles;

        FlashDrive info;
        string testDir;
        FullState state;
        ulong seed;
        TestLog log;
        Mutex testMutex;
        readonly WorkerStatus status = new WorkerStatus();
        const int BlockSize = BlockFile.BlockSize;

        void UpdateStatus(string phase, long done, long total, double mbs, string message)
        {
            status["Letter"] = info.Letter; status["PnpId"] = info.PnpId;
            status["Phase"] = phase; status["DoneMB"] = done; status["TotalMB"] = total;
            status["MBs"] = Math.Round(mbs, 1); status["Message"] = message;
            status.Save();
        }

        // I/O error: has the drive disappeared (unplugged, hibernation) or is it a real error of the drive?
        bool DriveGone() { return !File.Exists(Path.Combine(testDir, "state.json")) && !File.Exists(Path.Combine(testDir, "state.new")); }
        void StopIfRequested() { if (WorkerStatus.StopRequested()) throw new StopRequestedException(); }
        string TestFileName(int index) { return Path.Combine(testDir, string.Format("MFT_{0:D5}.bin", index)); }
        long ExpectedBlocks(int index) { return Math.Min(state.FileMB, state.TotalBlocks - (long)(index - 1) * state.FileMB); }

        public int Run()
        {
            info = FlashDrive.ForLetter(Letter);
            info.RefuseIfReadOnly();
            testDir = info.TestDir;
            WorkerStatus.ListenForStop();
            status["Kind"] = "full"; status["Phase"] = "starting"; status["Result"] = ""; status["Ended"] = false;
            status["Letter"] = info.Letter; status["PnpId"] = info.PnpId; status["Model"] = info.Model; status["SizeMB"] = info.SizeMB;

            state = FullState.Read(testDir);
            if (state != null)
            {
                // a worker is already on this test: leave it alone, without touching files or status
                testMutex = TestMutex.TryLock(state.Seed);
                if (testMutex == null) { Console.WriteLine("A full test is already running on " + info.Letter + ": - exiting."); return 3; }
                if (Restart) { Directory.Delete(testDir, true); state = null; testMutex.ReleaseMutex(); testMutex.Dispose(); testMutex = null; }
            }
            if (state == null) StartNew(); else Resume();
            seed = ulong.Parse(state.Seed);
            status["LogFile"] = state.LogFile;

            try
            {
                while (true)
                {
                    try { WritePhase(); VerifyPhase(); break; }
                    catch (StopRequestedException) { throw; }
                    catch (DriveGoneException) { WaitDriveBack(); }
                    catch (Exception)
                    {
                        // any error (e.g. "drive not found" while saving the state):
                        // if the drive is gone wait for it to come back, otherwise it is a real error
                        if (!DriveGone()) throw;
                        WaitDriveBack();
                    }
                }
            }
            catch (StopRequestedException)
            {
                // stopped on request: the state is already saved at the last finished file
                if (!DriveGone()) { state.Paused = true; state.Save(testDir); }
                log.Line(string.Format("{0} Stopped on request (phase {1}): run it again to resume.", Paths.Stamp(), state.Phase));
                WorkerStatus.ClearStop();
                status["Ended"] = true; status["Result"] = "STOPPED: can be resumed";
                UpdateStatus("stopped", 0, 0, 0, "");
                return 2;
            }
            catch (Exception e)
            {
                status["Ended"] = true; status["Result"] = "ERROR: " + Errors.Text(e);
                status.Save();
                try { log.Line((string)status["Result"]); log.Line(e.ToString()); } catch { }
                return 1;
            }
            Finish();
            return 0;
        }

        void StartNew()
        {
            List<string> others = info.ForeignItems();
            if (others.Count > 0 && !AllowNonEmpty)
            {
                string msg = string.Format("The drive is not empty ({0} items, e.g. '{1}'). On a fake drive the test can damage the files already there. " +
                    "Empty it, or use --allow-non-empty if you accept the risk.", others.Count, others[0]);
                status["Result"] = "NOT STARTED: " + msg; status["Ended"] = true; status.Save();
                throw new Exception(msg);
            }
            if (Directory.Exists(testDir)) Directory.Delete(testDir, true);
            Directory.CreateDirectory(testDir);

            info.RefreshVolume();

            long total = info.VolumeFree / BlockSize - 1;      // 1 MB margin for the file system
            if (MaxMB > 0 && MaxMB < total) total = MaxMB;
            string stamp = Paths.Stamp();
            state = new FullState();
            state.Seed = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray(), 0).ToString();
            state.Started = stamp; state.FileMB = FileMB; state.TotalBlocks = total;
            state.UsedBeforeBytes = info.VolumeSize - info.VolumeFree;
            state.Phase = "write"; state.WriteError = ""; state.FirstBad = -1; state.FirstBadText = "";
            state.KeepFiles = KeepFiles;
            state.LogFile = Paths.Log;
            testMutex = TestMutex.TryLock(state.Seed);
            state.Save(testDir);
            log = new TestLog(info.Letter + ": full");
            log.Line("MyFlashTest " + stamp + " - full test");
            log.Line(string.Format("Drive:       {0}:  '{1}'  {2}", info.Letter, info.Label, info.FileSystem));
            log.Line("Model:       " + info.Model);
            log.Line("PNP:         " + info.PnpId);
            log.Line(string.Format("USB:         VID:PID {0}, serial {1}", info.VidPid, info.SerialForName));
            log.Line(string.Format("Declared:    disk {0:N0} MB, volume {1:N0} MB, free {2:N0} MB", info.SizeMB, info.VolumeSize >> 20, info.VolumeFree >> 20));
            log.Line(string.Format("Seed {0}. Writing {1:N0} MB in files of {2} MB...", state.Seed, total, FileMB));
        }

        void Resume()
        {
            state.LogFile = Paths.Log;
            log = new TestLog(info.Letter + ": full");
            log.Line(string.Format("{0} Resuming on {1}: (phase {2}, files written {3}, verified {4})", Paths.Stamp(), info.Letter, state.Phase, state.FilesWritten, state.FilesVerified));
            if (state.Paused) { state.Paused = false; state.Save(testDir); }
        }

        void WritePhase()
        {
            if (state.Phase != "write") return;

            // Restart from the last completed file: later (half-written) files are thrown away,
            // and if one of the "completed" ones has the wrong length we restart from it.
            int n = state.FilesWritten;
            for (int i = 1; i <= n; i++)
            {
                FileInfo fi = new FileInfo(TestFileName(i));
                if (!fi.Exists || fi.Length != ExpectedBlocks(i) * BlockSize) { n = i - 1; break; }
            }
            foreach (string path in Directory.GetFiles(testDir, "MFT_*.bin"))
                if (int.Parse(Path.GetFileNameWithoutExtension(path).Substring(4)) > n) File.Delete(path);
            state.FilesWritten = n;

            long written = (long)n * state.FileMB;
            long startWritten = written;
            System.Diagnostics.Stopwatch timer = System.Diagnostics.Stopwatch.StartNew();
            System.Diagnostics.Stopwatch lastStatus = System.Diagnostics.Stopwatch.StartNew();
            while (written < state.TotalBlocks)
            {
                int index = state.FilesWritten + 1;
                long inThisFile = ExpectedBlocks(index);
                string endOfData = null;
                BlockFile f = null;
                try
                {
                    f = BlockFile.Create(TestFileName(index));
                    for (long i = 0; i < inThisFile; i++)
                    {
                        try { f.WriteBlock(seed, written); }
                        catch (Exception e)
                        {
                            if (DriveGone()) throw new DriveGoneException();
                            int code = Errors.Code(e);
                            if (code == Native.ERROR_DISK_FULL || code == Native.ERROR_HANDLE_DISK_FULL) endOfData = "full";      // not a defect
                            else endOfData = "write error at MB " + written + ": " + Errors.Text(e);
                            break;
                        }
                        written++;
                        if (written % 16 == 0)
                        {
                            StopIfRequested();
                            if (lastStatus.ElapsedMilliseconds >= 1000)
                            {
                                UpdateStatus("writing", written, state.TotalBlocks, (written - startWritten) / Math.Max(timer.Elapsed.TotalSeconds, 0.001), "");
                                lastStatus.Restart();
                            }
                        }
                    }
                }
                catch (DriveGoneException) { throw; }
                catch (StopRequestedException) { throw; }
                catch (Exception e)
                {
                    if (DriveGone()) throw new DriveGoneException();
                    endOfData = "error opening file " + index + " at MB " + written + ": " + Errors.Text(e);
                }
                finally { if (f != null) { try { f.Dispose(); } catch { } } }

                if (endOfData != null)
                {
                    // the test shrinks to what was really written
                    state.TotalBlocks = written;
                    if (endOfData != "full") state.WriteError = endOfData;
                    if (File.Exists(TestFileName(index)) && written > (long)(index - 1) * state.FileMB) state.FilesWritten = index;
                    else { try { File.Delete(TestFileName(index)); } catch { } }
                }
                else state.FilesWritten = index;
                state.WriteSeconds += timer.Elapsed.TotalSeconds;
                timer.Restart(); startWritten = written;
                state.Save(testDir);
            }
            log.Line(string.Format("Written {0:N0} MB in {1:N0} s ({2:N1} MB/s)", written, state.WriteSeconds, written / Math.Max(state.WriteSeconds, 0.001)));
            if (!string.IsNullOrEmpty(state.WriteError)) log.Line(state.WriteError);
            state.Phase = "verify";
            state.Save(testDir);
        }

        void VerifyPhase()
        {
            if (state.Phase != "verify") return;
            long total = state.TotalBlocks;
            System.Diagnostics.Stopwatch timer = System.Diagnostics.Stopwatch.StartNew();
            System.Diagnostics.Stopwatch lastStatus = System.Diagnostics.Stopwatch.StartNew();
            long startChecked = -1;
            for (int index = state.FilesVerified + 1; index <= state.FilesWritten; index++)
            {
                long checkedBlocks = (long)(index - 1) * state.FileMB;
                if (startChecked < 0) startChecked = checkedBlocks;
                long blocksInFile = ExpectedBlocks(index);
                // per-file counters: they enter the state only when the file is finished, so a resume reads it again from the start
                long good = 0, bad = 0, aliased = 0, readErrors = 0, firstBad = -1;
                string firstBadText = "";
                BlockFile f = null;
                try { f = BlockFile.Open(TestFileName(index)); }
                catch (Exception e)
                {
                    if (DriveGone()) throw new DriveGoneException();
                    readErrors = blocksInFile; firstBad = checkedBlocks; firstBadText = "cannot open file " + index + ": " + Errors.Text(e);
                }
                if (f != null)
                {
                    try
                    {
                        for (long i = 0; i < blocksInFile; i++)
                        {
                            long block = checkedBlocks + i;
                            long found;
                            try
                            {
                                int wrong = f.ReadCheck(seed, block, out found);
                                if (wrong == 0) good++;
                                else if (found >= 0 && found != block)
                                {
                                    aliased++;
                                    if (firstBad < 0) { firstBad = block; firstBadText = "MB " + block + " holds the data of MB " + found + " (the drive wraps around)"; }
                                }
                                else
                                {
                                    bad++;
                                    if (firstBad < 0) { firstBad = block; firstBadText = "MB " + block + " has " + wrong + " wrong 8-byte words out of 131072"; }
                                }
                            }
                            catch (Exception e)
                            {
                                if (DriveGone()) throw new DriveGoneException();
                                // after an error the file pointer is uncertain: the rest of the file counts as unreadable
                                readErrors += blocksInFile - i;
                                if (firstBad < 0) { firstBad = block; firstBadText = "read error at MB " + block + ": " + Errors.Text(e); }
                                break;
                            }
                            if (i % 16 == 15)
                            {
                                StopIfRequested();
                                if (lastStatus.ElapsedMilliseconds >= 1000)
                                {
                                    UpdateStatus("verifying", block + 1, total, (block + 1 - startChecked) / Math.Max(timer.Elapsed.TotalSeconds, 0.001), "");
                                    lastStatus.Restart();
                                }
                            }
                        }
                    }
                    finally { try { f.Dispose(); } catch { } }
                }
                state.Good += good; state.Bad += bad; state.Aliased += aliased; state.ReadErrors += readErrors;
                if (state.FirstBad < 0 && firstBad >= 0) { state.FirstBad = firstBad; state.FirstBadText = firstBadText; }
                state.FilesVerified = index;
                state.ReadSeconds += timer.Elapsed.TotalSeconds;
                timer.Restart(); startChecked = (long)index * state.FileMB;
                state.Save(testDir);
            }
            state.Phase = "done";
            state.Save(testDir);
        }

        // Waits for the drive to come back, even under another letter (recognised by the seed).
        void WaitDriveBack()
        {
            log.Line(Paths.Stamp() + " The drive has disappeared: waiting for it to come back.");
            while (true)
            {
                UpdateStatus("waiting", 0, 0, 0, "drive unplugged: waiting for it");
                StopIfRequested();
                Thread.Sleep(3000);
                foreach (DriveInfo d in DriveInfo.GetDrives())
                {
                    FullState candidate = FullState.Read(Path.Combine(d.Name, Paths.TestDirName));
                    if (candidate != null && candidate.Seed == state.Seed)
                    {
                        info = FlashDrive.ForLetter(d.Name.Substring(0, 1));
                        testDir = info.TestDir;
                        state = candidate;
                        log.Line(string.Format("{0} Back as {1}:, resuming.", Paths.Stamp(), info.Letter));
                        return;
                    }
                }
            }
        }

        void Finish()
        {
            long checkedBlocks = state.TotalBlocks;
            double readMBs = Math.Round(checkedBlocks / Math.Max(state.ReadSeconds, 0.001), 1);
            double writeMBs = Math.Round(checkedBlocks / Math.Max(state.WriteSeconds, 0.001), 1);
            log.Line(string.Format("Verified {0:N0} MB in {1:N0} s ({2:N1} MB/s)", checkedBlocks, state.ReadSeconds, readMBs));
            log.Line(string.Format("Good {0:N0} MB, wrong {1:N0}, holding other MBs' data {2:N0}, read errors {3:N0}", state.Good, state.Bad, state.Aliased, state.ReadErrors));

            long usedBeforeMB = state.UsedBeforeBytes >> 20;
            string verdictWord, verdict;
            long goodMB;
            if (state.FirstBad < 0 && string.IsNullOrEmpty(state.WriteError))
            {
                verdictWord = "OK";
                goodMB = usedBeforeMB + state.Good;
                verdict = string.Format("OK: all {0:N0} MB written were read back correctly", state.Good);
            }
            else
            {
                verdictWord = "FAULTY OR FAKE";
                long goodUntil = state.FirstBad >= 0 ? state.FirstBad : checkedBlocks;
                goodMB = usedBeforeMB + goodUntil;
                verdict = string.Format("FAULTY OR FAKE: first error at MB {0:N0} of the free space. Estimated good capacity: about {1:N0} MB (already used {2:N0} MB + {3:N0} good MB)",
                    goodUntil, goodMB, usedBeforeMB, goodUntil);
                if (!string.IsNullOrEmpty(state.FirstBadText)) log.Line("First error: " + state.FirstBadText);
            }
            verdict += string.Format(" - write {0:N1} MB/s, read {1:N1} MB/s", writeMBs, readMBs);
            log.Line("RESULT: " + verdict);

            Dictionary<string, object> row = new Dictionary<string, object>();
            row["Date"] = state.Started; row["Test"] = "full"; row["Verdict"] = verdictWord; row["Drive"] = info.Letter + ":";
            row["Label"] = info.Label; row["Model"] = info.Model; row["VidPid"] = info.VidPid; row["Serial"] = info.Serial;
            row["DeclaredMB"] = info.SizeMB; row["GoodMB"] = goodMB; row["FirstErrorMB"] = verdictWord == "OK" ? "" : goodMB.ToString();
            row["WriteMBs"] = writeMBs; row["ReadMBs"] = readMBs;
            row["Notes"] = !string.IsNullOrEmpty(state.FirstBadText) ? state.FirstBadText : (state.WriteError ?? "");
            Catalog.Add(row, Console.WriteLine);

            if (!state.KeepFiles) { Directory.Delete(testDir, true); log.Line("Test files deleted."); }
            else { File.Delete(Path.Combine(testDir, "state.json")); log.Line("Test files left in " + testDir + "."); }
            status["Ended"] = true; status["Result"] = verdict;
            status["WriteMBs"] = writeMBs; status["ReadMBs"] = readMBs;
            UpdateStatus("finished", checkedBlocks, checkedBlocks, readMBs, "");
            Console.WriteLine("Log: " + state.LogFile);
        }
    }
}
