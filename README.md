<div align="center">
  <img src="docs/images/icon.png" width="88" alt="Reclaim">
  <h1>Reclaim</h1>
  <p><strong>See the space. Trust the delete.</strong></p>
  <p>
    A disk space visualizer for Windows 11 that answers the question other tools leave to you:
    <em>which of this is actually safe to delete?</em>
  </p>
</div>

![Reclaim showing a treemap of drive C:](docs/images/explore-treemap.png)

- Scans an NTFS volume by reading the Master File Table directly — **a million files in about
  five seconds**, without touching the filesystem API.
- Colours every folder by whether it is safe to remove, and says **why** in one plain sentence.
- Refuses to delete the things that look tempting and break Windows, and offers the correct
  official command instead.
- One portable download. No installer, no runtime prerequisite, **no third-party
  dependencies**, MIT licensed throughout.

📄 **[Website / landing page](docs/index.html)** · 🧭 **[Engineering plan](docs/plan.html)** ·
🛠 **[Developer notes](docs/PLAN.md)** · 🛡 **[Antivirus notes](docs/ANTIVIRUS.md)**

---

## Download

The builds are committed to this repository under [`dist/`](dist), so you can download one
directly — no release page, no build step:

| Build | Download | Size | Notes |
|---|---|---|---|
| Self-contained folder | [`Reclaim-1.0.0-win-x64.zip`](https://github.com/vbdata/Reclaim/raw/master/dist/Reclaim-1.0.0-win-x64.zip) | 61 MB | **Recommended.** No .NET runtime needed, nothing unpacks at startup. Extract and run `Reclaim.exe`. |
| Framework-dependent | [`Reclaim-1.0.0-win-x64-framework-dependent.exe`](https://github.com/vbdata/Reclaim/raw/master/dist/Reclaim-1.0.0-win-x64-framework-dependent.exe) | 0.4 MB | Needs the [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0). Fewest antivirus false positives. Runs as downloaded. |
| Single file | [`Reclaim-1.0.0-win-x64-single-file.zip`](https://github.com/vbdata/Reclaim/raw/master/dist/Reclaim-1.0.0-win-x64-single-file.zip) | 62 MB zipped, 154 MB extracted | One self-contained `.exe` that unpacks its native libraries on first run. Most convenient, most likely to be flagged. |

### Why the single file is distributed as a `.zip`

GitHub does not accept files larger than 100 MB in a repository, and
`Reclaim-1.0.0-win-x64-single-file.exe` is 154 MB. It is therefore shipped compressed, as
`Reclaim-1.0.0-win-x64-single-file.zip` (62 MB), which contains that one `.exe` and nothing
else. Download the zip, extract it anywhere, and run the extracted
`Reclaim-1.0.0-win-x64-single-file.exe` — it is byte-for-byte the file the build produced.

The framework-dependent build and the self-contained folder are both well under the limit and
need no such workaround.

### Verifying what you downloaded

[`dist/SHA256SUMS.txt`](dist/SHA256SUMS.txt) lists a checksum for every artifact, including
both the single-file `.zip` and the `.exe` inside it, so you can verify the download before
extracting and the extracted executable afterwards:

```powershell
Get-FileHash .\Reclaim-1.0.0-win-x64-single-file.exe -Algorithm SHA256
```

Tagged releases additionally carry a signed GitHub build-provenance attestation:

```bash
gh attestation verify Reclaim-1.0.0-win-x64-single-file.exe --repo vbdata/Reclaim
```

> **Windows may warn you.** These builds are not code signed yet, and a tool that opens raw
> disk handles and deletes files in bulk is close to worst case for heuristic scanners.
> See [docs/ANTIVIRUS.md](docs/ANTIVIRUS.md) for what is being done about it and how to verify
> what you downloaded.

## Use

Run `Reclaim.exe`, pick a drive, press **Scan**. Or start on a drive directly:

```bash
Reclaim.exe D:
```

There is also a command line, which never deletes anything:

```bash
Reclaim.exe --scan C:      # biggest folders
Reclaim.exe --reclaim C:   # what could be freed, and why it is safe
Reclaim.exe --verify C:    # cross-check both scan engines against each other
```

## Build

```bash
dotnet build -c Release
```

All three distribution forms plus checksums:

```powershell
./build.ps1 -Version 1.0.0
```

## Screens

**Reclaim** — every regenerable category, grouped by why it is safe, totalled and
pre-selected. Amber rows need a proper tool rather than a delete, and are never selected.

![The Reclaim tab](docs/images/reclaim-tab.png)

**Biggest files** — the largest files on the volume, each carrying its verdict.

![The biggest files tab](docs/images/biggest-files.png)

## How it scans

Two independent engines produce the same data structure, so either can be swapped in and the
rest of the program never notices.

**Engine A — `$MFT` (NTFS, requires administrator).** Every file and directory on an NTFS
volume has a 1 KB record in the Master File Table holding its name, its parent's record
number, its size and its attributes. Reading the MFT end to end gives the whole tree in one
sequential pass with no per-file syscalls. Because an MFT record number is a dense integer,
the entire directory tree is a plain `int[] parent` array — no hash map, no string paths.

**Engine B — parallel directory walk.** Works on any filesystem, for any user, without
elevation. Slower, but complete, and it is the reference Engine A is validated against.

The app runs unelevated by default and offers a one-click relaunch when the faster engine
would help. A UAC prompt on every launch is a bad trade for a tool people open casually.

### Verifying the scanner

`--verify` runs both engines over the same volume and reconciles them. They are *not*
expected to produce identical totals: a directory walk sees every hard link as a separate
file and counts the same clusters once per link, while the MFT sees one record. Adding that
double-count back is what makes the comparison meaningful.

```
engine A: NTFS $MFT
  1 087 045 files, 317 885 folders, 426 GB in 5,08s
engine B: directory walk
  1 173 145 files, 317 779 folders, 440 GB in 13,06s

speedup       2,6x
hard links    50 785 files, 16,4 GB a walk counts twice or more
mft + links   442 GB   vs walk 440 GB
size delta    2,08 GB (0,47%)

PASS — engines agree within tolerance.
```

On the machine this was developed against, the MFT engine reports 426 GB of unique data on a
volume Windows says has 430 GB in use — the remainder genuinely sits outside any file.

> On a drive with only ~170k files the MFT engine is *slower*, because it reads the whole MFT
> regardless of file count. It wins past roughly half a million files.

## Telling the truth about size

| | What Reclaim does |
|---|---|
| **Compressed / sparse files** | Reports what deleting actually frees, not the logical size. |
| **Cloud placeholders** | A dehydrated OneDrive file claims gigabytes and occupies nothing. It is badged, excluded from reclaimable totals, and protected — deleting it deletes the cloud copy. |
| **Hard links** | Counted once. WinSxS looks enormous only because it shares its contents with System32. |
| **Unaccounted space** | The status line reconciles the scan against what the volume reports as used, and names what makes up the difference. |

## The safety classifier

A pure function of path, attributes and age producing `(tier, reason, action)`. It is a table
rather than an algorithm, so adding a rule is a one-line change and every rule is
independently testable.

- **Safe** — regenerable. Caches, build output, package manager downloads, crash dumps. Every
  rule is anchored or guarded: `node_modules` counts as safe only in a working copy with a
  lockfile, never inside an installed application where no `npm install` would bring it back.
- **Review** — your own data. Never auto-selected.
- **Protected** — deletion is blocked. `System32`, `WinSxS`, `Windows\Installer`, cloud
  placeholders, `.git` objects, roaming application data.

Precedence is absolute: Protected always wins.

### Handoffs

Several of the biggest space consumers on a Windows 11 machine must never be removed with a
file operation. Reclaim detects them, shows the size, explains the situation, and launches the
correct official mechanism instead of deleting anything.

| Found | Action offered |
|---|---|
| Component store cruft (WinSxS) | `DISM /Online /Cleanup-Image /StartComponentCleanup` |
| `Windows.old` | Storage settings |
| `hiberfil.sys` | `powercfg /hibernate off` |
| Shadow copies | System Protection |
| Docker / WSL virtual disks | `docker system prune` |
| Installed applications | Installed apps |

## Deleting

Deletion goes through the shell, so it lands in the Recycle Bin, shows a real progress
dialog, and handles locked files the way Explorer does. Before anything happens you get the
exact file count and the bytes that will actually be freed; the selection is re-classified at
delete time rather than trusting a stale verdict; and every operation is appended to
`reclaim-log.txt` next to the executable.

None of that makes a deletion reversible once the Recycle Bin is emptied. See the
[Disclaimer](#disclaimer) before you use Reclaim on a machine that matters.

## Layout

```
Program.cs          entry point, command line, crash logging
Native/             P/Invoke: volume access, directory enumeration, shell delete
Scan/               both engines, the shared node model, the reconciler
Safety/             the rules table, the classifier, the reclaim grouping
Ui/                 main window, squarified treemap, theme
build.ps1           produces all three distribution forms plus checksums
docs/               landing page, engineering plan, developer notes, antivirus notes
```

Roughly 2,600 lines of C# in total. If you are going to change `Scan/MftScanner.cs`, read
**[docs/PLAN.md §6 — NTFS gotchas](docs/PLAN.md)** first; it records four bugs that all
produced plausible-looking output.

## Disclaimer

**Use Reclaim at your own risk.** It is a tool that deletes files, and deleting files is
irreversible in ways no safeguard can fully anticipate.

Reclaim ships with a conservative classifier, a Protected tier that blocks deletion outright,
Recycle Bin semantics rather than permanent removal, and a re-classification pass immediately
before anything is deleted. Those measures reduce risk; they do not eliminate it. The
classifier is a table of heuristics, and no heuristic can know what a particular file means on
a particular machine.

You are responsible for what you select and confirm. The author accepts **no responsibility
and no liability** for data loss, deleted files, system damage, downtime, or any other
consequence arising from use of this software — whether caused by a defect, a misclassified
file, or a deletion you approved. Review the selection before confirming, and keep a current
backup of anything you cannot afford to lose.

This software is provided "as is", without warranty of any kind, as set out in the
[MIT licence](LICENSE).

## Licence

MIT. No third-party dependencies — the .NET runtime and WinForms are themselves MIT licensed,
so the whole product is.
