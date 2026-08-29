using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Reclaim.Native;

internal static class Win32
{
    public const uint FILE_ATTRIBUTE_DIRECTORY   = 0x00000010;
    public const uint FILE_ATTRIBUTE_SPARSE_FILE = 0x00000200;
    public const uint FILE_ATTRIBUTE_REPARSE     = 0x00000400;
    public const uint FILE_ATTRIBUTE_COMPRESSED  = 0x00000800;
    public const uint FILE_ATTRIBUTE_OFFLINE     = 0x00001000;
    public const uint FILE_ATTRIBUTE_RECALL_DATA = 0x00400000;  // RECALL_ON_DATA_ACCESS

    // 0x00040000 is deliberately absent. Win32 calls that bit FILE_ATTRIBUTE_RECALL_ON_OPEN,
    // but NTFS stores FILE_ATTRIBUTE_EA in the very same bit of $STANDARD_INFORMATION, and
    // any file carrying extended attributes sets it. Treating it as a cloud marker silently
    // zeroes the size of every EA-bearing file - which on Windows 11 means WindowsApps,
    // DriverStore, the WSL libraries and much of Program Files.
    public const uint FILE_ATTRIBUTE_EA = 0x00040000;

    public const uint GENERIC_READ = 0x80000000;
    public const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, FILE_SHARE_DELETE = 4;
    public const uint OPEN_EXISTING = 3;
    public const uint FILE_FLAG_SEQUENTIAL_SCAN = 0x08000000;

    // Pack = 4 is load-bearing. Native FILETIME is two DWORDs aligned to 4, so the default
    // 8-byte alignment of these longs pushes cFileName four bytes past where Windows puts
    // it — names lose their first two characters and every size is read from the wrong offset.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
    public struct WIN32_FIND_DATA
    {
        public uint dwFileAttributes;
        public long ftCreationTime;
        public long ftLastAccessTime;
        public long ftLastWriteTime;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint dwReserved0;
        public uint dwReserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string cFileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]  public string cAlternateFileName;

        public long Size => ((long)nFileSizeHigh << 32) | nFileSizeLow;
    }

    public enum FINDEX_INFO_LEVELS { Standard = 0, Basic = 1 }
    public enum FINDEX_SEARCH_OPS { NameMatch = 0 }
    public const int FIND_FIRST_EX_LARGE_FETCH = 2;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr FindFirstFileExW(
        string lpFileName, FINDEX_INFO_LEVELS infoLevel, out WIN32_FIND_DATA data,
        FINDEX_SEARCH_OPS searchOp, IntPtr filter, int flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool FindNextFileW(IntPtr h, out WIN32_FIND_DATA data);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool FindClose(IntPtr h);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern SafeFileHandle CreateFileW(
        string lpFileName, uint access, uint share, IntPtr sec,
        uint creationDisposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern unsafe bool ReadFile(SafeFileHandle h, byte* buffer, uint count, out uint read, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetFilePointerEx(SafeFileHandle h, long distance, IntPtr newPos, uint method);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern uint GetCompressedFileSizeW(string path, out uint high);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern bool GetDiskFreeSpaceW(string root, out uint sectorsPerCluster,
        out uint bytesPerSector, out uint freeClusters, out uint totalClusters);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern bool GetVolumeInformationW(string root,
        System.Text.StringBuilder? volumeName, int volNameSize,
        out uint serial, out uint maxComponent, out uint flags,
        System.Text.StringBuilder? fsName, int fsNameSize);

    /// <summary>Actual on-disk size for compressed/sparse files. Only worth calling when flagged.</summary>
    public static long CompressedSize(string path)
    {
        uint low = GetCompressedFileSizeW(path, out uint high);
        if (low == 0xFFFFFFFF && Marshal.GetLastWin32Error() != 0) return -1;
        return ((long)high << 32) | low;
    }

    public static bool IsElevated()
    {
        try
        {
            using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(id)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }
}
