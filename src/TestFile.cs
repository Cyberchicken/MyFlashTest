// A full-test file: 1 MB blocks, each holding its own number and data derived from that number.
using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MyFlashTest
{
    sealed class BlockFile : IDisposable
    {
        public const int BlockSize = 1 << 20;
        public const ulong Magic = 0x315453454C46594DUL;   // "MYFLEST1"
        const int Words = BlockSize / 8;

        SafeFileHandle handle;
        IntPtr buffer;
        readonly long[] expected = new long[Words];
        readonly long[] actual = new long[Words];

        BlockFile(string path, uint access, uint share, uint disposition, uint flags)
        {
            handle = Native.CreateFileW(path, access, share, IntPtr.Zero, disposition, Native.NO_BUFFERING | Native.SEQUENTIAL | flags, IntPtr.Zero);
            if (handle.IsInvalid) throw Native.LastError();
            buffer = Native.Alloc(BlockSize);
        }

        public static BlockFile Create(string path) { return new BlockFile(path, Native.GENERIC_WRITE, Native.FILE_SHARE_READ, Native.CREATE_ALWAYS, Native.WRITE_THROUGH); }
        public static BlockFile Open(string path) { return new BlockFile(path, Native.GENERIC_READ, Native.FILE_SHARE_READ, Native.OPEN_EXISTING, 0); }

        // A whole disk (\\.\PhysicalDriveN), read and write: the caller seeks to the block.
        public static BlockFile OpenDisk(string path)
        {
            return new BlockFile(path, Native.GENERIC_READ | Native.GENERIC_WRITE, Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE, Native.OPEN_EXISTING, Native.WRITE_THROUGH);
        }

        public void Seek(long offset) { Native.Seek(handle, offset); }

        void Fill(ulong seed, long block)
        {
            expected[0] = unchecked((long)Magic);
            expected[1] = block;
            expected[2] = unchecked((long)seed);
            ulong b = (ulong)block << 17;
            for (int i = 3; i < Words; i++) expected[i] = unchecked((long)Native.Mix(seed ^ b ^ (ulong)i));
        }

        public void WriteBlock(ulong seed, long block)
        {
            Fill(seed, block);
            Marshal.Copy(expected, 0, buffer, Words);
            uint done;
            if (!Native.WriteFile(handle, buffer, BlockSize, out done, IntPtr.Zero)) throw Native.LastError();
            if (done != BlockSize) throw new Exception("incomplete write: " + done + " bytes");
        }

        // Returns the number of wrong 8-byte words (0 = good block).
        // foundBlock = block number written in the block that was read, or -1 if the header is not ours.
        public int ReadCheck(ulong seed, long block, out long foundBlock)
        {
            uint done;
            if (!Native.ReadFile(handle, buffer, BlockSize, out done, IntPtr.Zero)) throw Native.LastError();
            if (done != BlockSize) throw new Exception("incomplete read: " + done + " bytes");
            Marshal.Copy(buffer, actual, 0, Words);
            Fill(seed, block);
            foundBlock = (actual[0] == unchecked((long)Magic) && actual[2] == unchecked((long)seed)) ? actual[1] : -1;
            int bad = 0;
            for (int i = 0; i < Words; i++) if (actual[i] != expected[i]) bad++;
            return bad;
        }

        public void Dispose()
        {
            if (handle != null) { handle.Dispose(); handle = null; }
            Native.Free(buffer); buffer = IntPtr.Zero;
        }
    }
}
