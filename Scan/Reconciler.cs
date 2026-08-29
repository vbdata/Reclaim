namespace Reclaim.Scan;

/// <summary>
/// Files almost never add up to "used". The difference is shadow copies, the pagefile,
/// hibernation and filesystem metadata. Showing that arithmetic — rather than quietly
/// presenting a total that disagrees with Explorer — is what makes the numbers credible.
/// </summary>
public static class Reconciler
{
    public sealed record Report(long Used, long Scanned, long Unaccounted, string Line, List<(string What, long Bytes)> Parts);

    public static Report Build(ScanResult r)
    {
        var parts = new List<(string, long)>();
        long scanned = r.ScannedBytes;
        long used = r.VolumeUsed;

        if (r.Root >= 0)
        {
            foreach (int c in r.Children(r.Root))
            {
                string n = r.GetName(c).ToLowerInvariant();
                if (n is "pagefile.sys" or "hiberfil.sys" or "swapfile.sys")
                    parts.Add((n, r.Nodes[c].Alloc));
            }
        }

        long cloud = 0;
        long metadata = 0;
        for (int i = 0; i < r.Nodes.Length; i++)
        {
            ref var n = ref r.Nodes[i];
            if ((n.Flags & NF.Used) == 0) continue;
            if ((n.Flags & NF.Cloud) != 0) cloud += n.Size;
            if ((n.Flags & NF.System) != 0) metadata += n.Alloc;
        }
        if (metadata > 0) parts.Add(("filesystem metadata", metadata));

        long unaccounted = used - scanned;

        string line;
        if (used <= 0)
        {
            line = $"Scanned {ScanResult.Bytes(scanned)} in {r.Elapsed.TotalSeconds:0.0}s using {r.Engine}.";
        }
        else if (Math.Abs(unaccounted) < used / 100)
        {
            line = $"Scanned {ScanResult.Bytes(scanned)} of {ScanResult.Bytes(used)} used — everything on this volume is accounted for.";
        }
        else if (unaccounted > 0)
        {
            // Everything in `parts` is already inside `scanned` — it is context for the
            // user, not an explanation of the gap. Saying otherwise would be arithmetic
            // that does not add up, which is exactly what this line exists to avoid.
            var named = parts.Where(p => p.Item2 > 0).ToList();
            string detail = named.Count > 0
                ? " Included in that scan: " + string.Join(", ", named.Select(p => $"{ScanResult.Bytes(p.Item2)} {p.Item1}")) + "."
                : "";
            line = $"Scanned {ScanResult.Bytes(scanned)} of {ScanResult.Bytes(used)} used. " +
                   $"{ScanResult.Bytes(unaccounted)} sits outside any file the scan can see — shadow copies, " +
                   $"restore points and filesystem overhead.{detail}";
        }
        else
        {
            line = $"Scanned {ScanResult.Bytes(scanned)} against {ScanResult.Bytes(used)} used. " +
                   "The excess is normal on volumes with hard links or deduplication.";
        }

        if (cloud > 0)
            line += $" {ScanResult.Bytes(cloud)} shown as cloud-only files takes no space on this disk.";

        return new Report(used, scanned, unaccounted, line, parts);
    }
}
