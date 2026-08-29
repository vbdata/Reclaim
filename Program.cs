using System.Runtime.InteropServices;
using Reclaim.Safety;
using Reclaim.Scan;
using Reclaim.Ui;

namespace Reclaim;

internal static class Program
{
    [DllImport("kernel32.dll")] private static extern bool AttachConsole(int pid);
    [DllImport("kernel32.dll")] private static extern bool AllocConsole();

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0].StartsWith("--"))
            return Cli(args);

        ApplicationConfiguration.Initialize();

        // A disk tool that dies silently is worse than useless: write the fault somewhere
        // the user can find it and quote back.
        Application.ThreadException += (_, e) => Crash(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Crash(e.ExceptionObject as Exception);

        // "Reclaim.exe D:" opens the app and starts on that drive straight away.
        Application.Run(new MainForm(args.Length > 0 ? args[0] : null));
        return 0;
    }

    private static void Crash(Exception? ex)
    {
        if (ex is null) return;
        string path = Path.Combine(
            Path.GetDirectoryName(Environment.ProcessPath ?? ".") ?? ".", "reclaim-crash.txt");
        try
        {
            File.AppendAllText(path,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {ex.GetType().Name}: {ex.Message}{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch { path = "(could not be written)"; }

        MessageBox.Show(
            $"{ex.Message}\n\nThe scan data is still loaded, so you can keep working, but this is a bug.\n\nDetails were written to:\n{path}",
            "Reclaim hit a problem", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    // ---------------------------------------------------------------------- cli

    private static int Cli(string[] args)
    {
        // When stdout is already redirected the handle works as-is; only grab a
        // console when we are genuinely interactive.
        if (!Console.IsOutputRedirected && !AttachConsole(-1)) AllocConsole();

        string cmd = args[0].ToLowerInvariant();
        string drive = args.Length > 1 ? args[1] : "C:";
        if (!drive.EndsWith('\\')) drive += "\\";

        try
        {
            switch (cmd)
            {
                case "--scan": return CmdScan(drive);
                case "--verify": return CmdVerify(drive);
                case "--reclaim": return CmdReclaim(drive);
                default:
                    Console.WriteLine("""
                        Reclaim — disk space visualizer for Windows

                          Reclaim.exe                 open the app
                          Reclaim.exe --scan C:       list the biggest folders
                          Reclaim.exe --reclaim C:    list reclaimable space (does not delete)
                          Reclaim.exe --verify C:     cross-check the MFT engine against a directory walk
                        """);
                    return 0;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }

    /// <summary>Walks both trees side by side, following whichever child disagrees most.</summary>
    private static void DiffDir(ScanResult a, int an, ScanResult b, int bn, string path, int depth)
    {
        if (depth > 4) return;

        var bKids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (int c in b.Children(bn)) bKids[b.GetName(c)] = c;

        var rows = new List<(string name, long av, long bv, int ac, int bc)>();
        foreach (int c in a.Children(an))
        {
            string nm = a.GetName(c);
            bKids.TryGetValue(nm, out int bc);
            long bv = bc > 0 ? b.Nodes[bc].Subtree : 0;
            long av = a.Nodes[c].Subtree;
            if (Math.Abs(av - bv) > 64L * 1024 * 1024) rows.Add((nm, av, bv, c, bc));
        }
        if (rows.Count == 0) return;

        rows.Sort((x, y) => Math.Abs(y.av - y.bv).CompareTo(Math.Abs(x.av - x.bv)));
        foreach (var row in rows.Take(depth == 0 ? 4 : 3))
        {
            string full = path + "\\" + row.name;
            string kind = a.IsDir(row.ac) ? "" : "  [file]";
            Console.WriteLine($"  {new string(' ', depth * 2)}{ScanResult.Bytes(row.av),10} {ScanResult.Bytes(row.bv),10} {ScanResult.Bytes(row.av - row.bv),10}   {full}{kind}");
            if (a.IsDir(row.ac) && row.bc > 0) DiffDir(a, row.ac, b, row.bc, full, depth + 1);
        }
    }

    private static ScanResult Pick(string drive)
    {
        if (MftScanner.CanScan(drive, out string why))
        {
            Console.WriteLine($"engine: NTFS $MFT");
            return MftScanner.Scan(drive, null, CancellationToken.None);
        }
        Console.WriteLine($"engine: directory walk ({why})");
        return WalkScanner.Scan(drive, null, CancellationToken.None);
    }

    private static int CmdScan(string drive)
    {
        var r = Pick(drive);
        Console.WriteLine($"{r.FileCount:N0} files, {r.DirCount:N0} folders in {r.Elapsed.TotalSeconds:0.00}s");
        Console.WriteLine(Reconciler.Build(r).Line);
        Console.WriteLine();

        foreach (int c in r.ChildrenBySize(r.Root, 40))
            Console.WriteLine($"{ScanResult.Bytes(r.Nodes[c].Subtree),12}   {r.GetPath(c)}");
        return 0;
    }

    private static int CmdReclaim(string drive)
    {
        var r = Pick(drive);
        var cats = Reclaimer.Find(r);
        long total = cats.Where(c => c.Handoff is null).Sum(c => c.Bytes);

        Console.WriteLine($"\nreclaimable: {ScanResult.Bytes(total)}\n");
        foreach (var c in cats)
        {
            string mark = c.Handoff is null ? " " : "!";
            Console.WriteLine($"{mark} {ScanResult.Bytes(c.Bytes),12}   {c.Title}");
            Console.WriteLine($"                 {c.Reason}");
            foreach (var i in c.Items.Take(5))
                Console.WriteLine($"                 - {i.Path}");
            if (c.Items.Count > 5) Console.WriteLine($"                 … {c.Items.Count - 5} more");
            Console.WriteLine();
        }
        Console.WriteLine("Nothing was deleted. Use the app to act on any of this.");
        return 0;
    }

    /// <summary>
    /// The project's strongest correctness test: two independent engines over the same
    /// volume must agree. Any MFT parsing bug shows up here with a size attached to it.
    /// </summary>
    private static int CmdVerify(string drive)
    {
        if (!MftScanner.CanScan(drive, out string why))
        {
            Console.Error.WriteLine($"cannot run the MFT engine here: {why}");
            return 2;
        }

        Console.WriteLine("engine A: NTFS $MFT");
        var a = MftScanner.Scan(drive, null, CancellationToken.None);
        Console.WriteLine($"  {a.FileCount:N0} files, {a.DirCount:N0} folders, {ScanResult.Bytes(a.ScannedBytes)} in {a.Elapsed.TotalSeconds:0.00}s");
        Console.WriteLine($"  {a.Diagnostics}");

        Console.WriteLine("engine B: directory walk");
        var b = WalkScanner.Scan(drive, null, CancellationToken.None);
        Console.WriteLine($"  {b.FileCount:N0} files, {b.DirCount:N0} folders, {ScanResult.Bytes(b.ScannedBytes)} in {b.Elapsed.TotalSeconds:0.00}s");

        // The two engines are not supposed to produce the same number. A directory walk
        // sees every hard link as a separate file and counts the same clusters once per
        // link; the MFT sees one record and counts them once. Adding the double-count back
        // is what makes the comparison meaningful — and it is also the proof that the
        // hard-link handling is right.
        long adjusted = a.ScannedBytes + a.HardLinkExtra;
        long diff = adjusted - b.ScannedBytes;
        double pct = b.ScannedBytes > 0 ? Math.Abs(diff) * 100.0 / b.ScannedBytes : 0;

        Console.WriteLine();
        Console.WriteLine($"speedup       {b.Elapsed.TotalSeconds / Math.Max(0.001, a.Elapsed.TotalSeconds):0.0}x");
        Console.WriteLine($"hard links    {a.HardLinkFiles:N0} files, {ScanResult.Bytes(a.HardLinkExtra)} a walk counts twice or more");
        Console.WriteLine($"mft + links   {ScanResult.Bytes(adjusted)}   vs walk {ScanResult.Bytes(b.ScannedBytes)}");
        Console.WriteLine($"size delta    {ScanResult.Bytes(diff)} ({pct:0.00}%)");
        Console.WriteLine($"file delta    {a.FileCount - b.FileCount:N0}");

        // Where do they disagree? Descending into the worst offender turns "the totals
        // are wrong" into "this file is wrong", which is the difference between a guess
        // and a fix.
        Console.WriteLine("\nlargest disagreements (mft vs walk):");
        DiffDir(a, a.Root, b, b.Root, "", 0);

        // The walker cannot see files it has no permission to open, so a small positive
        // delta in favour of the MFT engine is expected and correct.
        bool ok = pct < 2.0;
        Console.WriteLine(ok ? "\nPASS — engines agree within tolerance." : "\nFAIL — engines disagree.");
        return ok ? 0 : 1;
    }
}
