namespace DiskParted.Core;

/// <summary>MBR ⇄ GPT and NTFS ⇄ FAT32 conversions that keep the data.</summary>
public sealed class Converter
{
    private readonly Action<string> _log;
    private readonly IProgress<CopyProgress>? _progress;
    private readonly Func<bool> _allowForce;

    public Converter(Action<string> log, IProgress<CopyProgress>? progress, Func<bool> allowForce)
    {
        _log = log; _progress = progress; _allowForce = allowForce;
    }

    public static string BackupFolder => Path.Combine(MoveJournal.DataFolder, "layout-backups");

    /// <summary>Reasons a data disk cannot be converted. Empty if it can.</summary>
    public static List<string> CheckStyleConversion(StorageSnapshot snap, DiskInfo disk, bool toGpt)
    {
        var b = new List<string>();
        var parts = snap.PartitionsOn(disk.Number);
        int ss = disk.LogicalSectorSize;
        if (toGpt && !disk.IsMbr) b.Add("The disk is not MBR.");
        if (!toGpt && !disk.IsGpt) b.Add("The disk is not GPT.");
        if (parts.Any(p => p.MbrType == 0x42 || p.GptTypeGuid == PartitionTypes.LdmData || p.GptTypeGuid == PartitionTypes.LdmMetadata)) b.Add("Dynamic disks are not supported.");
        if (toGpt)
        {
            long first = (2 + 16384 / ss) * (long)ss, last = disk.Size - (1 + 16384 / ss) * (long)ss;
            var real = parts.Where(p => !p.IsExtendedContainer).ToList();
            if (real.Any(p => p.Offset < first)) b.Add("A partition starts too close to the beginning of the disk for a GPT table.");
            if (real.Any(p => p.End > last)) b.Add("A partition reaches too close to the end of the disk; shrink the last partition by 1 MB first.");
            if (real.Count > 128) b.Add("More than 128 partitions.");
        }
        else
        {
            var real = parts.Where(p => !p.IsMsr).ToList();
            if (real.Count > 4) b.Add("MBR holds at most 4 partitions this way; this disk has " + real.Count + " (not counting the Microsoft Reserved one).");
            if (real.Any(p => p.End / ss > uint.MaxValue)) b.Add("MBR cannot address space beyond 2 TB (with 512-byte sectors).");
            if (real.Any(p => p.IsEfi)) b.Add("The disk has an EFI system partition; it is probably a boot disk.");
        }
        return b;
    }

    /// <summary>Converts a non-system disk's partition table between MBR and GPT. Partition contents stay where they are.</summary>
    public void ConvertDataDisk(int diskNumber, bool toGpt)
    {
        var snap = StorageSnapshot.Query();
        var disk = snap.Disk(diskNumber);
        var blockers = CheckStyleConversion(snap, disk, toGpt);
        var parts = snap.PartitionsOn(diskNumber);
        foreach (var p in parts.Where(p => !p.IsExtendedContainer)) blockers.AddRange(Safety.OfflineBlockers(snap, p));
        if (blockers.Count > 0) throw new InvalidOperationException(string.Join(" ", blockers.Distinct()));

        using var dev = new RawDiskDevice(diskNumber, disk.LogicalSectorSize);
        var old = DriveLayout.Read(dev.Handle);
        Directory.CreateDirectory(BackupFolder);
        string backup = Path.Combine(BackupFolder, $"disk{diskNumber}-{(old.IsGpt ? "gpt" : "mbr")}-{DateTime.Now:yyyyMMdd-HHmmss}.bin");
        File.WriteAllBytes(backup, old.Raw.AsSpan(0, old.UsedSize).ToArray());
        _log($"Saved the old partition table to {backup}.");

        // Work out each partition's new entry before touching anything.
        var entries = new List<(long Start, long Length, Guid Type, byte MbrType, ulong Attr, string Name)>();
        foreach (int i in old.UsedIndices())
        {
            long s = old.GetStart(i), l = old.GetLength(i);
            if (old.IsMbr)
            {
                byte t = old.GetMbrType(i);
                if (DriveLayout.IsExtendedType(t)) continue;
                var (g, attr) = t switch
                {
                    0x27 => (PartitionTypes.Recovery, PartitionTypes.GptAttrRequired | PartitionTypes.GptAttrNoDriveLetter),
                    0xEF => (PartitionTypes.Efi, 0UL),
                    0x83 => (PartitionTypes.LinuxData, 0UL),
                    0x82 => (PartitionTypes.LinuxSwap, 0UL),
                    _ => (PartitionTypes.BasicData, 0UL),
                };
                if (t is 0x11 or 0x14 or 0x16 or 0x17 or 0x1B or 0x1C or 0x1E) attr |= PartitionTypes.GptAttrHidden | PartitionTypes.GptAttrNoDriveLetter;
                entries.Add((s, l, g, 0, attr, g == PartitionTypes.BasicData ? "Basic data partition" : PartitionTypes.GptName(g)));
            }
            else
            {
                var g = old.GetType(i);
                if (g == PartitionTypes.Msr) { _log("The Microsoft Reserved partition is dropped (MBR disks do not use it)."); continue; }
                var fs = parts.FirstOrDefault(p => p.Offset == s) is { } pi ? snap.VolumeOf(pi)?.FileSystem : null;
                fs ??= Safety.ProbeFileSystem(dev, s) switch { FsKind.Fat32 => "FAT32", FsKind.Fat16 => "FAT", _ => "NTFS" };
                byte t = g == PartitionTypes.Recovery ? (byte)0x27 : g == PartitionTypes.LinuxData ? (byte)0x83 : g == PartitionTypes.LinuxSwap ? (byte)0x82 : PartitionTypes.MbrTypeFor(fs);
                entries.Add((s, l, Guid.Empty, t, 0, ""));
            }
        }

        var locks = new List<VolumeLock>();
        try
        {
            foreach (var p in parts.Where(p => p.VolumePath != null && !p.IsExtendedContainer))
                locks.Add(VolumeLock.Acquire(p.VolumePath!, _allowForce, _log));

            _log($"Writing a new {(toGpt ? "GPT" : "MBR")} partition table to disk {diskNumber} ...");
            if (toGpt)
            {
                DriveLayout.CreateDisk(dev.Handle, DriveLayout.PartitionStyleGpt, Guid.NewGuid(), 0);
                var fresh = DriveLayout.Read(dev.Handle);
                var nl = DriveLayout.NewGpt(fresh.DiskId, fresh.GptStartingUsableOffset, fresh.GptUsableLength);
                foreach (var e in entries) nl.AddGpt(e.Start, e.Length, e.Type, Guid.NewGuid(), e.Name, e.Attr);
                nl.Write(dev.Handle);
            }
            else
            {
                var nl = DriveLayout.NewMbr(DriveLayout.NewMbrSignature());
                foreach (var e in entries) nl.AddMbrPrimary(e.Start, e.Length, e.MbrType, disk.LogicalSectorSize);
                DriveLayout.CreateDisk(dev.Handle, DriveLayout.PartitionStyleMbr, Guid.Empty, nl.MbrSignature);
                nl.Write(dev.Handle);
            }

            var check = DriveLayout.Read(dev.Handle);
            foreach (var e in entries)
                if (check.IndexOfStart(e.Start) is int ci && (ci < 0 || check.GetLength(ci) != e.Length))
                    throw new InvalidOperationException($"The new table is missing the partition at {e.Start}. The old table is saved in {backup}; use Tools > Restore partition table backup.");
        }
        finally
        {
            foreach (var l in locks) l.Dispose();
        }
        StorageSnapshot.RefreshWindowsCache();
        _log("Conversion finished.");
    }

    /// <summary>Puts a saved partition table back (Tools menu).</summary>
    public void RestoreLayoutBackup(int diskNumber, string file)
    {
        var snap = StorageSnapshot.Query();
        var disk = snap.Disk(diskNumber);
        foreach (var p in snap.PartitionsOn(diskNumber).Where(p => !p.IsExtendedContainer)) Safety.ThrowIfBlocked(snap, p);
        var saved = new DriveLayout(File.ReadAllBytes(file));
        using var dev = new RawDiskDevice(diskNumber, disk.LogicalSectorSize);
        DriveLayout.CreateDisk(dev.Handle, saved.Style, saved.IsGpt ? saved.DiskId : Guid.Empty, saved.IsMbr ? saved.MbrSignature : 0);
        saved.Write(dev.Handle);
        StorageSnapshot.RefreshWindowsCache();
        _log("Partition table restored.");
    }

    /// <summary>Converts the Windows system disk from MBR to GPT using Windows' MBR2GPT tool.</summary>
    public void ConvertSystemDiskToGpt(int diskNumber)
    {
        _log("Checking the disk with MBR2GPT ...");
        if (Proc.Run("mbr2gpt.exe", $"/validate /disk:{diskNumber} /allowFullOS", _log, TimeSpan.FromMinutes(10)) != 0)
            throw new InvalidOperationException("MBR2GPT says this disk cannot be converted (see the log for the reason).");
        if (Proc.Run("mbr2gpt.exe", $"/convert /disk:{diskNumber} /allowFullOS", _log, TimeSpan.FromMinutes(30)) != 0)
            throw new InvalidOperationException("MBR2GPT failed (see the log).");
        _log("Converted. Before restarting, switch your PC's firmware from Legacy/CSM to UEFI mode, or Windows will not start.");
    }

    // ---------------- file system conversion ----------------

    /// <summary>FAT/FAT32 to NTFS in place, with Windows' convert tool.</summary>
    public void FatToNtfs(string letter, string label)
    {
        _log($"Converting {letter}: to NTFS ...");
        int code = Proc.Run("convert.exe", $"{letter}: /FS:NTFS /X", _log, TimeSpan.FromHours(12), stdin: label + "\r\nY\r\n");
        if (code != 0) throw new InvalidOperationException($"convert failed with code {code}.");
    }

    /// <summary>
    /// NTFS to FAT32: copies the files to a folder on another drive, formats FAT32, copies them back.
    /// FAT32 cannot hold files of 4 GB or more, permissions or compression.
    /// </summary>
    public void NtfsToFat32(int disk, long offset, string letter, string label, string tempFolder, CancellationToken cancel)
    {
        string root = letter + @":\";
        var big = Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 })
            .Select(f => new FileInfo(f)).FirstOrDefault(f => f.Length >= uint.MaxValue);
        if (big != null) throw new InvalidOperationException($"{big.FullName} is 4 GB or larger; FAT32 cannot hold it. Move it elsewhere first.");
        if (Safety.IsOnDrive(tempFolder, letter)) throw new InvalidOperationException("The temporary folder must be on a different drive.");

        string temp = Path.Combine(tempFolder, $"DiskParted-{letter}-{DateTime.Now:yyyyMMddHHmmss}");
        Directory.CreateDirectory(temp);
        _log($"Copying files from {root} to {temp} ...");
        Robocopy(root, temp, cancel);
        DiskOps.FormatVolume(disk, offset, "FAT32", label, 0, _log, _progress);
        StorageSnapshot.RefreshWindowsCache();
        var p = StorageSnapshot.Query().Find(disk, offset)!;
        if (p.DriveLetter != letter) DiskOps.SetLetter(disk, offset, letter, _log);
        _log($"Copying files back to {root} ...");
        Robocopy(temp, root, cancel, fat: true);
        Directory.Delete(temp, true);
        _log("Conversion finished.");
    }

    public void Robocopy(string from, string to, CancellationToken cancel, bool fat = false)
    {
        string flags = fat ? "/E /COPY:DAT /DCOPY:T /R:1 /W:1 /NP /NFL /NDL" : "/E /COPY:DAT /DCOPY:DAT /R:1 /W:1 /NP /NFL /NDL";
        int code = Proc.Run("robocopy.exe", $"{PathArg(from)} {PathArg(to)} {flags} /XD \"System Volume Information\" \"$RECYCLE.BIN\"", _log, TimeSpan.FromHours(48), cancel: cancel);
        if (code >= 8) throw new InvalidOperationException($"Copying files failed (robocopy code {code}). Nothing was deleted.");
    }

    /// <summary>A path for robocopy's command line. A trailing backslash before a closing quote would escape it.</summary>
    private static string PathArg(string path)
    {
        string t = path.TrimEnd('\\');
        return t.Length == 2 && t[1] == ':' ? t + "\\" : "\"" + t + "\"";
    }
}

/// <summary>Finds partitions that were deleted but whose data is still on the disk.</summary>
public static class PartitionRecovery
{
    public sealed record Found(long Offset, long Size, FsKind Kind, string Label);

    /// <summary>
    /// Looks for file system boot sectors inside unallocated space. A quick scan only checks the
    /// positions partitions usually start at (every 1 MB, and old cylinder-aligned positions);
    /// a full scan checks every sector.
    /// </summary>
    public static List<Found> Scan(IBlockDevice dev, IEnumerable<(long Offset, long Size)> gaps, bool full,
        IProgress<CopyProgress>? progress, CancellationToken cancel)
    {
        var found = new List<Found>();
        int ss = dev.SectorSize;
        var gapList = gaps.ToList();
        long total = gapList.Sum(g => g.Size), done = 0;
        using var buf = new AlignedBuffer(4 * 1024 * 1024);
        foreach (var (gOff, gLen) in gapList)
        {
            long gEnd = gOff + gLen;
            if (full)
            {
                long pos = gOff;
                while (pos < gEnd)
                {
                    cancel.ThrowIfCancellationRequested();
                    int n = (int)Math.Min(buf.Length, gEnd - pos);
                    n -= n % ss;
                    if (n == 0) break;
                    try { dev.Read(pos, buf.Span[..n]); } catch { pos += n; continue; }
                    long next = pos + n;
                    for (int k = 0; k < n; k += ss)
                    {
                        var s = buf.Span.Slice(k, ss);
                        if (s[510] != 0x55 || s[511] != 0xAA) continue;
                        if (Check(s, pos + k, gEnd) is { } f) { found.Add(f); next = Units.AlignUp(f.Offset + f.Size, ss); break; }
                    }
                    done += next - pos;
                    pos = next;
                    progress?.Report(new CopyProgress(Math.Min(done, total), total, 0));
                }
            }
            else
            {
                var candidates = new SortedSet<long>();
                for (long p = Units.AlignUp(gOff); p < gEnd; p += Units.MiB) candidates.Add(p);
                const long cyl = 255L * 63 * 512;
                for (long p = (gOff / cyl) * cyl; p < gEnd; p += cyl) { if (p + 63 * 512 >= gOff) candidates.Add(p + 63 * 512); }
                candidates.Add(gOff);
                long skipUntil = 0;
                foreach (long c in candidates)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (c < skipUntil || c >= gEnd || c % ss != 0) continue;
                    var s = buf.Span[..ss];
                    try { dev.Read(c, s); } catch { continue; }
                    if (Check(s, c, gEnd) is { } f) { found.Add(f); skipUntil = f.Offset + f.Size; }
                    progress?.Report(new CopyProgress(done + (c - gOff), total, 0));
                }
                done += gLen;
            }
        }
        progress?.Report(new CopyProgress(total, total, 0));
        return found;
    }

    private static Found? Check(ReadOnlySpan<byte> s, long offset, long gapEnd)
    {
        var kind = BootSector.Detect(s);
        if (kind is not (FsKind.Ntfs or FsKind.Fat32 or FsKind.ExFat or FsKind.Fat16)) return null;
        long size = BootSector.VolumeBytes(s);
        if (size < Units.MiB || offset + size > gapEnd) return null;
        string label = kind == FsKind.Fat32 ? System.Text.Encoding.ASCII.GetString(s.Slice(0x47, 11)).Trim() : "";
        return new Found(offset, size, kind, label is "NO NAME" ? "" : label);
    }

    /// <summary>Adds a partition table entry for a found partition.</summary>
    public static void Recover(int diskNumber, Found f, Action<string> log)
    {
        var snap = StorageSnapshot.Query();
        var disk = snap.Disk(diskNumber);
        using var dev = new RawDiskDevice(diskNumber, disk.LogicalSectorSize);
        var layout = DriveLayout.Read(dev.Handle);
        foreach (int i in layout.UsedIndices())
        {
            long s = layout.GetStart(i), e = s + layout.GetLength(i);
            if (layout.IsMbr && DriveLayout.IsExtendedType(layout.GetMbrType(i))) continue;
            if (s < f.Offset + f.Size && e > f.Offset) throw new InvalidOperationException("That space is no longer free.");
        }
        if (layout.IsGpt) layout.AddGpt(f.Offset, f.Size, PartitionTypes.BasicData, Guid.NewGuid(), "Basic data partition");
        else layout.AddMbrPrimary(f.Offset, f.Size, f.Kind == FsKind.Fat32 ? (byte)0x0C : (byte)0x07, disk.LogicalSectorSize);
        layout.Write(dev.Handle);
        StorageSnapshot.RefreshWindowsCache();
        log($"Recovered a {f.Kind} partition of {Format.Size(f.Size)} at {Format.Size(f.Offset)}.");
        try { DiskOps.SetLetter(diskNumber, f.Offset, "*", log); } catch (Exception ex) { log("Could not assign a drive letter: " + ex.Message); }
    }
}
