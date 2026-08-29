using Reclaim.Scan;

namespace Reclaim.Safety;

public enum Tier
{
    /// <summary>Regenerable. Nothing here was authored by a human.</summary>
    Safe,
    /// <summary>Real user data, or unrecognised. Never auto-selected.</summary>
    Review,
    /// <summary>Deleting this breaks something. Blocked in the UI.</summary>
    Protected,
}

/// <summary>What the classifier decided, and why — the "why" is shown to the user verbatim.</summary>
public readonly record struct Verdict(Tier Tier, string Reason, Handoff? Handoff = null);

/// <summary>
/// Some of the biggest space consumers must never be removed with a file operation.
/// Instead of deleting, we detect them and launch the correct official mechanism.
/// </summary>
public sealed record Handoff(string Label, string Explain, string Command, string Args, bool NeedsAdmin = false);

/// <summary>
/// Path + attributes -> (tier, reason, action). A table, not an algorithm: adding a rule
/// is a one-line change and every rule is independently testable.
///
/// Precedence is absolute: Protected wins, then Handoff, then Safe, then Review.
/// Every Safe rule must be anchored or guarded — a Safe rule that can fire inside
/// C:\Windows\System32 is a product-ending bug.
/// </summary>
public static class Classifier
{
    private static readonly string Win     = Env("windir", @"C:\Windows");
    private static readonly string Local   = Env("LOCALAPPDATA");
    private static readonly string Roaming = Env("APPDATA");
    private static readonly string Profile = Env("USERPROFILE");
    private static readonly string PData   = Env("ProgramData", @"C:\ProgramData");
    private static readonly string PFiles  = Env("ProgramFiles", @"C:\Program Files");
    private static readonly string PFiles86 = Env("ProgramFiles(x86)", @"C:\Program Files (x86)");
    private static readonly string Users   = @"c:\users";

    private static string Env(string v, string fallback = "")
    {
        var s = Environment.GetEnvironmentVariable(v);
        return (string.IsNullOrEmpty(s) ? fallback : s).ToLowerInvariant().TrimEnd('\\');
    }

    // ---------------------------------------------------------------- handoffs

    public static readonly Handoff DismCleanup = new(
        "Run component cleanup",
        "WinSxS looks enormous because most of it is hard links shared with System32 — its real cost is a fraction of what it appears to be. Deleting files here makes Windows unbootable. DISM removes only the superseded components.",
        "dism.exe", "/Online /Cleanup-Image /StartComponentCleanup", NeedsAdmin: true);

    public static readonly Handoff StorageSense = new(
        "Open Storage settings",
        "A previous Windows installation, kept so you can roll back. Removing it through Storage settings handles the permissions correctly; deleting the folder by hand usually fails half-way and leaves it unusable.",
        "ms-settings:storagesense", "");

    public static readonly Handoff HibernateOff = new(
        "Disable hibernation",
        "hiberfil.sys is locked by the kernel and sized at roughly 40% of your RAM. It cannot be deleted as a file — turning hibernation off removes it. You will lose Fast Startup and hibernate.",
        "powercfg.exe", "/hibernate off", NeedsAdmin: true);

    public static readonly Handoff PagefileSettings = new(
        "Open virtual memory settings",
        "The pagefile is in constant use by the kernel and cannot be deleted as a file. Resize it from System Properties if you need the space.",
        "SystemPropertiesAdvanced.exe", "");

    public static readonly Handoff SystemProtection = new(
        "Open System Protection",
        "Restore points and shadow copies live in System Volume Information. Reduce the space they are allowed rather than deleting anything directly.",
        "SystemPropertiesProtection.exe", "");

    public static readonly Handoff DockerPrune = new(
        "Reclaim Docker space",
        "This is a WSL virtual disk. Deleting it destroys every image, container and volume inside. `docker system prune` frees the unused space and the disk shrinks.",
        "cmd.exe", "/k docker system prune -a");

    public static readonly Handoff InstalledApps = new(
        "Open Installed apps",
        "Uninstall through Windows so registry entries, services and shortcuts are removed too. Deleting a program folder leaves the app half-installed and un-repairable.",
        "ms-settings:appsfeatures", "");

    // --------------------------------------------------------------- classify

    public static Verdict Classify(ScanResult r, int idx, string path)
    {
        string p = path.ToLowerInvariant().TrimEnd('\\');
        string name = r.GetName(idx).ToLowerInvariant();
        ref var node = ref r.Nodes[idx];
        bool isDir = (node.Flags & NF.Dir) != 0;

        // ---- 1. PROTECTED — checked first, always wins ----------------------

        if ((node.Flags & NF.Cloud) != 0)
            return new(Tier.Protected,
                "Cloud placeholder. The bytes live in OneDrive, not on this disk — deleting it deletes the cloud copy too. Freeing it locally is done with \"Free up space\" in Explorer.");

        if ((node.Flags & NF.System) != 0)
            return new(Tier.Protected, "NTFS filesystem metadata. Not a file you can remove.");

        if (name is "pagefile.sys" or "swapfile.sys")
            return new(Tier.Protected, "Kernel virtual memory. Locked, and required.", PagefileSettings);

        if (name == "hiberfil.sys")
            return new(Tier.Protected, "Hibernation image. Locked by the kernel — must be removed by disabling hibernation.", HibernateOff);

        if (Under(p, Win + @"\winsxs"))
            return new(Tier.Protected,
                "The component store. Mostly hard links shared with System32, so it is far smaller than it looks. Deleting files here breaks Windows Update and can prevent boot.", DismCleanup);

        if (Under(p, Win + @"\installer"))
            return new(Tier.Protected,
                "Cached installer packages. The classic trap: deleting these frees gigabytes and silently breaks every future uninstall, repair and update.");

        if (Under(p, Win + @"\system32") || Under(p, Win + @"\syswow64") || Under(p, Win + @"\boot")
            || Under(p, Win + @"\servicing") || Under(p, Win + @"\fonts"))
            return new(Tier.Protected, "Core operating system. Removing anything here breaks Windows.");

        if (Under(p, PFiles) || Under(p, PFiles86))
            return new(Tier.Protected,
                "Installed program files. Deleting these orphans registry entries and leaves the app un-uninstallable.", InstalledApps);

        if (Contains(p, @"\system volume information") || Contains(p, @"\$extend")
            || Under(p, @"c:\recovery") || Contains(p, @"\efi") && Depth(p) <= 2)
            return new(Tier.Protected, "Restore points, boot and recovery data.", SystemProtection);

        if (Contains(p, @"\.git\objects") || Contains(p, @"\.git\refs"))
            return new(Tier.Protected, "Git object database — this is your version history, and it is not recoverable from a build.");

        if (Under(p, Roaming) && !IsKnownRoamingCache(p))
            return new(Tier.Protected,
                "Roaming application data: settings, profiles, licences and saves. Small, and expensive to lose.");

        // ---- 2. HANDOFF cases that are not deletions ------------------------

        if (name == "windows.old" || Under(p, @"c:\windows.old"))
            return new(Tier.Review, "Your previous Windows installation, kept for rollback. Remove it through Storage settings, not by hand.", StorageSense);

        if (name.EndsWith(".vhdx") && (Contains(p, @"\docker") || Contains(p, @"\wsl") || Contains(p, "dockerdesktop")))
            return new(Tier.Review, "A WSL/Docker virtual disk. Deleting it destroys every image and volume inside.", DockerPrune);

        // ---- 3. SAFE — regenerable, every rule anchored or guarded ----------

        if (Under(p, @"c:\$recycle.bin") || Contains(p, @"\$recycle.bin"))
            return new(Tier.Safe, "The Recycle Bin. You already deleted these once.");

        if (Under(p, Win + @"\temp") || Under(p, Env("TEMP")) || Under(p, Local + @"\temp"))
            return new(Tier.Safe, "Temporary files. Scratch space that the system and applications recreate on demand.");

        if (Under(p, Win + @"\softwaredistribution\download"))
            return new(Tier.Safe, "Windows Update payloads that have already been applied. Windows re-downloads anything it still needs.");

        if (Under(p, Win + @"\prefetch"))
            return new(Tier.Safe, "Launch-time optimisation data. Rebuilds itself within a few days of normal use.");

        if (Under(p, Win + @"\minidump") || Under(p, Win + @"\livekernelreports")
            || Under(p, Local + @"\crashdumps") || Contains(p, @"\microsoft\windows\wer"))
            return new(Tier.Safe, "Crash dumps and error reports for faults that have already happened.");

        // Build output is only regenerable inside a *working copy*. The same folder names
        // inside an installed application are that application's shipped code — no
        // `npm install` will bring them back, and removing them breaks the app.
        bool shipped = InsideInstalledApp(p);

        if (isDir && name == "node_modules")
        {
            if (shipped)
                return new(Tier.Review,
                    "Dependencies shipped inside an installed application, not a project you can rebuild. Removing this breaks the app — uninstall it instead if you want the space.");
            if (SiblingName(r, idx, "package-lock.json", "yarn.lock", "pnpm-lock.yaml", "npm-shrinkwrap.json", ".git"))
                return new(Tier.Safe, "Node dependencies in a working copy with a lockfile. `npm install` restores this exactly.");
            return new(Tier.Review,
                "Node dependencies, but with no lockfile or repository beside them — a reinstall may not reproduce the same tree.");
        }

        if (isDir && name is "__pycache__" or ".pytest_cache" or ".mypy_cache" or ".ruff_cache")
            return new(Tier.Safe, "Python tooling cache. Regenerated automatically on the next run.");

        if (isDir && (name is "bin" or "obj") && !shipped && SiblingExt(r, idx, ".csproj", ".sln", ".vbproj", ".fsproj"))
            return new(Tier.Safe, "Build output next to a .NET project file. Restored by rebuilding.");

        if (isDir && name == "target" && !shipped && SiblingName(r, idx, "cargo.toml"))
            return new(Tier.Safe, "Cargo build output. Restored by `cargo build`.");

        if (isDir && (name is "build" or "dist" or "out") && !shipped
            && SiblingName(r, idx, ".git")
            && SiblingName(r, idx, "package.json", "cmakelists.txt", "pyproject.toml", "setup.py", "makefile"))
            return new(Tier.Safe, "Build output in a tracked working copy. Restored by rebuilding.");

        if (isDir && (name is "derivedatacache" or "deriveddatacache" or "intermediate") && SiblingExt(r, idx, ".uproject"))
            return new(Tier.Safe, "Unreal derived data. Large, slow to rebuild, but entirely regenerable.");

        if (isDir && name == "library" && !shipped && SiblingName(r, idx, "assets", "projectsettings"))
            return new(Tier.Safe, "Unity's import cache. Regenerated when the project is next opened.");

        if (IsPackageCache(p, out string? which))
            return new(Tier.Safe, $"{which} package cache. Everything here is re-downloadable.");

        if (isDir && (name is "cache" or "cache_data" or "code cache" or "gpucache" or "shadercache" or "cachestorage")
            && Under(p, Local))
            return new(Tier.Safe, "Application cache. Refetched or rebuilt on demand.");

        if (Under(p, Local) && Contains(p, @"\packages\") && (Contains(p, @"\localcache\") || name == "localcache"))
            return new(Tier.Safe, "Store app cache, explicitly designated as disposable by the app itself.");

        if (name.StartsWith("thumbcache_") || name.StartsWith("iconcache_"))
            return new(Tier.Safe, "Thumbnail and icon cache. Explorer rebuilds it.");

        if (Under(p, Local + @"\microsoft\windows\inetcache") || Under(p, Local + @"\microsoft\windows\explorer"))
            return new(Tier.Safe, "Windows shell and browser cache.");

        // ---- 4. REVIEW — yours, with useful context ------------------------

        if (Under(p, Profile + @"\downloads"))
        {
            var age = Age(node.Modified);
            string when = age > 365 ? $"over a year old" : age > 90 ? $"{age} days old" : "recent";
            return new(Tier.Review, $"Downloads, {when}. Yours to judge — nothing here is regenerated automatically.");
        }

        if (!isDir && IsInstaller(name))
            return new(Tier.Review, "An installer you have most likely already run. Safe to remove if the program is installed.");

        if (!isDir && (name.EndsWith(".vhdx") || name.EndsWith(".vhd") || name.EndsWith(".vmdk") || name.EndsWith(".vdi")))
            return new(Tier.Review, "A virtual machine disk. It may be attached to a running VM — shut the VM down first.");

        if (Contains(p, @"\steamapps\common") || Contains(p, @"\epic games\"))
            return new(Tier.Review, "An installed game. Uninstall it from its launcher so the library stays consistent.", InstalledApps);

        if (!isDir && name.EndsWith(".ost"))
            return new(Tier.Review, "An Outlook offline cache. Regenerable, but it must be rebuilt from Outlook, not deleted underneath it.");

        if ((node.Flags & NF.HardLink) != 0)
            return new(Tier.Review, "This file has more than one directory entry. Deleting this one frees nothing until the last link goes.");

        if ((node.Flags & NF.Reparse) != 0)
            return new(Tier.Review, "A junction or symlink. It points somewhere else — its contents are counted where they actually live.");

        if (Under(p, Users) || Under(p, Profile))
            return new(Tier.Review, "Your own data. Not recognised as regenerable, so check before removing.");

        return new(Tier.Review, "Not recognised. Inspect the contents before removing anything.");
    }

    // ---------------------------------------------------------------- helpers

    private static bool Under(string path, string root)
        => root.Length > 0 && (path.Equals(root, StringComparison.Ordinal)
                               || path.StartsWith(root + "\\", StringComparison.Ordinal));

    private static bool Contains(string path, string fragment)
        => path.Contains(fragment, StringComparison.Ordinal);

    private static int Depth(string path) => path.Count(c => c == '\\');

    private static int Age(long fileTime)
    {
        try
        {
            if (fileTime <= 0) return 0;
            return (int)(DateTime.Now - DateTime.FromFileTime(fileTime)).TotalDays;
        }
        catch { return 0; }
    }

    private static bool IsInstaller(string name)
        => name.EndsWith(".msi") || name.EndsWith(".iso")
           || (name.EndsWith(".exe") && (name.Contains("setup") || name.Contains("install")));

    private static bool IsKnownRoamingCache(string p)
        => Contains(p, @"\cache") || Contains(p, @"\logs") || Contains(p, @"\crashpad");

    private static bool IsPackageCache(string p, out string? which)
    {
        (string frag, string label)[] caches =
        {
            (@"\.nuget\packages",        "NuGet"),
            (@"\.m2\repository",         "Maven"),
            (@"\.gradle\caches",         "Gradle"),
            (@"\.cargo\registry",        "Cargo"),
            (@"\.cargo\git",             "Cargo"),
            (@"\pip\cache",              "pip"),
            (@"\npm-cache",              "npm"),
            (@"\yarn\cache",             "Yarn"),
            (@"\pnpm-store",             "pnpm"),
            (@"\.nuget\v3-cache",        "NuGet"),
            (@"\go\pkg\mod\cache",       "Go module"),
            (@"\.docker\buildx",         "Docker build"),
            (@"\.vscode\extensions\.obsolete", "VS Code"),
        };
        foreach (var (frag, label) in caches)
            if (Contains(p, frag)) { which = label; return true; }
        which = null;
        return false;
    }

    /// <summary>
    /// Directories that hold *installed* applications. Build-output rules must never fire
    /// inside one: the folder names look identical, but the contents are the shipped
    /// program rather than something a rebuild can reproduce.
    /// </summary>
    private static readonly string[] AppRoots =
    {
        @"\.vscode\extensions\", @"\.vscode-insiders\extensions\", @"\.cursor\extensions\",
        @"\.vscode-server\", @"\appdata\local\programs\", @"\appdata\local\openai\",
        @"\appdata\local\jetbrains\", @"\appdata\local\discord\", @"\appdata\local\slack\",
        @"\resources\app\", @"\resources\app.asar", @"\.cache\codex-runtimes\",
        @"\appdata\roaming\", @"\program files\", @"\program files (x86)\",
    };

    private static bool InsideInstalledApp(string p)
    {
        foreach (var m in AppRoots)
            if (p.Contains(m, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>True when a sibling file or folder has one of these exact names.</summary>
    private static bool SiblingName(ScanResult r, int idx, params string[] names)
        => AnySibling(r, idx, n =>
        {
            foreach (var m in names) if (n.Equals(m, StringComparison.Ordinal)) return true;
            return false;
        });

    /// <summary>True when a sibling file carries one of these extensions.</summary>
    private static bool SiblingExt(ScanResult r, int idx, params string[] exts)
        => AnySibling(r, idx, n =>
        {
            foreach (var m in exts) if (n.EndsWith(m, StringComparison.Ordinal)) return true;
            return false;
        });

    private static bool AnySibling(ScanResult r, int idx, Func<string, bool> match)
    {
        int parent = r.Nodes[idx].Parent;
        if (parent < 0) return false;

        int seen = 0;
        foreach (int c in r.Children(parent))
        {
            if (++seen > 4000) break;              // pathological directory: give up safely
            if (match(r.GetName(c).ToLowerInvariant())) return true;
        }
        return false;
    }
}
