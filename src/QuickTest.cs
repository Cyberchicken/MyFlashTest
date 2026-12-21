// Quick test (about a minute): finds out whether a drive is fake, writing ONLY into free space.
//
// 1. Reserves all the free space with X:\MyFlashTest\quick0.bin (on FAT32 also quick1.bin... of 4 GB
//    each), without filling it (SetFileValidData), and asks the file system where its clusters are.
// 2. Picks sample points of 64 KB inside that file at a fixed stride of disk positions (a power of 2).
// 3. Watch list: on a fake that wraps around, a write at disk position P really lands at P mod R
//    (R = real capacity, usually a power of 2). For every point, the positions P mod 2^k that are NOT
//    in our file (other files, the partition table...) are read and kept before writing.
// 4. Writes the points from the lowest up. After each write it re-reads that point's watched
//    positions: if one changed, the drive is fake and that write landed on someone else's data.
//    The saved content is written back THROUGH OUR OWN FILE at the same point (which lands on the
//    same cell), it is checked, and no more points are written.
// 5. Reads all points back: a fake loses them or returns the content of a lower point.
// 6. Deletes the file and checks the watched positions once more.
// Existing files are never written to directly. The only exposure is a wrap-around fake hitting
// a position that is not watched (real capacity not a power of 2), which step 4 cannot see.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MyFlashTest
{
    // Pattern of a sample point.
    static class QuickPattern
    {
        public const int Size = 64 * 1024;
        public const ulong Magic = 0x4B43495551594DUL;     // "MYQUICK"
        const int Words = Size / 8;

        public static byte[] Make(ulong seed, int index, long diskOffset)
        {
            long[] w = new long[Words];
            w[0] = unchecked((long)Magic); w[1] = index; w[2] = unchecked((long)seed); w[3] = diskOffset;
            ulong b = ((ulong)index << 20) ^ 0xA5A5A5A5UL;
            for (int i = 4; i < Words; i++) w[i] = unchecked((long)Native.Mix(seed ^ b ^ (ulong)i));
            byte[] data = new byte[Size];
            Buffer.BlockCopy(w, 0, data, 0, Size);
            return data;
        }

        // Point number written in the data (if the seed is ours), otherwise -1.
        public static int FoundIndex(byte[] data, ulong seed)
        {
            if (BitConverter.ToUInt64(data, 0) != Magic || BitConverter.ToUInt64(data, 16) != seed) return -1;
            return (int)BitConverter.ToInt64(data, 8);
        }

        public static bool Same(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }
    }

    // Unbuffered 64 KB reads and writes at an offset of a file or a disk.
    sealed class AlignedIo : IDisposable
    {
        public SafeFileHandle Handle;
        IntPtr buffer;

        public AlignedIo(string path, bool write, uint disposition)
        {
            Handle = Native.CreateFileW(path, Native.GENERIC_READ | (write ? Native.GENERIC_WRITE : 0), Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE,
                IntPtr.Zero, disposition, Native.NO_BUFFERING | Native.WRITE_THROUGH, IntPtr.Zero);
            if (Handle.IsInvalid) throw Native.LastError();
            buffer = Native.Alloc(QuickPattern.Size);
        }

        public byte[] Read(long offset)
        {
            Native.Seek(Handle, offset);
            uint done;
            if (!Native.ReadFile(Handle, buffer, QuickPattern.Size, out done, IntPtr.Zero)) throw Native.LastError();
            if (done != QuickPattern.Size) throw new Exception("incomplete read: " + done + " bytes");
            byte[] data = new byte[QuickPattern.Size];
            Marshal.Copy(buffer, data, 0, QuickPattern.Size);
            return data;
        }

        // Only the first 4 KB: enough to see whether a position changed (our pattern has its header there).
        public byte[] ReadHead(long offset)
        {
            Native.Seek(Handle, offset);
            uint done;
            if (!Native.ReadFile(Handle, buffer, HeadSize, out done, IntPtr.Zero)) throw Native.LastError();
            byte[] data = new byte[HeadSize];
            Marshal.Copy(buffer, data, 0, HeadSize);
            return data;
        }
        public const int HeadSize = 4096;

        public void Write(long offset, byte[] data)
        {
            Native.Seek(Handle, offset);
            Marshal.Copy(data, 0, buffer, QuickPattern.Size);
            uint done;
            if (!Native.WriteFile(Handle, buffer, QuickPattern.Size, out done, IntPtr.Zero)) throw Native.LastError();
            if (done != QuickPattern.Size) throw new Exception("incomplete write: " + done + " bytes");
        }

        public void Dispose()
        {
            if (Handle != null) { Handle.Dispose(); Handle = null; }
            Native.Free(buffer); buffer = IntPtr.Zero;
        }
    }

    // Where the clusters of our file are on the disk.
    class FileMap
    {
        public struct Extent { public int File; public long FileOffset, DiskOffset, Length; }
        public readonly List<Extent> Extents = new List<Extent>();

        // Adds the clusters of one of our files (number fileIndex) to the map.
        public void Add(int fileIndex, SafeFileHandle file, SafeFileHandle volume, long partitionOffset, long clusterSize, long sectorSize)
        {
            FileMap map = this;
            // where cluster 0 is, in sectors from the start of the volume (FAT/exFAT: the cluster heap; NTFS: 0)
            long baseSectors = 0;
            IntPtr outBuf = Marshal.AllocHGlobal(8);
            try
            {
                uint r;
                if (Native.DeviceIoControl(volume, Native.FSCTL_GET_RETRIEVAL_POINTER_BASE, IntPtr.Zero, 0, outBuf, 8, out r, IntPtr.Zero))
                    baseSectors = Marshal.ReadInt64(outBuf);
                else throw new Exception("cannot read the file system layout (FSCTL_GET_RETRIEVAL_POINTER_BASE): " + Native.LastError().Message);
            }
            finally { Marshal.FreeHGlobal(outBuf); }
            long heap = partitionOffset + baseSectors * sectorSize;

            const int OutSize = 64 * 1024;
            IntPtr inBuf = Marshal.AllocHGlobal(8), outB = Marshal.AllocHGlobal(OutSize);
            try
            {
                long vcn = 0;
                while (true)
                {
                    Marshal.WriteInt64(inBuf, vcn);
                    uint r;
                    bool ok = Native.DeviceIoControl(file, Native.FSCTL_GET_RETRIEVAL_POINTERS, inBuf, 8, outB, OutSize, out r, IntPtr.Zero);
                    int err = Marshal.GetLastWin32Error();
                    if (!ok && err != Native.ERROR_MORE_DATA) throw new System.ComponentModel.Win32Exception(err);
                    int count = Marshal.ReadInt32(outB);
                    long start = Marshal.ReadInt64(outB, 8);
                    for (int i = 0; i < count; i++)
                    {
                        long next = Marshal.ReadInt64(outB, 16 + i * 16);
                        long lcn = Marshal.ReadInt64(outB, 24 + i * 16);
                        if (lcn >= 0)
                        {
                            Extent e = new Extent();
                            e.File = fileIndex; e.FileOffset = start * clusterSize; e.DiskOffset = heap + lcn * clusterSize; e.Length = (next - start) * clusterSize;
                            map.Extents.Add(e);
                        }
                        start = next;
                    }
                    if (ok) break;
                    vcn = start;
                }
            }
            finally { Marshal.FreeHGlobal(inBuf); Marshal.FreeHGlobal(outB); }
        }

        // File and file offset of a disk range, or -1 if the range is not entirely inside one of our files.
        public long FileOffsetOf(long diskOffset, long length, out int fileIndex)
        {
            foreach (Extent e in Extents)
                if (diskOffset >= e.DiskOffset && diskOffset + length <= e.DiskOffset + e.Length) { fileIndex = e.File; return e.FileOffset + (diskOffset - e.DiskOffset); }
            fileIndex = -1;
            return -1;
        }

        public bool Touches(long diskOffset, long length)
        {
            foreach (Extent e in Extents)
                if (diskOffset < e.DiskOffset + e.Length && diskOffset + length > e.DiskOffset) return true;
            return false;
        }
    }

    // The I/O of the test: through our file for the points, raw disk reads for the watched positions.
    // With SimulateCapacity it pretends to be a wrap-around fake, without ever writing outside our file:
    // writes that would land outside it go to a memory overlay.
    class QuickIo : IDisposable
    {
        public readonly List<AlignedIo> Files = new List<AlignedIo>();     // several only on FAT32 (4 GB per file)
        public AlignedIo Disk;
        public readonly FileMap Map = new FileMap();
        public long SimulateCapacity;
        readonly Dictionary<long, byte[]> overlay = new Dictionary<long, byte[]>();

        long Effective(long disk) { return SimulateCapacity > 0 ? disk % SimulateCapacity : disk; }

        public void WritePoint(long disk, byte[] data)
        {
            long eff = Effective(disk);
            int fi;
            long fo = Map.FileOffsetOf(eff, QuickPattern.Size, out fi);
            if (fo >= 0) Files[fi].Write(fo, data);
            else if (SimulateCapacity > 0) overlay[eff] = data;
            else throw new InvalidOperationException("internal error: write outside our file");
        }

        public byte[] ReadPoint(long disk)
        {
            long eff = Effective(disk);
            int fi;
            long fo = Map.FileOffsetOf(eff, QuickPattern.Size, out fi);
            if (fo >= 0) return Files[fi].Read(fo);
            return ReadRaw(eff);
        }

        public byte[] ReadRawHead(long disk)
        {
            byte[] d;
            if (overlay.TryGetValue(disk, out d)) { byte[] h = new byte[AlignedIo.HeadSize]; Buffer.BlockCopy(d, 0, h, 0, h.Length); return h; }
            return Disk.ReadHead(disk);
        }

        public byte[] ReadRaw(long disk)
        {
            byte[] d;
            if (overlay.TryGetValue(disk, out d)) return d;
            return Disk.Read(disk);
        }

        public void CloseFiles()
        {
            foreach (AlignedIo f in Files) f.Dispose();
            Files.Clear();
        }

        public void Dispose()
        {
            CloseFiles();
            if (Disk != null) Disk.Dispose();
        }
    }

    class QuickTest
    {
        public string Letter;
        public int MaxSamples = 1024;
        public long SimulateFakeMB = 0;      // testing only: pretend the drive wraps around beyond this many MB
        const long MinRealCapacity = 256L << 20;
        const int PointSize = QuickPattern.Size;

        readonly WorkerStatus status = new WorkerStatus();

        void UpdateStatus(string phase, long done, long total)
        {
            status["Phase"] = phase; status["DoneMB"] = done; status["TotalMB"] = total; status["MBs"] = 0; status["Message"] = "";
            status.Save();
        }

        // Where a write at p would land on a wrap-around fake. Writing from the lowest point up, the first
        // write beyond a real capacity R lands at p - R, below one stride: exactly 0 when R is a multiple of
        // the stride, so 0 is always checked. The others cover R = powers of 2 for later points.
        const long DenseStep = 1L << 20;
        static bool HeadSame(byte[] head, byte[] full)
        {
            for (int i = 0; i < head.Length; i++) if (head[i] != full[i]) return false;
            return true;
        }

        static IEnumerable<long> AliasCandidates(long p)
        {
            yield return 0;
            for (long r = MinRealCapacity; r < p; r <<= 1) yield return p % r;
        }

        public int Run()
        {
            FlashDrive info = FlashDrive.ForLetter(Letter);
            info.RefuseIfReadOnly();
            status["Kind"] = "quick"; status["Letter"] = info.Letter; status["PnpId"] = info.PnpId; status["DiskNumber"] = info.DiskNumber;
            status["Model"] = info.Model; status["SizeMB"] = info.SizeMB;
            status["Result"] = ""; status["Ended"] = false;
            UpdateStatus("starting", 0, 0);

            FullState full = FullState.Read(info.TestDir);
            if (full != null && TestMutex.IsRunning(full.Seed))
            {
                status["Result"] = "NOT STARTED: a full test is running on " + info.Letter + ":. Stop it first."; status["Ended"] = true; status.Save();
                Console.WriteLine(status["Result"]);
                return 1;
            }


            string stamp = Paths.Stamp();
            TestLog log = new TestLog(info.Letter + ": quick");
            status["LogFile"] = log.File;
            try { return RunTest(info, stamp, log); }
            catch (Exception e)
            {
                status["Ended"] = true; status["Result"] = "ERROR: " + Errors.Text(e); status.Save();
                try { log.Line((string)status["Result"]); log.Line(e.ToString()); } catch { }
                return 1;
            }
        }

        int RunTest(FlashDrive info, string stamp, TestLog log)
        {
            log.Line("MyFlashTest " + stamp + " - quick test");
            log.Line(string.Format("Drive:       {0}:  '{1}'  {2}, disk {3}", info.Letter, info.Label, info.FileSystem, info.DiskNumber));
            log.Line("Model:       " + info.Model);
            log.Line("PNP:         " + info.PnpId);
            log.Line(string.Format("USB:         VID:PID {0}, serial {1}", info.VidPid, info.SerialForName));
            log.Line(string.Format("Declared:    disk {0:N0} MB, partition {1:N0} to {2:N0} MB, free {3:N0} MB",
                info.SizeMB, info.PartitionOffset >> 20, (info.PartitionOffset + info.PartitionSize) >> 20, info.VolumeFree >> 20));
            if (SimulateFakeMB > 0) log.Line("SIMULATION: the drive pretends to wrap around beyond " + SimulateFakeMB + " MB");

            uint spc, bps, fc, tc;
            if (!Native.GetDiskFreeSpaceW(info.Root, out spc, out bps, out fc, out tc)) throw Native.LastError();
            long cluster = (long)spc * bps;
            Native.EnablePrivilege("SeManageVolumePrivilege");

            string dir = info.TestDir;
            DeleteQuickFiles(dir);       // left over by an interrupted quick test: ours
            Directory.CreateDirectory(dir);
            info.RefreshVolume();
            long size = (info.VolumeFree - (8L << 20)) / cluster * cluster;     // 8 MB left to the file system
            bool careful = info.ForeignItems().Count > 0;
            if (size < 16L * PointSize) throw new Exception(string.Format("not enough free space for the quick test ({0:N0} MB free)", info.VolumeFree >> 20));

            QuickIo io = new QuickIo();
            try
            {
                // FAT32 files stop just under 4 GB: there the free space is reserved with several files
                long maxFile = info.FileSystem == "FAT32" ? 0xFFFFFFFFL / cluster * cluster : size;
                using (SafeFileHandle volume = Native.CreateFileW(@"\\.\" + info.Letter + ":", Native.GENERIC_READ, Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero))
                {
                    if (volume.IsInvalid) throw Native.LastError();
                    for (long left = size; left >= cluster; left -= maxFile)
                    {
                        long piece = Math.Min(left, maxFile);
                        AlignedIo f = new AlignedIo(Path.Combine(dir, string.Format("quick{0}.bin", io.Files.Count)), true, Native.CREATE_ALWAYS);
                        io.Files.Add(f);
                        Native.Seek(f.Handle, piece);
                        if (!Native.SetEndOfFile(f.Handle)) throw Native.LastError();
                        if (!Native.SetFileValidData(f.Handle, piece))
                            throw new Exception("the " + info.FileSystem + " file system does not allow reserving space without writing it (SetFileValidData): " + Native.LastError().Message);
                        io.Map.Add(io.Files.Count - 1, f.Handle, volume, info.PartitionOffset, cluster, bps);
                    }
                }
                io.Disk = new AlignedIo(@"\\.\PhysicalDrive" + info.DiskNumber, false, Native.OPEN_EXISTING);
                io.SimulateCapacity = SimulateFakeMB << 20;

                // --- points: disk positions that are multiples of the stride and fall inside our file, plus the highest one
                long stride = PointSize;
                while (info.DiskSize / stride > MaxSamples) stride *= 2;
                List<long> points = new List<long>();
                long top = -1;
                foreach (FileMap.Extent e in io.Map.Extents)
                {
                    long first = (e.DiskOffset + stride - 1) / stride * stride;
                    for (long m = first; m + PointSize <= e.DiskOffset + e.Length; m += stride) points.Add(m);
                    long last = (e.DiskOffset + e.Length - PointSize) / bps * bps;
                    if (e.Length >= PointSize && last > top) top = last;
                }
                if (top >= 0 && !points.Contains(top)) points.Add(top);
                points.Sort();
                int n = points.Count;
                log.Line(string.Format("Points:      {0} of {1} KB in the free space ({2:N0} MB in {3} pieces), one every {4:N0} MB of the disk",
                    n, PointSize >> 10, size >> 20, io.Map.Extents.Count, stride >> 20));

                // --- watch list: where a wrap-around fake would put our writes, outside our file
                Dictionary<long, byte[]> watched = new Dictionary<long, byte[]>();
                foreach (long p in points)
                    foreach (long a in AliasCandidates(p))
                        if (!watched.ContainsKey(a) && !io.Map.Touches(a, PointSize) && a + PointSize <= info.DiskSize) watched[a] = null;
                // Careful mode, when the drive has files: on a fake whose real capacity is not a multiple of the
                // stride, the first write beyond it lands somewhere in the first stride of the disk. Every MB there
                // is watched after every write, so it is caught at once, before any other write can land on the files.
                List<long> dense = new List<long>();
                if (careful)
                {
                    for (long x = DenseStep; x < stride && x + PointSize <= info.DiskSize; x += DenseStep) { dense.Add(x); watched[x] = null; }
                    log.Line(string.Format("Careful:     the drive has files: after every write {0} positions are checked (one every MB of the first {1:N0} MB). " +
                        "If the files are not important, empty the drive: the test is much faster.", dense.Count, stride >> 20));
                }
                int w = 0;
                foreach (long a in watched.Keys.ToList())
                {
                    try { watched[a] = io.ReadRaw(a); } catch { watched.Remove(a); }
                    if (++w % 32 == 0) UpdateStatus("reading watched positions", w, watched.Count);
                }
                log.Line(string.Format("Watched:     {0} positions outside the test file (other data a fake could overwrite)", watched.Count));

                // --- write, from the lowest point up, watching
                ulong seed = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray(), 0);
                Dictionary<int, string> result = new Dictionary<int, string>();
                int written = 0;
                string aliasNote = null;
                long aliasLimit = -1;              // the drive is fake at or below this disk position
                long restoredAt = -1;              // where data outside our file was put back
                System.Diagnostics.Stopwatch timer = System.Diagnostics.Stopwatch.StartNew();
                for (int i = 0; i < n; i++)
                {
                    long p = points[i];
                    try { io.WritePoint(p, QuickPattern.Make(seed, i, p)); }
                    catch (Exception e) { result[i] = "write error"; log.Line(string.Format("  point {0} at {1:N0} MB: write error: {2}", i, p >> 20, Errors.Text(e))); }
                    written = i + 1;
                    foreach (long a in AliasCandidates(p).Concat(dense))
                    {
                        byte[] saved;
                        if (!watched.TryGetValue(a, out saved) || saved == null) continue;
                        byte[] head;
                        try { head = io.ReadRawHead(a); } catch { continue; }
                        if (HeadSame(head, saved)) continue;
                        // our write landed on other data: put it back through the same cell, then stop writing
                        io.WritePoint(p, saved);
                        bool restored = QuickPattern.Same(io.ReadRaw(a), saved);
                        aliasLimit = p; restoredAt = a; result[i] = "lands on " + (a >> 20) + " MB";
                        aliasNote = string.Format("the write at {0:N0} MB landed at {1:N0} MB (outside the test file); {2}", p >> 20, a >> 20,
                            restored ? "the data there was put back and checked" : "WARNING: putting the data back did not check out: data on the drive may be damaged");

                        log.Line("  " + aliasNote);
                        break;
                    }
                    if (aliasLimit >= 0) break;
                    if (i % 32 == 0) UpdateStatus("writing", i, n);
                }

                // --- read back
                for (int i = 0; i < written; i++)
                {
                    if (result.ContainsKey(i)) continue;
                    try
                    {
                        byte[] data = io.ReadPoint(points[i]);
                        if (QuickPattern.Same(data, QuickPattern.Make(seed, i, points[i]))) result[i] = "ok";
                        else { int j = QuickPattern.FoundIndex(data, seed); result[i] = j >= 0 ? "alias:" + j : "lost"; }
                    }
                    catch { result[i] = "read error"; }
                    if (i % 32 == 0) UpdateStatus("verifying", i, written);
                }
                // --- the watched positions once more, while the test file still exists
                // (deleting it changes the file system's own tables, which are among the watched positions)
                int changed = 0;
                foreach (KeyValuePair<long, byte[]> kv in watched)
                {
                    if (kv.Value == null) continue;
                    try { if (!QuickPattern.Same(io.ReadRaw(kv.Key), kv.Value)) { changed++; log.Line(string.Format("  WARNING: watched position {0:N0} MB has changed", kv.Key >> 20)); } }
                    catch { }
                }
                io.CloseFiles();
                DeleteQuickFiles(dir);
                // a fake may lose writes it had confirmed: what was put back is checked again after closing
                if (restoredAt >= 0 && !QuickPattern.Same(io.ReadRaw(restoredAt), watched[restoredAt]))
                {
                    changed++; log.Line(string.Format("  WARNING: the data put back at {0:N0} MB was lost after closing", restoredAt >> 20));
                }

                log.Line(string.Format("Points written {0} of {1}, time {2:N0} s", written, n, timer.Elapsed.TotalSeconds));
                return Verdict(info, stamp, log, points, written, result, aliasLimit, aliasNote, changed);
            }
            finally
            {
                // the reserved files go away in any case: left behind they would fill the drive
                io.Dispose();
                DeleteQuickFiles(dir);
            }
        }

        // Our quick*.bin files, and the folder if nothing else is left in it.
        static void DeleteQuickFiles(string dir)
        {
            try
            {
                if (!Directory.Exists(dir)) return;
                foreach (string f in Directory.GetFiles(dir, "quick*.bin")) System.IO.File.Delete(f);
                if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
            }
            catch { }
        }

        int Verdict(FlashDrive info, string stamp, TestLog log, List<long> points, int written, Dictionary<int, string> result,
            long aliasLimit, string aliasNote, int changed)
        {
            // Which points are really bad. If point i holds the data of point j, i and j are the same physical
            // cell (the fake wraps around): in each group only the lowest is good. Lost or unreadable points are bad.
            int[] cell = Enumerable.Range(0, written).ToArray();
            Func<int, int> find = null;
            find = x => cell[x] == x ? x : (cell[x] = find(cell[x]));
            HashSet<int> bad = new HashSet<int>();
            for (int i = 0; i < written; i++)
            {
                string r = result[i];
                if (r.StartsWith("alias:"))
                {
                    int j = int.Parse(r.Substring(6));
                    if (j < written) { int a = find(i), b = find(j); if (a != b) cell[Math.Max(a, b)] = Math.Min(a, b); }
                    else bad.Add(i);
                }
                else if (r != "ok") bad.Add(i);
            }
            for (int i = 0; i < written; i++) if (find(i) != i) bad.Add(i);

            int okCount = result.Values.Count(v => v == "ok");
            long low = points[0] >> 20, high = (points[written - 1] + PointSize) >> 20;
            string coverage = "";
            long partEnd = (info.PartitionOffset + info.PartitionSize) >> 20;
            if (partEnd < info.SizeMB - 16)
                coverage = string.Format(" The partition ends at {0:N0} MB of {1:N0}: the rest of the disk was not tested (Prepare drive tests it all).", partEnd, info.SizeMB);

            string verdictWord, verdict, note = "";
            long goodMB, badMB = -1;
            if (bad.Count == 0 && aliasLimit < 0)
            {
                verdictWord = "OK";
                goodMB = high;
                verdict = string.Format("OK (quick test): all {0} points in the free space, from {1:N0} to {2:N0} MB of the disk, hold their data.{3}", okCount, low, high, coverage);
            }
            else
            {
                verdictWord = "FAKE OR FAULTY";
                int firstBad = bad.Count > 0 ? bad.Min() : written - 1;
                if (aliasLimit >= 0) firstBad = Math.Min(firstBad, written - 1);
                goodMB = firstBad > 0 ? (points[firstBad - 1] + PointSize) >> 20 : 0;
                badMB = points[firstBad] >> 20;
                IEnumerable<string> kinds = result.Values.GroupBy(v => v.Split(':')[0]).Select(g => g.Key + " " + g.Count());
                note = string.Format("first bad point at {0:N0} MB; bad points {1} of {2} written; reads: {3}", badMB, bad.Count, written, string.Join(", ", kinds));
                if (aliasNote != null) note += "; " + aliasNote;
                verdict = string.Format("FAKE OR FAULTY (quick test): good capacity between {0:N0} and {1:N0} MB of the disk. {2}", goodMB, badMB, note);
                foreach (int i in bad.OrderBy(x => x).Take(20)) log.Line(string.Format("  point {0,3} at {1,10:N0} MB: {2}", i, points[i] >> 20, result[i]));
                if (bad.Count > 20) log.Line(string.Format("  ... and {0} more", bad.Count - 20));
            }
            if (changed > 0) verdict += string.Format(" WARNING: {0} positions outside the test file changed: data on the drive may be damaged", changed);
            log.Line("RESULT: " + verdict);

            Dictionary<string, object> row = new Dictionary<string, object>();
            row["Date"] = stamp; row["Test"] = SimulateFakeMB > 0 ? "quick (simulated)" : "quick"; row["Verdict"] = verdictWord; row["Drive"] = info.Letter + ":";
            row["Label"] = info.Label; row["Model"] = info.Model; row["VidPid"] = info.VidPid; row["Serial"] = info.Serial;
            row["DeclaredMB"] = info.SizeMB; row["GoodMB"] = goodMB; row["FirstErrorMB"] = badMB >= 0 ? badMB.ToString() : "";
            row["WriteMBs"] = ""; row["ReadMBs"] = ""; row["Notes"] = note + coverage;
            Catalog.Add(row, Console.WriteLine);
            status["Ended"] = true; status["Result"] = verdict;
            UpdateStatus("finished", written, written);
            return 0;
        }
    }
}
