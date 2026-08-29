# Reclaim — development plan

Portable copy of the engineering plan, kept in the repository so work can continue on any
machine. The styled version is `plan.html` in this folder; this file is the source of truth
for anyone actually writing code.

**Status: v1.0 is built and working.** Sections marked *Done* describe what exists; the
roadmap at the end is what remains.

---

## 1. The bet

Two things are true about this market, and the gap between them is the opportunity.

**Speed is a solved problem most open-source tools have not adopted.** WinDirStat is slow
because it recursively enumerates directories — millions of syscalls, each a round trip.
WizTree is fast because it skips the filesystem API and reads the raw `$MFT` off the volume
in one sequential pass. That is not a proprietary moat; it is a documented on-disk format and
roughly 400 lines of parsing.

**Nobody solves confidence.** Every tool on the market shows a treemap and stops. A 40 GB
rectangle labelled `C:\Windows\Installer` is useless information if you do not know that
deleting it silently breaks every future uninstall and repair. The user's real question is
not "what is big" but *"what can I remove without regret"*. That is answerable with a rules
table, and it is where this tool earns its existence.

## 2. Constraints

- Windows 11, x64.
- MIT licence throughout. **Zero third-party packages** — the .NET runtime and WinForms are
  themselves MIT, so the whole product is.
- KISS. Small enough to review in an afternoon (currently ~2,600 lines).
- Trivially installable: download and run.

## 3. Stack — and why

**C# / .NET 8 + WinForms + GDI+.** P/Invoke handles raw volume access; GDI+ draws the treemap
in ~250 lines. One language, one project, no bridge, no JS build step.

Rejected: **WebView2** (SDK is not MIT, adds a JSON bridge and a second language);
**Rust + egui** (smaller binary, but slower to build and no toolchain on the target machine);
**WPF** (heavier than the job needs — the treemap is custom-drawn either way).

> **Correction from the build:** the original plan assumed a trimmed ~45 MB binary. **.NET 8
> refuses to trim WinForms** (`NETSDK1175`). See §9 for what actually ships.

## 4. Architecture — *Done*

Two interchangeable scan engines feed one flat data model, which feeds a classifier and a
renderer. Everything downstream of `ScanResult` is engine-agnostic.

```
Program.cs          entry point, CLI (--scan / --reclaim / --verify), crash logging
Native/
  Win32.cs          P/Invoke: CreateFile, ReadFile, FindFirstFileEx, GetCompressedFileSize
  ShellDelete.cs    SHFileOperation with FOF_ALLOWUNDO -> Recycle Bin
Scan/
  MftScanner.cs     Engine A: raw $MFT reader        (~470 lines, the crown jewel)
  WalkScanner.cs    Engine B: parallel directory walk (~185 lines)
  ScanResult.cs     Node[], shared name pool, child lists, roll-up
  Reconciler.cs     scanned vs. volume-used arithmetic
Safety/
  Classifier.cs     path + attributes -> (tier, reason, handoff)
  Reclaimer.cs      groups reclaimable space by reason
Ui/
  MainForm.cs       window, tabs, wiring
  TreemapControl.cs squarified layout + GDI+ + hit test
  Theme.cs          every colour in one table
```

### The data model decision

The naive model — a class per file with a `string` path — costs gigabytes at 5M files and
wrecks cache locality. Instead: one flat `Node[]` of 48-byte structs plus a single shared
`char[]` name pool that every node indexes into. Roughly 240 MB + 100 MB at 5M files, against
~2 GB for the object model.

### The trick that keeps Engine A small

An MFT record number *is* a dense array index, and the parent reference's low 48 bits are the
parent's record number. So the entire directory tree is a plain `int[] parent` — no hash map,
no string paths, no allocation. Most implementations lose this and pay for a dictionary of
64-bit file references.

## 5. Engine A — the `$MFT` reader — *Done*

1. `CreateFile("\\.\C:")` with full share mode. **Requires elevation** — the only reason the
   app ever needs admin.
2. Parse the boot sector: bytes-per-sector, sectors-per-cluster, MFT start LCN,
   clusters-per-file-record (negative means `2^-x` bytes).
3. Read record 0 (`$MFT` describing itself) and decode its `$DATA` data runs to find every
   extent of the MFT on disk — it is usually fragmented.
4. Stream those extents sequentially in 8 MB buffers. One pass, no seeking back.
5. Fix up each record: verify the `FILE` signature, then restore the last two bytes of every
   sector from the Update Sequence Array.
6. Walk attributes: `$STANDARD_INFORMATION` (0x10), `$FILE_NAME` (0x30), `$DATA` (0x80),
   `$INDEX_ALLOCATION` (0xA0), `$REPARSE_POINT` (0xC0).
7. Fold extension records back into their base record (see below).
8. Roll up sizes by walking each node's parent chain. Average depth ~8, so ~40M adds at 5M
   files — well under a second, and four lines of code.

### Elevation policy

The manifest is `asInvoker`. On launch the app detects elevation; unelevated it runs Engine B
and offers a one-click relaunch. A UAC prompt on every launch is hostile for a tool people
open casually, and users are rightly suspicious of a disk tool that demands admin before
showing them anything.

## 6. NTFS gotchas — read this before touching `MftScanner.cs`

Every one of these produced plausible-looking output. None would have been found by reading
the code; all were found by making the two engines disagree and chasing it to a single file.
**This is the most valuable section in the document.**

### `WIN32_FIND_DATA` needs `Pack = 4`

The CLR aligns the `long` FILETIME fields to 8 bytes; native `FILETIME` is two DWORDs aligned
to 4. Without `Pack = 4`, `cFileName` lands four bytes late — filenames lose their first two
characters and every size is read from the wrong offset (sizes came out as 4096 PB).

### `$ATTRIBUTE_LIST` spill

A heavily fragmented file's `$DATA` runlist does not fit in its base record, so the attribute
— and with it the only copy of the real and allocated sizes — moves to an *extension record*
(a record whose base reference at 0x20 is non-zero). Skipping those records silently zeroes
the size of exactly the biggest files on the volume. That was 200 GB missing on a 440 GB
drive.

`ScanExtension()` harvests them. Only fragments with `startVcn == 0` are taken, because only
those carry sizes for the whole stream — which also makes accumulation safe.

### `FILE_ATTRIBUTE_RECALL_ON_OPEN` collides with `FILE_ATTRIBUTE_EA`

Both are `0x00040000`. Win32 documents the first; NTFS stores the second in
`$STANDARD_INFORMATION`, and *any* file with extended attributes sets it. Treating that bit
as a cloud-placeholder marker zeroes every EA-bearing file — on Windows 11 that means
WindowsApps, DriverStore, the WSL libraries and much of Program Files. It was 39 GB.

**Only trust the reparse tag for cloud detection in the MFT path.** Cloud tags end in
`0x001A`. `FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS` (`0x00400000`) does not collide and is safe.

### Hard links live in the POSIX namespace

Windows servicing creates its hard links with `$FILE_NAME` namespace 0 (POSIX), not 1
(Win32). Counting Win32 names alone finds none of them. The correct rule is **every namespace
except DOS-only (2)**, because an 8.3 alias always shadows a real name.

Do not use the record header's link count at offset 0x12 either: it tallies raw `$FILE_NAME`
attributes, so an ordinary file with an 8.3 alias reports two links.

### Named `$DATA` streams count, except where they do not

Alternate data streams occupy real clusters and must be added. But `$BadClus:$Bad` is
nominally the size of the entire volume, and `$UsnJrnl:$J` is the journal window; both are
sparse and occupy almost nothing. They are excluded **by location** — metadata records below
16, and anything parented to `$Extend` (record 11) — rather than by the sparse flag, because
filtering on sparse would also discard legitimate compressed streams.

### Directory `$INDEX_ALLOCATION`

Directories occupy real space for their B-tree. Add non-resident 0xA0 allocated size to the
directory's own size, or large directories read as zero.

## 7. Engine B — the walker — *Done*

`FindFirstFileEx` with `FindExInfoBasic` (skips 8.3 lookup, ~30% faster) and
`FIND_FIRST_EX_LARGE_FETCH`, fed into a concurrent stack consumed by
`Environment.ProcessorCount` workers. Paths are `\\?\`-prefixed so long paths do not vanish;
reparse points are never recursed into and count as zero bytes because their content lives —
and is counted — elsewhere.

It over-counts hard links by design, since it sees directory entries rather than records.
That is not a bug to fix; it is what makes the cross-check in §10 meaningful.

## 8. Telling the truth about size — *Done*

| | What the app does |
|---|---|
| Compressed / sparse | Reports what deleting frees, not the logical size. |
| Cloud placeholders | Badged, excluded from reclaimable totals, classified Protected — deleting one deletes the cloud copy. |
| Hard links | Counted once. WinSxS looks enormous only because it shares content with System32. |
| Unaccounted space | The status bar reconciles the scan against volume-used and names the difference. |

The reconciliation line is the sentence that converts a sceptical user into a confident one.
It must never present already-counted files as an explanation of the gap — that is arithmetic
that does not add up, which is precisely what the line exists to avoid.

## 9. Safety classifier — *Done*

A pure function of path, attributes and age producing `(tier, reason, handoff)`. A table, not
an algorithm, so adding a rule is a one-line change.

- **Safe** — regenerable: caches, build output, package manager downloads, crash dumps.
- **Review** — your own data. Never auto-selected.
- **Protected** — deletion blocked: `System32`, `WinSxS`, `Windows\Installer`, `Program
  Files`, cloud placeholders, `.git` objects, roaming app data.

**Precedence is absolute: Protected wins.** Every Safe rule must be anchored or guarded. A
Safe rule that can ever fire inside `C:\Windows\System32` is a product-ending bug.

### The guard that matters

The first run marked `dist` and `node_modules` inside installed VS Code and Cursor extensions
as safe. Those are the extensions' *shipped code* — no `npm install` restores them. Build
output is only regenerable inside a working copy, so those rules now require a lockfile or a
repository beside them and refuse to fire inside an installed application
(`InsideInstalledApp`).

### Handoffs

Several of the biggest consumers must never be removed with a file operation. The app detects
them, shows the size, explains the situation, and launches the correct official mechanism:
DISM for WinSxS, Storage settings for `Windows.old`, `powercfg /hibernate off`, System
Protection for shadow copies, `docker system prune`, Installed apps.

## 10. Verification — *Done*

`--verify` runs both engines over the same volume and reconciles them. They are *not*
expected to agree exactly: a walk counts hard links once per link, the MFT once per record.
Adding the double-count back is what makes the comparison meaningful, and is itself the proof
that hard-link handling is right.

Measured on the development machine (C:, 1.09M files):

```
engine A  1 087 045 files, 426 GB in 5,08s
engine B  1 173 145 files, 440 GB in 13,06s
speedup   2,6x      hard links 50 785 files, 16,4 GB double-counted
mft+links 442 GB vs walk 440 GB      delta 0,47%      PASS
```

426 GB of unique data against 430 GB Windows reports as used — the rest genuinely sits
outside any file.

**Note:** on a 170k-file drive the MFT engine is *slower* (it reads the whole MFT regardless
of file count). It only wins past roughly half a million files.

## 11. Distribution — *Done*

`build.ps1` produces three forms plus `SHA256SUMS.txt`:

| Artifact | Size | Notes |
|---|---|---|
| framework-dependent exe | ~0.4 MB | Needs .NET 8 Desktop Runtime. Fewest AV false positives. |
| self-contained folder zip | ~61 MB | Recommended. Nothing self-extracts. |
| self-contained single file | ~154 MB | One file; unpacks native libs to `%TEMP%` at startup. |

Compression is deliberately off — a compressed .NET bundle looks packed, one of the strongest
false-positive triggers. See `ANTIVIRUS.md`.

## 12. Roadmap

Not in 1.0, in rough priority order:

- [ ] **Unit tests.** xunit project with captured 1 KB MFT records as binary fixtures —
      including one with `$ATTRIBUTE_LIST`, one with several hard links, one WOF-compressed.
      Plus a property test asserting no path under a protected root can classify as Safe.
- [ ] **Synthetic volume fixture.** `New-VHD` → format NTFS → write a known file set (hard
      link, sparse file, compressed file, junction, 300-character path) → mount → scan →
      assert exact totals. Hermetic, and covers every awkward case in one run.
- [ ] **Code signing** in CI (see `ANTIVIRUS.md`). The single highest-value remaining task.
- [ ] Filter/search box in the tree — the field is in the top bar but not yet wired.
- [ ] Duplicate detection (needs hashing — a different performance problem).
- [ ] Scan history and growth over time. The MFT makes this cheap and it is genuinely
      compelling.
- [ ] Live USN journal monitoring for a permanently-current index.
- [ ] Light theme (`Theme.cs` is a single table, so it is a swap not a rewrite).
- [ ] Localisation, winget manifest, auto-update.

## 13. Risks

| Risk | Severity | Mitigation |
|---|---|---|
| A Safe rule misfires and deletes real user data | **Fatal** | Recycle Bin by default; guards on every Safe rule; re-classification at delete time; operation log. |
| MFT parsing edge cases | High | `--verify` cross-check; automatic fallback; Engine A is never the only path. |
| Antivirus flags the unsigned binary | Medium–High | Genuinely likely. See `ANTIVIRUS.md`. |
| Memory on 10M+ file volumes | Medium | Flat struct array + name pool; measure before claiming. |

## 14. Working on this

```bash
git clone <repo> && cd reclaim
dotnet build -c Release
dotnet run -- --scan D:            # no admin needed, uses the walker
```

Run `--verify C:` from an elevated prompt after **any** change to `MftScanner.cs`. It is the
only thing standing between a plausible number and a correct one.
