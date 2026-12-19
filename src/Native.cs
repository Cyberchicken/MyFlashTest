// Win32 calls used by MyFlashTest: unbuffered file and disk I/O, volume locks, file allocation.
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MyFlashTest
{
    static class Native
    {
        public const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
        public const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2;
        public const uint CREATE_ALWAYS = 2, OPEN_EXISTING = 3;
        public const uint NO_BUFFERING = 0x20000000, WRITE_THROUGH = 0x80000000, SEQUENTIAL = 0x08000000;
        public const int ERROR_DISK_FULL = 112, ERROR_HANDLE_DISK_FULL = 39, ERROR_MORE_DATA = 234;

        public const uint FSCTL_LOCK_VOLUME = 0x90018, FSCTL_UNLOCK_VOLUME = 0x9001C, FSCTL_DISMOUNT_VOLUME = 0x90020;
        public const uint FSCTL_GET_RETRIEVAL_POINTERS = 0x90073, FSCTL_GET_RETRIEVAL_POINTER_BASE = 0x90234;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool WriteFile(SafeFileHandle h, IntPtr buf, uint n, out uint done, IntPtr ov);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ReadFile(SafeFileHandle h, IntPtr buf, uint n, out uint done, IntPtr ov);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetFilePointerEx(SafeFileHandle h, long distance, out long newPos, uint method);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetEndOfFile(SafeFileHandle h);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetFileValidData(SafeFileHandle h, long length);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool FlushFileBuffers(SafeFileHandle h);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool DeviceIoControl(SafeFileHandle h, uint code, IntPtr inBuf, uint inSize, IntPtr outBuf, uint outSize, out uint returned, IntPtr ov);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool GetDiskFreeSpaceW(string root, out uint sectorsPerCluster, out uint bytesPerSector, out uint freeClusters, out uint totalClusters);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr VirtualAlloc(IntPtr addr, UIntPtr size, uint type, uint protect);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool VirtualFree(IntPtr addr, UIntPtr size, uint type);
        [DllImport("kernel32.dll")]
        public static extern bool AttachConsole(int pid);

        [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int which);
        [DllImport("kernel32.dll")] static extern uint GetFileType(IntPtr handle);
        // the output goes to a file or a pipe (a script reading it): write there, not into a console
        public static bool OutputRedirected()
        {
            IntPtr h = GetStdHandle(-11);
            uint type = h == IntPtr.Zero || h == new IntPtr(-1) ? 0 : GetFileType(h);
            return type == 1 || type == 3;      // FILE_TYPE_DISK, FILE_TYPE_PIPE
        }

        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int cmd);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        // Windows' icons for a folder or a type of file
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct SHFILEINFO
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
        }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr SHGetFileInfo(string path, uint attributes, ref SHFILEINFO info, uint size, uint flags);
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr icon);
        public const uint SHGFI_ICON = 0x100, SHGFI_SMALLICON = 0x1, SHGFI_USEFILEATTRIBUTES = 0x10;
        public const uint FILE_ATTRIBUTE_DIRECTORY = 0x10, FILE_ATTRIBUTE_NORMAL = 0x80;
        public const int SW_RESTORE = 9;

        // keep the PC awake (no automatic sleep) while this thread works
        [DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint flags);
        public const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 1;

        // privileges (SetFileValidData needs SeManageVolumePrivilege)
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool LookupPrivilegeValueW(string system, string name, out long luid);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPrivileges state, int len, IntPtr prev, IntPtr retLen);
        [DllImport("kernel32.dll")]
        static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr h);
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        struct TokenPrivileges { public int Count; public long Luid; public int Attributes; }

        // device tree (parent of the USB mass storage device = the USB device with VID/PID and serial)
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Locate_DevNodeW(out int devInst, string id, int flags);
        [DllImport("cfgmgr32.dll")]
        static extern int CM_Get_Parent(out int parent, int devInst, int flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_Device_IDW(int devInst, char[] buffer, int len, int flags);

        public static Win32Exception LastError() { return new Win32Exception(Marshal.GetLastWin32Error()); }

        public static IntPtr Alloc(int size)       // page aligned, as NO_BUFFERING requires
        {
            IntPtr p = VirtualAlloc(IntPtr.Zero, (UIntPtr)(uint)size, 0x3000, 0x04);
            if (p == IntPtr.Zero) throw LastError();
            return p;
        }
        public static void Free(IntPtr p) { if (p != IntPtr.Zero) VirtualFree(p, UIntPtr.Zero, 0x8000); }

        public static ulong Mix(ulong z)           // splitmix64
        {
            z += 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }

        public static void Seek(SafeFileHandle h, long offset)
        {
            long pos;
            if (!SetFilePointerEx(h, offset, out pos, 0)) throw LastError();
        }

        public static void EnablePrivilege(string name)
        {
            IntPtr token;
            if (!OpenProcessToken(GetCurrentProcess(), 0x28, out token)) throw LastError();      // ADJUST_PRIVILEGES | QUERY
            try
            {
                TokenPrivileges tp = new TokenPrivileges();
                tp.Count = 1; tp.Attributes = 2;                                                   // SE_PRIVILEGE_ENABLED
                if (!LookupPrivilegeValueW(null, name, out tp.Luid)) throw LastError();
                if (!AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero) || Marshal.GetLastWin32Error() != 0)
                    throw new Exception("privilege " + name + " not available: run as administrator");
            }
            finally { CloseHandle(token); }
        }

        public static string GetParentDeviceId(string instanceId)
        {
            int dev, parent;
            if (CM_Locate_DevNodeW(out dev, instanceId, 0) != 0) return null;
            if (CM_Get_Parent(out parent, dev, 0) != 0) return null;
            char[] buf = new char[512];
            if (CM_Get_Device_IDW(parent, buf, buf.Length, 0) != 0) return null;
            return new string(buf).TrimEnd('\0');
        }

        public static bool Ioctl(SafeFileHandle h, uint code)
        {
            uint r;
            return DeviceIoControl(h, code, IntPtr.Zero, 0, IntPtr.Zero, 0, out r, IntPtr.Zero);
        }
    }
}
