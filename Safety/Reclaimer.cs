using Reclaim.Scan;

namespace Reclaim.Safety;

public sealed class ReclaimItem
{
    public required string Path { get; init; }
    public required int Node { get; init; }
    public required long Bytes { get; init; }
}

public sealed class ReclaimCategory
{
    public required string Title { get; set; }
    public required string Reason { get; init; }
    public Handoff? Handoff { get; init; }
    public List<ReclaimItem> Items { get; } = new();
    public long Bytes => Items.Sum(i => i.Bytes);
    public bool Checked { get; set; }
}

/// <summary>
/// Walks the tree looking for reclaimable space and groups it by reason, so the user sees
/// "Node dependencies — 18.4 GB across 37 folders" instead of 37 unexplained rows.
///
/// Pruning keeps this cheap: only directories above a size floor are classified, and a
/// directory that matches is never descended into.
/// </summary>
public static class Reclaimer
{
    public const long Floor = 8L * 1024 * 1024;   // ignore anything under 8 MB
    private const int MaxDepth = 14;

    public static List<ReclaimCategory> Find(ScanResult r, CancellationToken ct = default)
    {
        var byReason = new Dictionary<string, ReclaimCategory>(StringComparer.Ordinal);
        if (r.Root < 0) return new();

        Walk(r, r.Root, r.VolumeRoot.TrimEnd('\\'), 0, byReason, ct);

        var list = byReason.Values.Where(c => c.Bytes >= Floor).ToList();
        foreach (var c in list)
        {
            c.Items.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
            c.Title = TitleFor(c);
            c.Checked = c.Handoff is null;   // handoffs are never pre-selected
        }
        list.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
        return list;
    }

    private static void Walk(ScanResult r, int idx, string path, int depth,
        Dictionary<string, ReclaimCategory> acc, CancellationToken ct)
    {
        if (depth > MaxDepth || ct.IsCancellationRequested) return;

        foreach (int c in r.Children(idx))
        {
            ref var node = ref r.Nodes[c];
            if (node.Subtree < Floor) continue;
            if ((node.Flags & NF.Reparse) != 0) continue;

            string childPath = path + "\\" + r.GetName(c);
            var v = Classifier.Classify(r, c, childPath);

            if (v.Tier == Tier.Protected)
            {
                // Still surface the handoff (WinSxS, hiberfil, pagefile) — just never as a delete.
                if (v.Handoff is not null) Add(acc, v, childPath, c, node.Subtree);
                continue;
            }

            if (v.Tier == Tier.Safe || v.Handoff is not null)
            {
                Add(acc, v, childPath, c, node.Subtree);
                continue;   // matched: do not descend, the whole subtree is the unit
            }

            if ((node.Flags & NF.Dir) != 0)
                Walk(r, c, childPath, depth + 1, acc, ct);
        }
    }

    private static void Add(Dictionary<string, ReclaimCategory> acc, Verdict v,
        string path, int node, long bytes)
    {
        if (!acc.TryGetValue(v.Reason, out var cat))
            acc[v.Reason] = cat = new ReclaimCategory { Title = "", Reason = v.Reason, Handoff = v.Handoff };
        cat.Items.Add(new ReclaimItem { Path = path, Node = node, Bytes = bytes });
    }

    /// <summary>Names the group after what is actually in it, plus how many places it was found.</summary>
    private static string TitleFor(ReclaimCategory c)
    {
        var names = c.Items
            .Select(i => i.Path[(i.Path.LastIndexOf('\\') + 1)..])
            .GroupBy(n => n, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ToList();

        string common = names.Count > 0 ? names[0].Key : "Items";
        return c.Items.Count == 1
            ? common
            : $"{common} + {c.Items.Count - 1} more location{(c.Items.Count == 2 ? "" : "s")}";
    }
}
