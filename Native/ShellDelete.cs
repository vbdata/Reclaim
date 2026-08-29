using System.Runtime.InteropServices;

namespace Reclaim.Native;

/// <summary>
/// Deletion goes through the shell so it lands in the Recycle Bin, shows a real progress
/// dialog, and handles locked files the way Explorer does. Never a File.Delete loop.
/// </summary>
public static class ShellDelete
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 8)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_NOCONFIRMMKDIR = 0x0200;
    private const ushort FOF_WANTNUKEWARNING = 0x4000;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCT op);

    public sealed record Outcome(bool Ok, bool Aborted, int Code, string Message);

    /// <param name="recycle">false performs a permanent delete — always an explicit user choice.</param>
    public static Outcome Delete(IntPtr owner, IEnumerable<string> paths, bool recycle)
    {
        var list = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 0) return new(true, false, 0, "Nothing to delete.");

        // SHFileOperation takes a double-null-terminated list of paths.
        string from = string.Join('\0', list) + "\0\0";

        ushort flags = FOF_NOCONFIRMATION | FOF_NOCONFIRMMKDIR;
        if (recycle) flags |= FOF_ALLOWUNDO;
        else flags |= FOF_WANTNUKEWARNING;

        var op = new SHFILEOPSTRUCT
        {
            hwnd = owner,
            wFunc = FO_DELETE,
            pFrom = from,
            pTo = null,
            fFlags = flags,
            lpszProgressTitle = "Reclaim",
        };

        int rc = SHFileOperationW(ref op);
        if (op.fAnyOperationsAborted) return new(false, true, rc, "Cancelled — nothing further was removed.");
        if (rc != 0) return new(false, false, rc, Explain(rc));
        return new(true, false, 0, recycle ? "Moved to the Recycle Bin." : "Deleted permanently.");
    }

    private static string Explain(int code) => code switch
    {
        0x78  => "Access denied. Some of these files need administrator rights.",
        0x7C  => "A path was invalid.",
        0x80  => "Some files could not be removed because another program has them open.",
        0x402 => "An unknown error occurred; part of the selection may remain.",
        0x10000 => "The operation could not be started.",
        _ => $"The shell reported error 0x{code:X}. Some files may remain.",
    };
}
