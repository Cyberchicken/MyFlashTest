// MyFlashTest: finds fake and faulty USB flash drives and memory cards.
// No arguments: the window. With arguments: one test, as a worker of the window or from the command line.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("MyFlashTest")]
[assembly: System.Reflection.AssemblyProduct("MyFlashTest")]
[assembly: System.Reflection.AssemblyDescription("Finds fake and faulty USB flash drives and memory cards")]
[assembly: System.Reflection.AssemblyVersion("1.1.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.1.0.0")]

namespace MyFlashTest
{
    static class Program
    {
        public const string Version = "1.1";      // also in the assembly attributes above and in the release
        const string Usage =
            "MyFlashTest " + Version + " - finds fake and faulty USB flash drives and memory cards\r\n\r\n" +
            "  MyFlashTest                      opens the window\r\n" +
            "  MyFlashTest quick F:             quick test (about a minute), only free space is written\r\n" +
            "  MyFlashTest full F:              full test, like h2testw; can be stopped and resumed\r\n\r\n" +
            "full options:  --restart  --max-mb N  --file-mb N  --allow-non-empty  --keep-files\r\n" +
            "quick options: --max-samples N  --simulate-fake-mb N (testing only)\r\n\r\n" +
            "Low-level, the whole disk (N = disk number; both ERASE the disk and need --yes-erase):\r\n" +
            "  MyFlashTest lowlevel N --yes-erase [--format-after exFAT|FAT32|NTFS LABEL] [--restart]\r\n" +
            "                                    low-level disk test: real capacity, then formats it at that capacity;\r\n" +
            "                                    a half-done test goes on unless --restart (testing: --max-mb N --simulate-fake-mb R)\r\n" +
            "  MyFlashTest format N MB|all exFAT|FAT32|NTFS LABEL --yes-erase\r\n\r\n" +
            "  MyFlashTest --demo               the window with made-up drives and fast made-up tests: nothing is written\r\n\r\n" +
            "Exit codes: 0 done, 1 error, 2 stopped (can be resumed), 3 already running.\r\n\r\n" + Cli.Usage;

        static int Option(string[] args, string name) { return Array.FindIndex(args, a => a.ToLowerInvariant() == name); }

        // The low-level test and the format work on the whole disk. Run from the window they are workers like the
        // other tests: a status file for the window, stop through the stop event, lines in the log.
        static int DiskCommand(string[] args)
        {
            string kind = args[0].ToLowerInvariant();
            if (args.Length < 2) { Console.WriteLine(Usage); return 1; }
            FlashDrive d = DiskGuard.Check(int.Parse(args[1]), null, 0);
            if (Option(args, "--yes-erase") < 0) { Console.WriteLine(kind + " erases disk " + d.DiskNumber + " (" + d.Model + "): add --yes-erase."); return 1; }

            WorkerStatus status = new WorkerStatus();
            status["Kind"] = kind == "lowlevel" ? "low-level" : "format"; status["DiskNumber"] = d.DiskNumber; status["PnpId"] = d.PnpId;
            status["Model"] = d.Model; status["SizeMB"] = d.SizeMB;     // for the window, should the drive go away
            status["Letter"] = ""; status["Phase"] = "starting"; status["Message"] = ""; status["Result"] = ""; status["Ended"] = false;
            status["LogFile"] = Paths.Log;
            status.Save();
            WorkerStatus.ListenForStop();
            try
            {
                if (kind == "lowlevel") return LowLevel(d, args, status);
                if (args.Length < 5) { Console.WriteLine(Usage); return 1; }
                long mb = args[2].ToLowerInvariant() == "all" ? 0 : long.Parse(args[2]);
                string label = args.Length > 4 && !args[4].StartsWith("--") ? args[4] : "";
                status["Result"] = Format(d.DiskNumber, d.PnpId, d.DiskSize, mb, args[3], label, status);
                status["Ended"] = true; status.Save();
                return 0;
            }
            catch (OperationCanceledException)
            {
                WorkerStatus.ClearStop();
                status["Result"] = "STOPPED: the test can go on later from where it is"; status["Ended"] = true; status.Save();
                return 2;
            }
            catch (Exception e)
            {
                status["Result"] = "ERROR: " + Errors.Text(e); status["Ended"] = true; status.Save();
                throw;
            }
        }

        // lowlevel N --yes-erase [--restart] [--max-mb N] [--simulate-fake-mb R] [--format-after FS LABEL]
        // A half-done test of the drive goes on, unless --restart.
        static bool OtherLowLevelRunning(string pnpId)
        {
            int me = System.Diagnostics.Process.GetCurrentProcess().Id;
            foreach (string f in WorkerStatus.StatusFiles())
            {
                Dictionary<string, object> s;
                try { s = Json.Read<Dictionary<string, object>>(System.IO.File.ReadAllText(f)); } catch { continue; }
                object kind, pnp, pid, ended;
                if (!s.TryGetValue("Kind", out kind) || Convert.ToString(kind) != "low-level") continue;
                if (!s.TryGetValue("PnpId", out pnp) || Convert.ToString(pnp) != pnpId) continue;
                if (!s.TryGetValue("Pid", out pid) || Convert.ToInt32(pid) == me) continue;
                if (s.TryGetValue("Ended", out ended) && Convert.ToBoolean(ended)) continue;
                if (WorkerStatus.Running(Convert.ToInt32(pid))) return true;
            }
            return false;
        }

        static int LowLevel(FlashDrive d, string[] args, WorkerStatus status)
        {
            Mutex one = TestMutex.TryLock("lowlevel-" + Paths.SafeName(d.PnpId).Replace("\\", "_"));
            // the lock may be held by a test that was ended while stuck in a write: Windows keeps that process
            // (and its lock) until the write returns. Only a test that is really running counts.
            if (one == null && !OtherLowLevelRunning(d.PnpId))
                Console.WriteLine("The previous test of this drive is stuck inside Windows: going on without it");
            else if (one == null)
            {
                status["Result"] = "NOT STARTED: a low-level test of this drive is already running"; status["Ended"] = true; status.Save();
                Console.WriteLine(status["Result"]);
                return 3;
            }
            GC.KeepAlive(one);
            LowLevelTest t = new LowLevelTest();
            t.Restart = Option(args, "--restart") > 0;
            t.DiskNumber = d.DiskNumber; t.PnpId = d.PnpId; t.DiskSize = d.DiskSize;   // the log prints to the console too
            int s = Option(args, "--simulate-fake-mb");
            if (s > 0) t.SimulateCapacity = long.Parse(args[s + 1]) << 20;
            int m = Option(args, "--max-mb");
            if (m > 0) t.MaxBytes = long.Parse(args[m + 1]) << 20;
            int f = Option(args, "--format-after");
            if (f > 0) { t.FormatFs = args[f + 1]; t.FormatLabel = f + 2 < args.Length && !args[f + 2].StartsWith("--") ? args[f + 2] : ""; }
            t.Cancelled = WorkerStatus.StopRequested;
            t.Progress = delegate (string text, int done, int total)
            {
                status["Phase"] = ShortPhase(text); status["Message"] = text; status["DoneMB"] = done; status["TotalMB"] = total;
                // when the drive went away, for the window
                if ((string)status["Phase"] != "waiting for the drive") status["WaitingSince"] = "";
                else if (Convert.ToString(status["WaitingSince"] ?? "") == "") status["WaitingSince"] = DateTime.Now.ToString("s");
                status.Save();
            };
            t.Run();
            string result = t.Verdict;
            // formatted at the capacity found; not after a test limited by the user, which does not say the capacity
            // (the format may come from the half-done test this one went on with)
            if (t.FormatFs != "" && t.GoodBytes > 0 && !t.Verdict.StartsWith("OK (limited)"))
            {
                long mb = t.GoodBytes >= d.DiskSize ? 0 : t.GoodBytes >> 20;
                result += ". " + Format(t.DiskNumber, t.PnpId, d.DiskSize, mb, t.FormatFs, t.FormatLabel, status);
            }
            status["Result"] = result; status["GoodMB"] = t.GoodBytes >> 20; status["Ended"] = true;
            status.Save();
            return 0;
        }

        static string Format(int disk, string pnpId, long size, long mb, string fs, string label, WorkerStatus status)
        {
            string what = string.Format("{0}, {1}{2}", mb > 0 ? string.Format("{0:N0} MB", mb) : "the whole disk", fs, label != "" ? ", label \"" + label + "\"" : "");
            status["Phase"] = "formatting"; status["Message"] = "Formatting: " + what; status["DoneMB"] = 0; status["TotalMB"] = 0;
            status.Save();
            TestLog log = new TestLog("disk " + disk + ": format");
            log.Line("Partition and format: " + what);
            DiskFormat.Run(disk, pnpId, size, mb, fs, label, log.Line);
            log.Line("Formatted: " + what);
            return "Formatted: " + what;
        }

        // The words of the low-level test's progress, for the window's list.
        static string ShortPhase(string text)
        {
            if (text.StartsWith("1. probe")) return "probe";
            if (text.StartsWith("2. writing")) return "writing";
            if (text.StartsWith("2. reading")) return "reading";
            if (text.Contains("not there")) return "waiting for the drive";
            return text;
        }

        // To the Recycle Bin, when the window opens: copies of the program renamed to update it while a test was
        // running from it (MyFlashTest.old1.exe...), and the status files that older versions kept next to it.
        // A file still in use stays for the next time.
        static void TrashLeftovers()
        {
            List<string> files = new List<string>();
            try
            {
                files.AddRange(System.IO.Directory.GetFiles(Paths.ProgramDir, "MyFlashTest.old*.exe"));
                files.AddRange(System.IO.Directory.GetFiles(Paths.DataDir, "~MyFlashTest " + Paths.Machine + " *.tmp"));
            }
            catch { return; }
            foreach (string f in files)
            {
                // the Recycle Bin shows a dialog for a file in use: it is tried here first, quietly
                try { using (new System.IO.FileStream(f, System.IO.FileMode.Open, System.IO.FileAccess.ReadWrite, System.IO.FileShare.None)) { } }
                catch { continue; }
                try { Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(f, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin, Microsoft.VisualBasic.FileIO.UICancelOption.DoNothing); }
                catch { }
            }
        }

        [STAThread]
        static int Main(string[] args)
        {
            bool demo = args.Length == 1 && args[0].ToLowerInvariant() == "--demo";
            if (args.Length == 0 || demo)
            {
                // one window at a time (it handles all the drives): a second launch brings the first one forward,
                // also when it is hidden near the clock with tests running. The demo is apart from the real window.
                string name = "Local\\MyFlashTest-window" + (demo ? "-demo" : "");
                bool first;
                Mutex window = new Mutex(true, name, out first);
                EventWaitHandle show = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-show");
                if (!first) { show.Set(); return 0; }
                GC.KeepAlive(window);
                if (!demo) TrashLeftovers();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm(demo ? (IDrives)new DemoDrives() : new RealDrives(), show));
                return 0;
            }
            // the .exe has no console of its own: it shows its output in the one it was started from (the .com has one)
            if (!Native.OutputRedirected() && Native.AttachConsole(-1)) Console.WriteLine();
            try
            {
                string kind = args[0].ToLowerInvariant();
                if (Cli.Commands.Contains(kind)) return Cli.Run(args);
                if (kind == "lowlevel" || kind == "format") return DiskCommand(args);
                if (args.Length < 2 || (kind != "quick" && kind != "full")) { Console.WriteLine(Usage); return 1; }
                if (kind == "full")
                {
                    FullTest t = new FullTest();
                    t.Letter = args[1];
                    for (int i = 2; i < args.Length; i++)
                    {
                        switch (args[i].ToLowerInvariant())
                        {
                            case "--restart": t.Restart = true; break;
                            case "--allow-non-empty": t.AllowNonEmpty = true; break;
                            case "--keep-files": t.KeepFiles = true; break;
                            case "--max-mb": t.MaxMB = int.Parse(args[++i]); break;
                            case "--file-mb": t.FileMB = int.Parse(args[++i]); break;
                            default: Console.WriteLine("Unknown option " + args[i] + "\r\n\r\n" + Usage); return 1;
                        }
                    }
                    using (new KeepAwake()) return t.Run();
                }
                QuickTest q = new QuickTest();
                q.Letter = args[1];
                for (int i = 2; i < args.Length; i++)
                {
                    switch (args[i].ToLowerInvariant())
                    {
                        case "--max-samples": q.MaxSamples = int.Parse(args[++i]); break;
                        case "--simulate-fake-mb": q.SimulateFakeMB = long.Parse(args[++i]); break;
                        default: Console.WriteLine("Unknown option " + args[i] + "\r\n\r\n" + Usage); return 1;
                    }
                }
                using (new KeepAwake()) return q.Run();
            }
            catch (Exception e)
            {
                Console.WriteLine("ERROR: " + Errors.Text(e));
                return 1;
            }
            finally
            {
                if (WorkerStatus.Current != null) WorkerStatus.Current.Discard();
            }
        }
    }
}
