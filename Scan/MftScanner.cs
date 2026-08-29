using System.Buffers.Binary;
using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using Reclaim.Native;

namespace Reclaim.Scan;

/// <summary>
/// Engine A — reads the NTFS Master File Table directly off the volume in one sequential
/// pass. No FindFirstFile, no per-file syscalls: the entire directory tree arrives as a
/// dense array where the MFT record number *is* the array index, so the parent pointers
/// need no hash map at all.
///
/// Requires elevation (raw volume handle) and NTFS.
/// </summary>
public static class MftScanner
{
    public static bool CanScan(string volumeRoot, out string reason)
    {
        reason = "";
        if (!Win32.IsElevated()) { reason = "needs administrator"; return false; }
        try
        {
            var di = new DriveInfo(volumeRoot);
            if (!di.IsReady) { reason = "drive not ready"; return false; }
            if (!string.Equals(di.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            { reason = $"{di.DriveFormat} is not NTFS"; return false; }
            if (di.DriveType == DriveType.Network) { reason = "network drive"; return false; }
        }
        catch (Exception e) { reason = e.Message; return false; }
        return true;
    }

    public static ScanResult Scan(string volumeRoot, Action<string>? progress, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var result = new ScanResult { VolumeRoot = volumeRoot, Engine = "NTFS $MFT" };
        VolumeInfo.Fill(result);

        string device = @"\\.\" + volumeRoot.TrimEnd('\\');
        using var h = Win32.CreateFileW(device, Win32.GENERIC_READ,
            Win32.FILE_SHARE_READ | Win32.FILE_SHARE_WRITE | Win32.FILE_SHARE_DELETE,
            IntPtr.Zero, Win32.OPEN_EXISTING, Win32.FILE_FLAG_SEQUENTIAL_SCAN, IntPtr.Zero);

        if (h.IsInvalid)
            throw new IOException($"Cannot open {device} (error {System.Runtime.InteropServices.Marshal.GetLastWin32Error()}). Administrator rights are required.");

        // ---- 1. boot sector -------------------------------------------------
        var boot = new byte[512];
        ReadAt(h, 0, boot, 512);
        if (boot[3] != 'N' || boot[4] != 'T' || boot[5] != 'F' || boot[6] != 'S')
            throw new IOException("Not an NTFS volume.");

        int bytesPerSector = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(0x0B));
        int sectorsPerCluster = boot[0x0D] <= 0x80 ? boot[0x0D] : 1 << (256 - boot[0x0D]);
        int clusterSize = bytesPerSector * sectorsPerCluster;
        long mftStartLcn = BinaryPrimitives.ReadInt64LittleEndian(boot.AsSpan(0x30));
        sbyte cpr = (sbyte)boot[0x40];
        int recordSize = cpr >= 0 ? cpr * clusterSize : 1 << (-cpr);

        if (clusterSize <= 0 || recordSize <= 0 || recordSize > 1 << 20)
            throw new IOException("Unsupported NTFS geometry.");
        result.ClusterSize = clusterSize;

        // ---- 2. record 0 is $MFT, describing itself -------------------------
        var rec0 = new byte[recordSize];
        ReadAt(h, mftStartLcn * clusterSize, rec0, recordSize);
        ApplyFixup(rec0, bytesPerSector);

        var runs = FindMftRuns(rec0, clusterSize);
        if (runs.Count == 0) throw new IOException("Could not locate the $MFT data runs.");

        long mftBytes = 0;
        foreach (var r in runs) mftBytes += r.clusters * (long)clusterSize;
        int recordCount = (int)Math.Min(mftBytes / recordSize, int.MaxValue - 8);
        if (recordCount <= 16) throw new IOException("$MFT looks empty.");

        progress?.Invoke($"Reading {ScanResult.Bytes(mftBytes)} of $MFT…");

        // ---- 3. one sequential pass over every record -----------------------
        var nodes = new Node[recordCount];
        var pool = new NamePool(Math.Max(1 << 20, recordCount * 8));

        const int ChunkBytes = 8 << 20;
        int chunk = Math.Max(recordSize, (ChunkBytes / recordSize) * recordSize);
        var buffer = new byte[chunk];

        int recNo = 0;
        long files = 0, dirs = 0, spilled = 0;
        long linkExtra = 0, linkFiles = 0;
        long dropped = 0, extNamed = 0, maxLinks = 0;
        var spill = new Dictionary<int, (long alloc, long real, int links)>();
        var links = new int[recordCount];

        foreach (var run in runs)
        {
            if (recNo >= recordCount) break;
            long runBytes = run.clusters * (long)clusterSize;

            if (run.sparse)   // sparse run: no data, but the record numbers still advance
            {
                recNo += (int)(runBytes / recordSize);
                continue;
            }

            long pos = 0;
            while (pos < runBytes && recNo < recordCount)
            {
                ct.ThrowIfCancellationRequested();
                int want = (int)Math.Min(chunk, runBytes - pos);
                want = (want / recordSize) * recordSize;
                if (want == 0) break;

                ReadAt(h, run.lcn * clusterSize + pos, buffer, want);

                for (int off = 0; off + recordSize <= want && recNo < recordCount; off += recordSize, recNo++)
                {
                    var span = buffer.AsSpan(off, recordSize);
                    if (!ParseRecord(span, recNo, nodes, pool, bytesPerSector, clusterSize, spill, ref spilled, out int nameCount))
                    {
                        // in use, not an extension record, but produced no node
                        if ((BinaryPrimitives.ReadUInt16LittleEndian(span[0x16..]) & 0x01) != 0
                            && BinaryPrimitives.ReadUInt64LittleEndian(span[0x20..]) == 0
                            && span[0] == (byte)'F') dropped++;
                        continue;
                    }
                    links[recNo] = nameCount;
                    if ((nodes[recNo].Flags & NF.Dir) != 0) dirs++; else files++;
                }

                pos += want;
                if (progress != null && (recNo & 0x3FFFF) == 0)
                    progress($"{recNo:N0} records…");
            }
        }

        // ---- 4. reunite spilled attributes with their base records ----------
        // Only the fragment with startVcn == 0 is ever collected, so adding is safe:
        // no stream can contribute its size twice.
        foreach (var (baseRec, extra) in spill)
        {
            if (baseRec < 0 || baseRec >= recordCount) continue;
            ref var target = ref nodes[baseRec];
            if ((target.Flags & NF.Used) == 0) continue;
            links[baseRec] += extra.links;
            if (extra.links > 0) extNamed += extra.links;
            if ((target.Flags & NF.Cloud) != 0) continue;   // bytes are not on this disk
            target.Alloc += extra.alloc;
            target.Size = Math.Max(target.Size, extra.real);
        }

        // Hard links can only be counted once every name is known, which is why this waits
        // until the extension records have been folded back in.
        for (int i = 0; i < recordCount; i++)
        {
            if ((nodes[i].Flags & NF.Used) == 0 || links[i] <= 1) continue;
            nodes[i].Flags |= NF.HardLink;
            if (links[i] > maxLinks) maxLinks = links[i];
            linkFiles++;
            linkExtra += (links[i] - 1) * nodes[i].Alloc;
        }

        // ---- 5. tree fixups --------------------------------------------------
        const int RootRecord = 5;
        result.Root = RootRecord;

        nodes[RootRecord].Flags |= NF.Used | NF.Dir;
        nodes[RootRecord].Parent = -1;
        nodes[RootRecord].NameOffset = pool.Add(volumeRoot.AsSpan());
        nodes[RootRecord].NameLength = (ushort)volumeRoot.Length;

        for (int i = 0; i < recordCount; i++)
        {
            if ((nodes[i].Flags & NF.Used) == 0 || i == RootRecord) continue;
            int p = nodes[i].Parent;
            // orphan, out of range, or points at a dead record: reattach to root
            if (p < 0 || p >= recordCount || p == i || (nodes[p].Flags & NF.Used) == 0)
                nodes[i].Parent = RootRecord;
            if (i < 16) nodes[i].Flags |= NF.System;
        }

        result.Nodes = nodes;
        result.Pool = pool.Buffer;
        result.FileCount = files;
        result.DirCount = dirs;
        result.HardLinkFiles = linkFiles;
        result.HardLinkExtra = linkExtra;
        result.Diagnostics = $"{spilled:N0} extension records, {dropped:N0} unreadable, {spill.Count:N0} bases patched, most-linked file has {maxLinks} names";
        result.BuildChildren();
        result.RollUp();
        result.Elapsed = sw.Elapsed;

        if (spilled > 0)
            Debug.WriteLine($"[mft] {spilled} extension records; {spill.Count} carried $DATA sizes for their base record.");

        return result;
    }

    // ------------------------------------------------------------------ record

    /// <summary>
    /// Harvests an extension record: the on-disk size of every $DATA stream whose first
    /// fragment lives here, plus any Win32 names it holds. A file with thousands of hard
    /// links — all of WinSxS — keeps most of its names out here, so ignoring these records
    /// makes hard links invisible and undercounts fragmented and compressed files.
    ///
    /// Only fragments with startVcn == 0 are taken, because only those carry sizes for the
    /// whole stream. That also makes the caller's accumulation safe: no stream can be
    /// counted twice.
    /// </summary>
    private static void ScanExtension(Span<byte> rec, out long alloc, out long real, out int links)
    {
        alloc = 0; real = 0; links = 0;
        int p = BinaryPrimitives.ReadUInt16LittleEndian(rec[0x14..]);

        while (p + 8 <= rec.Length)
        {
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(rec[p..]);
            if (type == 0xFFFFFFFF) break;
            int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(rec[(p + 4)..]);
            if (len < 16 || p + len > rec.Length) break;

            byte nonResident = rec[p + 8];
            byte attrNameLen = rec[p + 9];

            if (type == 0x30 && nonResident == 0)
            {
                int v = p + BinaryPrimitives.ReadUInt16LittleEndian(rec[(p + 0x14)..]);
                if (v + 0x42 <= rec.Length && rec[v + 0x41] != 2) links++;
            }
            else if (type == 0x80 && nonResident != 0 && p + 0x38 <= rec.Length
                     && BinaryPrimitives.ReadUInt64LittleEndian(rec[(p + 0x10)..]) == 0)
            {
                bool sparseAttr = (BinaryPrimitives.ReadUInt16LittleEndian(rec[(p + 0x0C)..]) & 0x8000) != 0;
                if (attrNameLen == 0)
                {
                    alloc += BinaryPrimitives.ReadInt64LittleEndian(rec[(p + 0x28)..]);
                    real = Math.Max(real, BinaryPrimitives.ReadInt64LittleEndian(rec[(p + 0x30)..]));
                }
                else if (!sparseAttr)
                {
                    alloc += BinaryPrimitives.ReadInt64LittleEndian(rec[(p + 0x28)..]);
                }
            }

            p += len;
        }
    }

    /// <summary>$Extend, MFT record 11, holds the sparse journal streams.</summary>
    private const int ExtendRecord = 11;

    private static bool ParseRecord(Span<byte> rec, int recNo, Node[] nodes, NamePool pool,
        int bytesPerSector, int clusterSize, Dictionary<int, (long alloc, long real, int links)> spill, ref long spilled,
        out int linkCount)
    {
        linkCount = 0;
        if (rec[0] != 'F' || rec[1] != 'I' || rec[2] != 'L' || rec[3] != 'E') return false;
        if (!ApplyFixup(rec, bytesPerSector)) return false;

        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(rec[0x16..]);
        if ((flags & 0x01) == 0) return false;                  // deleted

        ulong baseRef = BinaryPrimitives.ReadUInt64LittleEndian(rec[0x20..]);
        if ((baseRef & 0x0000FFFFFFFFFFFF) != 0)
        {
            // An extension record. A heavily fragmented file's $DATA runlist does not fit
            // in its base record, so the attribute — and with it the only copy of the real
            // and allocated sizes — lives out here. Skipping these silently loses the size
            // of exactly the biggest files on the volume.
            int baseRec = (int)(baseRef & 0x0000FFFFFFFFFFFF);
            ScanExtension(rec, out long xAlloc, out long xReal, out int xLinks);
            if (xAlloc > 0 || xReal > 0 || xLinks > 0)
            {
                spill.TryGetValue(baseRec, out var cur);
                spill[baseRec] = (cur.alloc + xAlloc, Math.Max(cur.real, xReal), cur.links + xLinks);
            }
            spilled++;
            return false;
        }

        bool isDir = (flags & 0x02) != 0;
        int headerLinks = BinaryPrimitives.ReadUInt16LittleEndian(rec[0x12..]);

        int p = BinaryPrimitives.ReadUInt16LittleEndian(rec[0x14..]);
        long dataAlloc = 0, dataReal = 0, indexAlloc = 0, streamAlloc = 0;
        long modified = 0;
        uint attributes = 0;
        int parent = -1;
        int nameOff = -1, nameLen = 0, bestType = -1, nameCount2 = 0;
        uint reparseTag = 0;
        bool sawData = false, hasAttrList = false;

        while (p + 8 <= rec.Length)
        {
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(rec[p..]);
            if (type == 0xFFFFFFFF) break;
            int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(rec[(p + 4)..]);
            if (len < 16 || p + len > rec.Length) break;

            byte nonResident = rec[p + 8];
            byte attrNameLen = rec[p + 9];
            switch (type)
            {
                case 0x10 when nonResident == 0: // $STANDARD_INFORMATION
                {
                    int v = p + BinaryPrimitives.ReadUInt16LittleEndian(rec[(p + 0x14)..]);
                    if (v + 0x24 <= rec.Length)
                    {
                        modified = BinaryPrimitives.ReadInt64LittleEndian(rec[(v + 0x08)..]);
                        attributes = BinaryPrimitives.ReadUInt32LittleEndian(rec[(v + 0x20)..]);
                    }
                    break;
                }

                case 0x20: // $ATTRIBUTE_LIST — attributes spilled into other records
                    hasAttrList = true;
                    break;

                case 0x30 when nonResident == 0: // $FILE_NAME
                {
                    int v = p + BinaryPrimitives.ReadUInt16LittleEndian(rec[(p + 0x14)..]);
                    if (v + 0x42 > rec.Length) break;

                    byte nType = rec[v + 0x41];
                    int nLen = rec[v + 0x40];
                    if (v + 0x42 + nLen * 2 > rec.Length) break;

                    // Every namespace except DOS-only counts as a distinct link: a DOS 8.3
                    // alias always shadows a Win32 name, while Windows servicing creates its
                    // hard links in the POSIX namespace.
                    if (nType != 2) nameCount2++;

                    // prefer Win32 (1) / Win32+DOS (3), then POSIX (0), then DOS (2)
                    int rank = nType switch { 3 => 4, 1 => 3, 0 => 2, _ => 1 };
                    if (rank > bestType)
                    {
                        bestType = rank;
                        parent = (int)(BinaryPrimitives.ReadUInt64LittleEndian(rec[v..]) & 0x0000FFFFFFFFFFFF);
                        var chars = System.Runtime.InteropServices.MemoryMarshal
                            .Cast<byte, char>(rec.Slice(v + 0x42, nLen * 2));
                        nameOff = pool.Add(chars);
                        nameLen = nLen;
                    }
                    break;
                }

                case 0x80: // $DATA
                {
                    bool unnamed = attrNameLen == 0;
                    if (nonResident == 0)
                    {
                        // Resident data lives inside this MFT record, so it costs no extra
                        // clusters — $MFT's own allocation already accounts for it.
                        if (unnamed)
                        {
                            dataReal = BinaryPrimitives.ReadUInt32LittleEndian(rec[(p + 0x10)..]);
                            sawData = true;
                        }
                    }
                    else if (BinaryPrimitives.ReadUInt64LittleEndian(rec[(p + 0x10)..]) == 0) // startVcn == 0
                    {
                        long al = BinaryPrimitives.ReadInt64LittleEndian(rec[(p + 0x28)..]);
                        if (unnamed)
                        {
                            dataAlloc = al;
                            dataReal = BinaryPrimitives.ReadInt64LittleEndian(rec[(p + 0x30)..]);
                            sawData = true;
                        }
                        else if (recNo >= 16 && parent != ExtendRecord)
                        {
                            // A named stream. Windows 11 keeps Compact-OS compressed system
                            // binaries in "WofCompressedData" and leaves the unnamed stream
                            // empty, so ignoring named streams makes every compressed system
                            // file read as zero bytes on disk.
                            //
                            // Excluded instead by location: the metadata records below 16
                            // hold $BadClus:$Bad, which is nominally the size of the whole
                            // volume, and $Extend holds $UsnJrnl:$J, the journal window.
                            // Both are sparse and occupy almost nothing. Filtering on the
                            // sparse flag itself would also discard WofCompressedData.
                            streamAlloc += al;
                        }
                    }
                    break;
                }

                case 0xA0 when nonResident != 0: // $INDEX_ALLOCATION — directory B-tree on disk
                    indexAlloc += BinaryPrimitives.ReadInt64LittleEndian(rec[(p + 0x28)..]);
                    break;

                case 0xC0: // $REPARSE_POINT — the tag tells us if this is a cloud placeholder
                {
                    if (nonResident == 0)
                    {
                        int v = p + BinaryPrimitives.ReadUInt16LittleEndian(rec[(p + 0x14)..]);
                        if (v + 4 <= rec.Length) reparseTag = BinaryPrimitives.ReadUInt32LittleEndian(rec[v..]);
                    }
                    break;
                }
            }

            p += len;
        }

        if (nameOff < 0) return false;
        // The record header's count at 0x12 looks tempting but tallies raw $FILE_NAME
        // attributes, so a plain file with an 8.3 alias reports two "links". Counting
        // non-DOS names is the honest measure; names held in extension records are added
        // back by the caller.
        _ = headerLinks;
        linkCount = nameCount2;
        _ = hasAttrList; _ = sawData;

        var nf = NF.Used;
        if (isDir) nf |= NF.Dir;
        if (linkCount > 1) nf |= NF.HardLink;
        if ((attributes & Win32.FILE_ATTRIBUTE_COMPRESSED) != 0) nf |= NF.Compressed;
        if ((attributes & Win32.FILE_ATTRIBUTE_SPARSE_FILE) != 0) nf |= NF.Sparse;

        if (reparseTag != 0)
        {
            nf |= NF.Reparse;
            // every OneDrive/cloud-files tag is 0x----001A
            if ((reparseTag & 0x0000FFFF) == 0x001A) nf |= NF.Cloud;
        }
        // Only the reparse tag is trustworthy here: the attribute word in
        // $STANDARD_INFORMATION reuses the RECALL_ON_OPEN bit for FILE_ATTRIBUTE_EA.
        if ((attributes & Win32.FILE_ATTRIBUTE_RECALL_DATA) != 0) nf |= NF.Cloud;

        long alloc = dataAlloc + indexAlloc + streamAlloc;
        if ((nf & NF.Cloud) != 0) alloc = 0;   // the bytes are not on this disk

        // A hard link's data is counted once, on whichever record owns it. Extra links
        // are separate directory entries, not separate records, so this is automatic.

        nodes[recNo] = new Node
        {
            Size = isDir ? 0 : dataReal,
            Alloc = alloc,
            Modified = modified,
            Parent = parent,
            NameOffset = nameOff,
            NameLength = (ushort)nameLen,
            Flags = nf,
            Attributes = attributes | (isDir ? Win32.FILE_ATTRIBUTE_DIRECTORY : 0),
        };
        return true;
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// NTFS replaces the last two bytes of every sector with a check value so torn writes
    /// are detectable. Restore the originals from the Update Sequence Array before parsing.
    /// </summary>
    private static bool ApplyFixup(Span<byte> rec, int bytesPerSector)
    {
        int usaOff = BinaryPrimitives.ReadUInt16LittleEndian(rec[4..]);
        int usaCount = BinaryPrimitives.ReadUInt16LittleEndian(rec[6..]);
        if (usaCount < 1 || usaOff + usaCount * 2 > rec.Length) return false;

        ushort usn = BinaryPrimitives.ReadUInt16LittleEndian(rec[usaOff..]);
        for (int i = 1; i < usaCount; i++)
        {
            int tail = i * bytesPerSector - 2;
            if (tail + 2 > rec.Length) return false;
            if (BinaryPrimitives.ReadUInt16LittleEndian(rec[tail..]) != usn) return false;
            rec[tail] = rec[usaOff + i * 2];
            rec[tail + 1] = rec[usaOff + i * 2 + 1];
        }
        return true;
    }

    private record struct Run(long lcn, long clusters, bool sparse);

    /// <summary>Decodes the $MFT's own data runs — the map of where the MFT lives on disk.</summary>
    private static List<Run> FindMftRuns(byte[] rec0, int clusterSize)
    {
        var runs = new List<Run>();
        int p = BinaryPrimitives.ReadUInt16LittleEndian(rec0.AsSpan(0x14));

        while (p + 8 <= rec0.Length)
        {
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(rec0.AsSpan(p));
            if (type == 0xFFFFFFFF) break;
            int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(rec0.AsSpan(p + 4));
            if (len < 16 || p + len > rec0.Length) break;

            if (type == 0x80 && rec0[p + 8] != 0 && rec0[p + 9] == 0)
            {
                int rp = p + BinaryPrimitives.ReadUInt16LittleEndian(rec0.AsSpan(p + 0x20));
                long lcn = 0;
                while (rp < p + len && rec0[rp] != 0)
                {
                    int header = rec0[rp++];
                    int lenSize = header & 0x0F;
                    int offSize = (header >> 4) & 0x0F;
                    if (lenSize == 0 || lenSize > 8 || offSize > 8) break;
                    if (rp + lenSize + offSize > rec0.Length) break;

                    long clusters = 0;
                    for (int i = 0; i < lenSize; i++) clusters |= (long)rec0[rp + i] << (i * 8);
                    rp += lenSize;

                    if (offSize == 0)
                    {
                        runs.Add(new Run(0, clusters, true));   // sparse
                    }
                    else
                    {
                        long off = 0;
                        for (int i = 0; i < offSize; i++) off |= (long)rec0[rp + i] << (i * 8);
                        // sign-extend the run offset
                        long signBit = 1L << (offSize * 8 - 1);
                        if ((off & signBit) != 0) off -= signBit << 1;
                        rp += offSize;
                        lcn += off;
                        runs.Add(new Run(lcn, clusters, false));
                    }
                }
                break;
            }
            p += len;
        }
        return runs;
    }

    private static unsafe void ReadAt(SafeFileHandle h, long offset, byte[] buffer, int count)
    {
        if (!Win32.SetFilePointerEx(h, offset, IntPtr.Zero, 0))
            throw new IOException($"Seek to {offset} failed ({System.Runtime.InteropServices.Marshal.GetLastWin32Error()}).");

        int done = 0;
        fixed (byte* b = buffer)
        {
            while (done < count)
            {
                if (!Win32.ReadFile(h, b + done, (uint)(count - done), out uint got, IntPtr.Zero) || got == 0)
                    throw new IOException($"Read at {offset + done} failed ({System.Runtime.InteropServices.Marshal.GetLastWin32Error()}).");
                done += (int)got;
            }
        }
    }
}
