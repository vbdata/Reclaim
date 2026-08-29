using System.Runtime.CompilerServices;

namespace Reclaim.Scan;

[Flags]
public enum NF : ushort
{
    None      = 0,
    Used      = 1 << 0,   // record/entry is live
    Dir       = 1 << 1,
    Reparse   = 1 << 2,   // junction / symlink — not recursed, not counted
    Cloud     = 1 << 3,   // OneDrive-style placeholder; bytes live in the cloud
    HardLink  = 1 << 4,   // more than one directory entry points at this data
    Compressed= 1 << 5,
    Sparse    = 1 << 6,
    System    = 1 << 7,   // filesystem metadata ($MFT, $LogFile, ...)
}

/// <summary>
/// One filesystem entry. Deliberately a flat struct in a flat array: an object model
/// with string paths costs gigabytes and destroys cache locality at 5M files.
/// </summary>
public struct Node
{
    public long Size;        // logical size — what the file claims
    public long Alloc;       // on-disk size — what deleting actually frees
    public long Subtree;     // rolled-up Alloc, filled by RollUp()
    public long SubtreeSize; // rolled-up Size
    public long Modified;    // FILETIME ticks
    public int Parent;       // index into the same array; -1 for root
    public int NameOffset;   // index into the shared char pool
    public ushort NameLength;
    public NF Flags;
    public uint Attributes;  // FILE_ATTRIBUTE_*
}

/// <summary>The output of either scan engine. Everything downstream is engine-agnostic.</summary>
public sealed class ScanResult
{
    public Node[] Nodes = Array.Empty<Node>();
    public char[] Pool = Array.Empty<char>();
    public int Root = -1;

    public string VolumeRoot = "";      // "C:\"
    public string VolumeLabel = "";
    public string FileSystem = "";
    public long VolumeTotal;
    public long VolumeFree;
    public int ClusterSize = 4096;

    public string Engine = "";
    public TimeSpan Elapsed;
    public long FileCount;
    public long DirCount;

    /// <summary>Files with more than one directory entry, and the bytes a naive
    /// directory walk would therefore count more than once.</summary>
    public long HardLinkFiles;
    public long HardLinkExtra;

    /// <summary>Parser statistics, shown by --verify.</summary>
    public string Diagnostics = "";

    // child lists, built by BuildChildren()
    private int[] _childHead = Array.Empty<int>();
    private int[] _childNext = Array.Empty<int>();

    public long VolumeUsed => VolumeTotal - VolumeFree;
    public long ScannedBytes => Root >= 0 ? Nodes[Root].Subtree : 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public string GetName(int i)
    {
        ref var n = ref Nodes[i];
        return n.NameLength == 0 ? "" : new string(Pool, n.NameOffset, n.NameLength);
    }

    public bool IsDir(int i) => (Nodes[i].Flags & NF.Dir) != 0;

    /// <summary>Full path. Only call for nodes the user can actually see — it allocates.</summary>
    public string GetPath(int i)
    {
        if (i < 0) return "";
        var parts = new List<string>(16);
        int guard = 0;
        while (i >= 0 && guard++ < 512)
        {
            if (i == Root) { parts.Add(VolumeRoot.TrimEnd('\\')); break; }
            parts.Add(GetName(i));
            i = Nodes[i].Parent;
        }
        parts.Reverse();
        return string.Join('\\', parts);
    }

    /// <summary>Builds the sibling linked lists. One pass, no allocation per node.</summary>
    public void BuildChildren()
    {
        int n = Nodes.Length;
        _childHead = new int[n];
        _childNext = new int[n];
        Array.Fill(_childHead, -1);
        Array.Fill(_childNext, -1);

        // reverse order so children come out ascending
        for (int i = n - 1; i >= 0; i--)
        {
            if ((Nodes[i].Flags & NF.Used) == 0) continue;
            int p = Nodes[i].Parent;
            if (p < 0 || p >= n || p == i) continue;
            _childNext[i] = _childHead[p];
            _childHead[p] = i;
        }
    }

    public IEnumerable<int> Children(int i)
    {
        if (_childHead.Length == 0) yield break;
        for (int c = _childHead[i]; c >= 0; c = _childNext[c])
            if ((Nodes[c].Flags & NF.Used) != 0) yield return c;   // deleted nodes drop out
    }

    public bool HasChildren(int i)
    {
        if (_childHead.Length == 0) return false;
        foreach (var _ in Children(i)) return true;
        return false;
    }

    /// <summary>Children sorted by on-disk subtree size, biggest first.</summary>
    public List<int> ChildrenBySize(int i, int limit = int.MaxValue)
    {
        var list = new List<int>();
        foreach (var c in Children(i)) list.Add(c);
        list.Sort((a, b) => Nodes[b].Subtree.CompareTo(Nodes[a].Subtree));
        if (list.Count > limit) list.RemoveRange(limit, list.Count - limit);
        return list;
    }

    /// <summary>
    /// Adds every node's own bytes to each ancestor. Average depth is ~8, so this is
    /// O(n * depth) — a few tens of millions of adds, well under a second, and four lines.
    /// </summary>
    public void RollUp()
    {
        var nodes = Nodes;
        for (int i = 0; i < nodes.Length; i++)
        {
            ref var node = ref nodes[i];
            if ((node.Flags & NF.Used) == 0) continue;

            node.Subtree += node.Alloc;
            node.SubtreeSize += node.Size;

            long a = node.Alloc, s = node.Size;
            if (a == 0 && s == 0) continue;

            int p = node.Parent, guard = 0;
            while (p >= 0 && guard++ < 512)
            {
                nodes[p].Subtree += a;
                nodes[p].SubtreeSize += s;
                p = nodes[p].Parent;
            }
        }
    }

    public static string Bytes(long b)
    {
        if (b < 0) return "-" + Bytes(-b);
        string[] u = { "B", "KB", "MB", "GB", "TB", "PB" };
        double d = b; int i = 0;
        while (d >= 1024 && i < u.Length - 1) { d /= 1024; i++; }
        return i == 0 ? $"{b} B" : d >= 100 ? $"{d:0} {u[i]}" : d >= 10 ? $"{d:0.0} {u[i]}" : $"{d:0.00} {u[i]}";
    }
}

/// <summary>Growable char pool shared by every node name in a scan.</summary>
public sealed class NamePool
{
    private char[] _buf;
    private int _len;

    public NamePool(int capacity = 1 << 20) => _buf = new char[capacity];

    public int Length => _len;

    public int Add(ReadOnlySpan<char> s)
    {
        if (_len + s.Length > _buf.Length)
        {
            int want = Math.Max(_buf.Length * 2, _len + s.Length);
            Array.Resize(ref _buf, want);
        }
        s.CopyTo(_buf.AsSpan(_len));
        int off = _len;
        _len += s.Length;
        return off;
    }

    public char[] Buffer => _buf;
}
