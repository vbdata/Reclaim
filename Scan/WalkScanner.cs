using System.Collections.Concurrent;
using System.Diagnostics;
using Reclaim.Native;

namespace Reclaim.Scan;

/// <summary>
/// Engine B — the fallback. Works on any filesystem, for any user, with no elevation.
/// Slower than the MFT reader but complete, and it is the reference the MFT engine is
/// validated against.
/// </summary>
public static class WalkScanner
{
    public static ScanResult Scan(string volumeRoot, Action<string>? progress, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var result = new ScanResult { VolumeRoot = volumeRoot, Engine = "Directory walk" };
        VolumeInfo.Fill(result);

        var nodes = new List<Node>(1 << 16);
        var pool = new NamePool();
        var gate = new object();
        int cluster = result.ClusterSize;

        // root
        nodes.Add(new Node
        {
            Parent = -1,
            NameOffset = pool.Add(volumeRoot.AsSpan()),
            NameLength = (ushort)volumeRoot.Length,
            Flags = NF.Used | NF.Dir,
            Attributes = Win32.FILE_ATTRIBUTE_DIRECTORY,
        });
        result.Root = 0;

        var stack = new ConcurrentStack<(int idx, string path)>();
        stack.Push((0, volumeRoot));
        int pending = 1;
        long files = 0, dirs = 0, seen = 0;

        int workerCount = Math.Max(2, Math.Min(Environment.ProcessorCount, 16));
        var workers = new Task[workerCount];

        for (int w = 0; w < workerCount; w++)
        {
            workers[w] = Task.Run(() =>
            {
                var batch = new List<(Node node, string name, string full, bool isDir)>(256);
                while (true)
                {
                    if (ct.IsCancellationRequested) return;
                    if (!stack.TryPop(out var item))
                    {
                        if (Volatile.Read(ref pending) <= 0) return;
                        Thread.SpinWait(200);
                        continue;
                    }

                    batch.Clear();
                    try { Enumerate(item.path, cluster, batch); }
                    catch { /* access denied, device not ready — skip the subtree */ }

                    if (batch.Count > 0)
                    {
                        int firstIndex;
                        lock (gate)
                        {
                            firstIndex = nodes.Count;
                            foreach (var e in batch)
                            {
                                var n = e.node;
                                n.Parent = item.idx;
                                n.NameOffset = pool.Add(e.name.AsSpan());
                                n.NameLength = (ushort)e.name.Length;
                                nodes.Add(n);
                            }
                        }

                        int localDirs = 0;
                        for (int i = 0; i < batch.Count; i++)
                        {
                            if (!batch[i].isDir) continue;
                            localDirs++;
                            Interlocked.Increment(ref pending);
                            stack.Push((firstIndex + i, batch[i].full));
                        }

                        Interlocked.Add(ref dirs, localDirs);
                        Interlocked.Add(ref files, batch.Count - localDirs);
                        long total = Interlocked.Add(ref seen, batch.Count);
                        if (progress != null && (total & 0xFFFF) == 0)
                            progress($"{total:N0} items…");
                    }

                    Interlocked.Decrement(ref pending);
                }
            }, ct);
        }

        Task.WaitAll(workers, ct);
        ct.ThrowIfCancellationRequested();

        result.Nodes = nodes.ToArray();
        result.Pool = pool.Buffer;
        result.FileCount = files;
        result.DirCount = dirs;
        result.BuildChildren();
        result.RollUp();
        result.Elapsed = sw.Elapsed;
        return result;
    }

    private static void Enumerate(string dir, int cluster,
        List<(Node node, string name, string full, bool isDir)> outp)
    {
        string search = Long(dir) + (dir.EndsWith('\\') ? "*" : "\\*");
        IntPtr h = Win32.FindFirstFileExW(search, Win32.FINDEX_INFO_LEVELS.Basic, out var fd,
            Win32.FINDEX_SEARCH_OPS.NameMatch, IntPtr.Zero, Win32.FIND_FIRST_EX_LARGE_FETCH);
        if (h == IntPtr.Zero || h == new IntPtr(-1)) return;

        try
        {
            do
            {
                string name = fd.cFileName;
                if (name.Length == 0 || name == "." || name == "..") continue;

                uint attr = fd.dwFileAttributes;
                bool isDir = (attr & Win32.FILE_ATTRIBUTE_DIRECTORY) != 0;
                bool reparse = (attr & Win32.FILE_ATTRIBUTE_REPARSE) != 0;
                // RECALL_ON_OPEN shares its bit with FILE_ATTRIBUTE_EA, so it is not used
                // as a cloud marker - see Win32.FILE_ATTRIBUTE_EA.
                bool cloud = (attr & Win32.FILE_ATTRIBUTE_RECALL_DATA) != 0
                             || ((attr & Win32.FILE_ATTRIBUTE_OFFLINE) != 0 && !isDir);

                string full = dir.EndsWith('\\') ? dir + name : dir + "\\" + name;

                var flags = NF.Used;
                if (isDir) flags |= NF.Dir;
                if (reparse) flags |= NF.Reparse;
                if (cloud) flags |= NF.Cloud;
                if ((attr & Win32.FILE_ATTRIBUTE_COMPRESSED) != 0) flags |= NF.Compressed;
                if ((attr & Win32.FILE_ATTRIBUTE_SPARSE_FILE) != 0) flags |= NF.Sparse;

                long size = isDir ? 0 : fd.Size;
                long alloc;

                if (isDir || cloud)
                {
                    // A dehydrated cloud file claims its full size but occupies nothing.
                    alloc = 0;
                }
                else if (reparse)
                {
                    // A junction, symlink or cloud stub. Its bytes live somewhere else and
                    // are counted there, so counting them here would double up.
                    alloc = 0;
                }
                else if ((attr & (Win32.FILE_ATTRIBUTE_COMPRESSED | Win32.FILE_ATTRIBUTE_SPARSE_FILE)) != 0)
                {
                    long c = Win32.CompressedSize(Long(full));
                    alloc = c >= 0 ? c : RoundUp(size, cluster);
                }
                else
                {
                    alloc = RoundUp(size, cluster);
                }

                outp.Add((new Node
                {
                    Size = size,
                    Alloc = alloc,
                    Modified = fd.ftLastWriteTime,
                    Flags = flags,
                    Attributes = attr,
                }, name, full, isDir && !reparse));
            }
            while (Win32.FindNextFileW(h, out fd));
        }
        finally { Win32.FindClose(h); }
    }

    private static long RoundUp(long size, int cluster)
        => size <= 0 ? 0 : ((size + cluster - 1) / cluster) * cluster;

    /// <summary>Prefix so paths longer than MAX_PATH do not silently disappear from the scan.</summary>
    internal static string Long(string p)
        => p.StartsWith(@"\\?\") || p.StartsWith(@"\\") ? p : @"\\?\" + p;
}

internal static class VolumeInfo
{
    public static void Fill(ScanResult r)
    {
        string root = r.VolumeRoot.EndsWith('\\') ? r.VolumeRoot : r.VolumeRoot + "\\";
        try
        {
            var di = new DriveInfo(root);
            r.VolumeTotal = di.TotalSize;
            r.VolumeFree = di.TotalFreeSpace;
            r.FileSystem = di.DriveFormat;
            r.VolumeLabel = di.VolumeLabel;
        }
        catch { /* unformatted or not ready */ }

        if (Win32.GetDiskFreeSpaceW(root, out uint spc, out uint bps, out _, out _) && spc > 0 && bps > 0)
            r.ClusterSize = (int)(spc * bps);
    }
}
