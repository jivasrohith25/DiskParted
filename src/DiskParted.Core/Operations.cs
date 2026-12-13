namespace DiskParted.Core;

public sealed class ExecContext
{
    public required Action<string> Log { get; init; }
    public IProgress<CopyProgress>? Progress { get; init; }
    /// <summary>Asked when a drive is in use: true = force it offline.</summary>
    public Func<bool> AllowForceDismount { get; init; } = () => false;
    public CancellationToken Cancel { get; init; }
    public string JournalPath { get; init; } = MoveJournal.DefaultPath;
}

/// <summary>
/// A change the user has queued. <see cref="Apply"/> updates the preview of the disks (and throws
/// <see cref="OpException"/> if the change is impossible at that point in the list); <see cref="Execute"/>
/// does it for real.
/// </summary>
public abstract class PendingOp
{
    public abstract string Title { get; }
    /// <summary>Takes a long time and moves or copies data.</summary>
    public virtual bool IsDataMove => false;
    public abstract void Apply(World w);
    public abstract void Execute(ExecContext ctx);
    public override string ToString() => Title;

    protected static void NotWindows(PartModel p, string what)
    {
        if (p.IsBoot) throw new OpException($"Cannot {what} the partition Windows is running from.");
        if (p.IsSystem) throw new OpException($"Cannot {what} the EFI/system partition Windows booted from.");
        if (p.HasPageFile) throw new OpException($"{p.Name} holds a page file. Move it to another drive first.");
    }

    protected static void Writable(DiskModel d)
    {
        if (d.IsOffline) throw new OpException($"Disk {d.Number} is offline. Bring it online first.");
        if (d.IsReadOnly) throw new OpException($"Disk {d.Number} is read-only. Clear its read-only flag first.");
    }
}

// ======================= partition operations =======================

public sealed class CreatePartitionOp(int disk, long offset, long size, string fs, string label, string letter, int clusterSize, bool logical = false) : PendingOp
{
    public int Disk => disk; public long Offset => offset; public long Size => size;
    public override string Title => $"Create {Format.Size(size)} {(fs == "" ? "unformatted" : fs)} partition{(label != "" ? $" \"{label}\"" : "")} on disk {disk}";

    public override void Apply(World w)
    {
        var d = w.Disk(disk);
        Writable(d);
        if (d.IsRaw) throw new OpException($"Disk {disk} is not initialized. Initialize it first.");
        if (size < Units.MiB) throw new OpException("A partition must be at least 1 MB.");
        if (!d.IsFree(offset, offset + size)) throw new OpException("That space is not free.");
        if (d.IsMbr && !logical && d.Parts.Count(p => !p.IsLogical) >= (d.ExtendedStart >= 0 ? 3 : 4)) throw new OpException("This MBR disk already has 4 primary partitions. Convert it to GPT, or delete one.");
        if (d.IsMbr && (offset + size) / d.SectorSize > uint.MaxValue) throw new OpException("MBR disks cannot use space beyond 2 TB.");
        if (letter is { Length: 1 } && w.Disks.SelectMany(x => x.Parts).Any(p => p.Letter == letter)) throw new OpException($"Drive letter {letter}: is already used.");
        d.Parts.Add(new PartModel { Offset = offset, Size = size, FileSystem = fs, Label = label, Letter = letter == "*" ? "?" : letter, Used = 0, Kind = d.IsGpt ? "Basic data" : logical ? "Logical" : "Primary", IsLogical = logical, Changed = true, GptType = d.IsGpt ? PartitionTypes.BasicData.ToString("B") : null });
    }

    public override void Execute(ExecContext ctx)
    {
        var snap = StorageSnapshot.Query();
        var d = snap.Disk(disk);
        long at = DiskOps.Create(disk, offset, size, d.IsGpt ? PartitionTypes.BasicData : null, d.IsMbr ? PartitionTypes.MbrTypeFor(fs) : null, false, ctx.Log);
        if (fs != "") DiskOps.FormatVolume(disk, at, fs, label, clusterSize, ctx.Log, ctx.Progress);
        if (letter != "") DiskOps.SetLetter(disk, at, letter, ctx.Log);
    }
}

public sealed class DeletePartitionOp(int disk, long offset, bool wipe = false) : PendingOp
{
    private string _name = "";
    public override string Title => $"Delete partition {_name} on disk {disk}{(wipe ? " (and wipe its data)" : "")}";
    public override bool IsDataMove => wipe;

    public override void Apply(World w)
    {
        var d = w.Disk(disk);
        Writable(d);
        var p = d.Get(offset);
        _name = p.Name;
        NotWindows(p, "delete");
        d.Parts.Remove(p);
    }

    public override void Execute(ExecContext ctx)
    {
        if (wipe) new WipePartitionOp(disk, offset, BlockMover.WipeMethod.Zeros).Execute(ctx);
        DiskOps.Delete(disk, offset, ctx.Log);
    }
}

public sealed class FormatOp(int disk, long offset, string fs, string label, int clusterSize) : PendingOp
{
    private string _name = "";
    public override string Title => $"Format {_name} on disk {disk} as {fs}{(label != "" ? $" \"{label}\"" : "")}";

    public static readonly string[] FileSystems = { "NTFS", "FAT32", "exFAT", "ReFS" };

    public override void Apply(World w)
    {
        var d = w.Disk(disk);
        Writable(d);
        var p = d.Get(offset);
        _name = p.Name;
        NotWindows(p, "format");
        if (fs == "FAT32" && p.Size > 2L * 1024 * 1024 * 1024 * 1024) throw new OpException("FAT32 is limited to 2 TB.");
        if (fs == "FAT32" && p.Size < 33L * 1024 * 1024) throw new OpException("FAT32 needs at least 33 MB.");
        p.FileSystem = fs; p.Label = label; p.Used = 0; p.Changed = true;
    }

    public override void Execute(ExecContext ctx)
    {
        var snap = StorageSnapshot.Query();
        var p = snap.Find(disk, offset) ?? throw new InvalidOperationException("Partition not found.");
        Safety.ThrowIfBlocked(snap, p);
        DiskOps.FormatVolume(disk, offset, fs, label, clusterSize, ctx.Log, ctx.Progress);
    }
}

/// <summary>Resize and/or move a partition (also: merge unallocated space, align, extend).</summary>
public sealed class MoveResizeOp(int disk, long offset, long newOffset, long newSize) : PendingOp
{
    private string _name = "";
    private long _oldSize;
    public override bool IsDataMove => newOffset != offset;

    public override string Title =>
        newOffset == offset ? $"Resize {_name} on disk {disk} from {Format.Size(_oldSize)} to {Format.Size(newSize)}"
        : newSize == _oldSize ? $"Move {_name} on disk {disk} {(newOffset < offset ? "left" : "right")} by {Format.Size(Math.Abs(newOffset - offset))}"
        : $"Move {_name} on disk {disk} {(newOffset < offset ? "left" : "right")} by {Format.Size(Math.Abs(newOffset - offset))} and resize it to {Format.Size(newSize)}";

    public override void Apply(World w)
    {
        var d = w.Disk(disk);
        Writable(d);
        var p = d.Get(offset);
        _name = p.Name; _oldSize = p.Size;
        if (newOffset == offset && newSize == p.Size) throw new OpException("Nothing to change.");
        if (newSize < Units.MiB) throw new OpException("A partition must be at least 1 MB.");
        if (newOffset % d.SectorSize != 0 || newSize % d.SectorSize != 0) throw new OpException("Positions must be whole sectors.");
        if (!d.IsFree(newOffset, newOffset + newSize, p)) throw new OpException("The new position overlaps another partition or the end of the disk.");
        if (newSize != p.Size)
        {
            if (!p.CanResizeFs) throw new OpException($"Windows can only resize NTFS and ReFS volumes; {p.Name} is {p.FileSystem}. You can still move it, or reformat it.");
            if (newSize < p.Size && p.FileSystem == "ReFS") throw new OpException("ReFS volumes cannot be shrunk.");
            if (p.Used >= 0 && newSize < p.Used + 64 * Units.MiB) throw new OpException($"{p.Name} holds {Format.Size(p.Used)}; it cannot be shrunk below that.");
            if (newSize < p.Size && p.IsBoot && newOffset != offset) throw new OpException("The Windows partition cannot be moved.");
        }
        if (newOffset != offset)
        {
            NotWindows(p, "move");
            if (p.IsLogical) throw new OpException("Logical partitions cannot be moved.");
            if (p.IsRecovery) throw new OpException("Recovery partitions cannot be moved here (Windows tracks their position).");
            if (!p.CanMoveFs) throw new OpException($"{p.FileSystem} volumes cannot be moved.");
            // Shrink happens first (keeps the start), then the move, then any growth: the intermediate ranges must be free too.
            long cur = Math.Min(p.Size, newSize);
            if (!d.IsFree(newOffset, newOffset + cur, p)) throw new OpException("Not enough free space at the new position.");
            if (d.IsMbr && newOffset / d.SectorSize > uint.MaxValue) throw new OpException("MBR cannot address that position.");
        }
        p.Offset = newOffset; p.Size = newSize; p.Changed = true;
    }

    public override void Execute(ExecContext ctx)
    {
        long cur = _oldSize;
        if (newSize < cur)
        {
            DiskOps.Resize(disk, offset, newSize, ctx.Log, retries: 2);
            cur = newSize;
        }
        if (newOffset != offset)
        {
            var eng = new MoveEngine(ctx.Log, ctx.Progress) { JournalPath = ctx.JournalPath };
            eng.Move(disk, offset, newOffset, newSize > cur ? newSize : 0, ctx.AllowForceDismount);
        }
        else if (newSize > cur)
        {
            DiskOps.Resize(disk, offset, newSize, ctx.Log, retries: 3);
        }
    }
}

public sealed class MergePartitionsOp(int disk, long keepOffset, long mergeOffset, string folder) : PendingOp
{
    private string _keep = "", _merge = "", _mergeLetter = "", _keepLetter = "";
    private long _newStart, _newSize;
    public override bool IsDataMove => true;
    public override string Title => $"Merge {_merge} into {_keep} (its files go to {_keepLetter}:\\{folder})";

    public override void Apply(World w)
    {
        var d = w.Disk(disk);
        Writable(d);
        var keep = d.Get(keepOffset);
        var merge = d.Get(mergeOffset);
        _keep = keep.Name; _merge = merge.Name;
        if (keep.FileSystem != "NTFS") throw new OpException("The partition you keep must be NTFS (it grows).");
        NotWindows(merge, "merge away");
        if (keep.Letter is "" or "?" || merge.Letter is "" or "?") throw new OpException("Both partitions need drive letters.");
        if (merge.Used < 0) throw new OpException($"Cannot read how much {merge.Name} holds.");
        if (keep.Free < merge.Used + 256 * Units.MiB) throw new OpException($"{keep.Name} needs at least {Format.Size(merge.Used + 256 * Units.MiB)} free to take the files of {merge.Name}.");
        // Only partitions next to each other (free space between them is fine).
        long lo = Math.Min(keep.Offset, merge.Offset), hi = Math.Max(keep.End, merge.End);
        if (d.Parts.Any(p => p != keep && p != merge && p.Offset < hi && p.End > lo)) throw new OpException("The two partitions must be next to each other.");
        if (merge.Offset < keep.Offset) NotWindows(keep, "move");
        _mergeLetter = merge.Letter; _keepLetter = keep.Letter;
        _newStart = lo; _newSize = hi - lo;
        d.Parts.Remove(merge);
        keep.Offset = _newStart; keep.Size = _newSize; keep.Used += merge.Used; keep.Changed = true;
    }

    public override void Execute(ExecContext ctx)
    {
        var conv = new Converter(ctx.Log, ctx.Progress, ctx.AllowForceDismount);
        string dest = $@"{_keepLetter}:\{folder}";
        ctx.Log($"Copying the files of {_mergeLetter}: to {dest} ...");
        conv.Robocopy($@"{_mergeLetter}:\", dest, ctx.Cancel);
        DiskOps.Delete(disk, mergeOffset, ctx.Log);
        StorageSnapshot.RefreshWindowsCache();
        if (mergeOffset > keepOffset) DiskOps.Resize(disk, keepOffset, _newSize, ctx.Log, retries: 3);
        else new MoveEngine(ctx.Log, ctx.Progress) { JournalPath = ctx.JournalPath }.Move(disk, keepOffset, _newStart, _newSize, ctx.AllowForceDismount);
    }
}

public sealed class SplitPartitionOp(int disk, long offset, long firstSize, string label, string letter) : PendingOp
{
    private string _name = "", _fs = "";
    private long _second, _secondSize;
    public override string Title => $"Split {_name} into {Format.Size(firstSize)} + {Format.Size(_secondSize)}";

    public override void Apply(World w)
    {
        var d = w.Disk(disk);
        Writable(d);
        var p = d.Get(offset);
        _name = p.Name; _fs = p.FileSystem == "" ? "NTFS" : p.FileSystem;
        if (p.FileSystem is not ("NTFS" or "")) throw new OpException("Only NTFS partitions can be split (Windows can only shrink NTFS).");
        if (p.Used >= 0 && firstSize < p.Used + 64 * Units.MiB) throw new OpException($"The first part must hold the {Format.Size(p.Used)} already on {p.Name}.");
        _second = Units.AlignUp(offset + firstSize);
        _secondSize = Units.AlignDown(p.End - _second, d.SectorSize);
        if (_secondSize < Units.MiB) throw new OpException("The new partition would be too small.");
        if (d.IsMbr && d.Parts.Count(x => !x.IsLogical) >= 4) throw new OpException("This MBR disk already has 4 primary partitions.");
        p.Size = firstSize; p.Changed = true;
        d.Parts.Add(new PartModel { Offset = _second, Size = _secondSize, FileSystem = _fs, Label = label, Letter = letter == "*" ? "?" : letter, Used = 0, Kind = p.Kind, Changed = true });
    }

    public override void Execute(ExecContext ctx)
    {
        DiskOps.Resize(disk, offset, firstSize, ctx.Log, retries: 2);
        new CreatePartitionOp(disk, _second, _secondSize, _fs, label, letter, 0).Execute(ctx);
    }
}

public sealed class SetLetterOp(int disk, long offset, string letter) : PendingOp
{
    private string _name = "";
    public override string Title => letter == "" ? $"Remove the drive letter of {_name}" : $"Change the drive letter of {_name} to {letter}:";

    public override void Apply(World w)
    {
        var d = w.Disk(disk);
        var p = d.Get(offset);
        _name = p.Name;
        if (p.IsBoot) throw new OpException("The Windows drive letter cannot be changed.");
        if (letter != "" && w.Disks.SelectMany(x => x.Parts).Any(x => x != p && x.Letter == letter)) throw new OpException($"{letter}: is already used.");
        p.Letter = letter; p.Changed = true;
    }

    public override void Execute(ExecContext ctx) => DiskOps.SetLetter(disk, offset, letter, ctx.Log);
}

public sealed class SetLabelOp(int disk, long offset, string label) : PendingOp
{
    private string _name = "";
    public override string Title => $"Change the label of {_name} to \"{label}\"";

    public override void Apply(World w)
    {
        var p = w.Disk(disk).Get(offset);
        _name = p.Name;
        if (p.FileSystem == "") throw new OpException("The partition is not formatted.");
        p.Label = label; p.Changed = true;
    }

    public override void Execute(ExecContext ctx) => DiskOps.SetLabel(disk, offset, label, ctx.Log);
}

public sealed class SetActiveOp(int disk, long offset) : PendingOp
{
    private string _name = "";
    public override string Title => $"Set {_name} as the active partition";

    public override void Apply(World w)
    {
        var d = w.Disk(disk);
        if (!d.IsMbr) throw new OpException("Only MBR disks have an active partition.");
        var p = d.Get(offset);
        if (p.IsLogical) throw new OpException("Logical partitions cannot be active.");
        _name = p.Name;
        foreach (var x in d.Parts) x.IsActive = false;
        p.IsActive = true; p.Changed = true;
    }

    public override void Execute(ExecContext ctx) => DiskOps.SetActive(disk, offset, ctx.Log);
}

public sealed class HideOp(int disk, long offset, bool hide) : PendingOp
{
    private string _name = "";
    public override string Title => $"{(hide ? "Hide" : "Unhide")} {_name}";

    public override void Apply(World w)
    {
        var p = w.Disk(disk).Get(offset);
        _name = p.Name;
        if (hide) NotWindows(p, "hide");
        p.IsHidden = hide;
        if (hide) p.Letter = ""; else if (p.Letter == "") p.Letter = "?";
        p.Changed = true;
    }

    public override void Execute(ExecContext ctx) => DiskOps.SetHidden(disk, offset, hide, ctx.Log);
}

public sealed class SetTypeOp(int disk, long offset, Guid? gptType, int? mbrType) : PendingOp
{
    private string _name = "";
    public override string Title => $"Change the type of {_name} to {(gptType is { } g ? PartitionTypes.GptName(g) : $"0x{mbrType:X2} ({PartitionTypes.MbrName(mbrType ?? 0)})")}";

    public override void Apply(World w)
    {
        var d = w.Disk(disk);
        var p = d.Get(offset);
        _name = p.Name;
        NotWindows(p, "change the type of");
        if (gptType != null && !d.IsGpt) throw new OpException("GPT type on a non-GPT disk.");
        if (mbrType != null && !d.IsMbr) throw new OpException("MBR type ID on a non-MBR disk.");
        if (gptType != null) { p.GptType = gptType.Value.ToString("B"); p.Kind = PartitionTypes.GptName(gptType.Value); }
        if (mbrType != null) { p.MbrType = mbrType; p.Kind = PartitionTypes.MbrName(mbrType.Value); }
        p.Changed = true;
    }

    public override void Execute(ExecContext ctx)
    {
        if (gptType is { } g) DiskOps.SetGptType(disk, offset, g, ctx.Log);
        else DiskOps.SetMbrType(disk, offset, mbrType!.Value, ctx.Log);
    }
}

public sealed class ChangeSerialOp(int disk, long offset, ulong serial) : PendingOp
{
    private string _name = "";
    public override string Title => $"Change the serial number of {_name} to {serial:X}";

    public override void Apply(World w)
    {
        var p = w.Disk(disk).Get(offset);
        _name = p.Name;
        NotWindows(p, "change the serial number of");
        if (p.FileSystem is not ("NTFS" or "FAT32" or "FAT" or "exFAT")) throw new OpException("Only NTFS, FAT and exFAT volumes have a serial number this app can change.");
        p.Changed = true;
    }

    public override void Execute(ExecContext ctx)
    {
        var snap = StorageSnapshot.Query();
        var p = snap.Find(disk, offset) ?? throw new InvalidOperationException("Partition not found.");
        Safety.ThrowIfBlocked(snap, p);
        var d = snap.Disk(disk);
        using (var dev = new RawDiskDevice(disk, d.LogicalSectorSize))
        using (VolumeLock.ForPartition(p, ctx.AllowForceDismount, ctx.Log))
            BootSector.SetSerial(dev, p.Offset, p.Size, serial);
        StorageSnapshot.RefreshWindowsCache();
        ctx.Log("Serial number changed.");
    }
}

public sealed class WipePartitionOp(int disk, long offset, BlockMover.WipeMethod method) : PendingOp
{
    private string _name = "";
    public override bool IsDataMove => true;
    public override string Title => $"Wipe {_name} ({MethodName(method)})";

    public static string MethodName(BlockMover.WipeMethod m) => m switch
    {
        BlockMover.WipeMethod.Zeros => "fill with zeros, 1 pass",
        BlockMover.WipeMethod.Random => "random data, 1 pass",
        BlockMover.WipeMethod.ThreePass => "3 passes, DoD 5220.22-M style",
        _ => "7 passes",
    };

    public override void Apply(World w)
    {
        var d = w.Disk(disk);
        Writable(d);
        var p = d.Get(offset);
        _name = p.Name;
        NotWindows(p, "wipe");
        p.FileSystem = ""; p.Label = ""; p.Used = -1; p.Changed = true;
    }

    public override void Execute(ExecContext ctx)
    {
        var snap = StorageSnapshot.Query();
        var p = snap.Find(disk, offset) ?? throw new InvalidOperationException("Partition not found.");
        Safety.ThrowIfBlocked(snap, p);
        var d = snap.Disk(disk);
        ctx.Log($"Wiping {Format.Size(p.Size)} ({MethodName(method)}) ...");
        using (var dev = new RawDiskDevice(disk, d.LogicalSectorSize))
        using (VolumeLock.ForPartition(p, ctx.AllowForceDismount, ctx.Log))
            BlockMover.Wipe(dev, p.Offset, p.Size, method, ctx.Progress, ctx.Cancel);
        StorageSnapshot.RefreshWindowsCache();
        ctx.Log("Wipe finished.");
    }
}

public sealed class ConvertFsOp(int disk, long offset, string toFs, string tempFolder) : PendingOp
{
    private string _name = "", _letter = "", _label = "";
    public override bool IsDataMove => toFs == "FAT32";
    public override string Title => $"Convert {_name} to {toFs} without losing data";

    public override void Apply(World w)
    {
        var p = w.Disk(disk).Get(offset);
        _name = p.Name; _letter = p.Letter; _label = p.Label;
        NotWindows(p, "convert");
        if (p.Letter is "" or "?") throw new OpException("The partition needs a drive letter.");
        if (toFs == "NTFS" && p.FileSystem is not ("FAT32" or "FAT")) throw new OpException("Only FAT/FAT32 can be converted to NTFS.");
        if (toFs == "FAT32" && p.FileSystem != "NTFS") throw new OpException("Only NTFS can be converted to FAT32.");
        if (toFs == "FAT32" && p.Size > 2L * 1024 * 1024 * 1024 * 1024) throw new OpException("FAT32 is limited to 2 TB.");
        if (toFs == "FAT32" && string.IsNullOrEmpty(tempFolder)) throw new OpException("Pick a folder on another drive to hold the files during the conversion.");
        p.FileSystem = toFs; p.Changed = true;
    }

    public override void Execute(ExecContext ctx)
    {
        var conv = new Converter(ctx.Log, ctx.Progress, ctx.AllowForceDismount);
        if (toFs == "NTFS") conv.FatToNtfs(_letter, _label);
        else conv.NtfsToFat32(disk, offset, _letter, _label.Length > 11 ? _label[..11] : _label, tempFolder, ctx.Cancel);
    }
}

public sealed class ClonePartitionOp(int srcDisk, long srcOffset, int dstDisk, long dstOffset, long dstSize, bool usedOnly) : PendingOp
{
    private string _name = "";
    public override bool IsDataMove => true;
    public override string Title => $"Copy {_name} to disk {dstDisk} at {Format.Size(dstOffset)} ({Format.Size(dstSize)})";

    public override void Apply(World w)
    {
        var sd = w.Disk(srcDisk);
        var p = sd.Get(srcOffset);
        _name = p.Name;
        var dd = w.Disk(dstDisk);
        Writable(dd);
        if (dd.IsRaw) throw new OpException($"Disk {dstDisk} is not initialized.");
        if (dd.SectorSize != sd.SectorSize) throw new OpException("The target disk uses a different sector size.");
        if (dstSize < p.Size) throw new OpException($"The target space must be at least {Format.Size(p.Size)}.");
        if (!dd.IsFree(dstOffset, dstOffset + dstSize)) throw new OpException("The target space is not free.");
        if (dstSize != p.Size && p.FileSystem != "NTFS") throw new OpException("Only NTFS copies can be made larger than the original.");
        var copy = p.Clone();
        copy.Offset = dstOffset; copy.Size = dstSize; copy.Letter = "?"; copy.IsBoot = copy.IsSystem = copy.IsActive = false; copy.HasPageFile = false; copy.Changed = true; copy.Guid = null;
        dd.Parts.Add(copy);
    }

    public override void Execute(ExecContext ctx) =>
        new Cloner(ctx.Log, ctx.Progress, ctx.Cancel).ClonePartition(srcDisk, srcOffset, dstDisk, dstOffset, dstSize, usedOnly);
}

public sealed class CloneDiskOp(int srcDisk, int dstDisk, bool usedOnly, bool growLast) : PendingOp
{
    private long _growOffset = -1;
    private bool _bootable;
    private List<Cloner.Mapping> _map = new();
    public override bool IsDataMove => true;
    public override string Title => $"Copy disk {srcDisk} to disk {dstDisk}{(growLast && _growOffset >= 0 ? " and enlarge the last partition" : "")}{(_bootable ? " (bootable)" : "")}";

    public override void Apply(World w)
    {
        var sd = w.Disk(srcDisk);
        var dd = w.Disk(dstDisk);
        if (srcDisk == dstDisk) throw new OpException("Pick two different disks.");
        if (dd.HasWindows) throw new OpException($"Disk {dstDisk} holds the running Windows; it cannot be overwritten.");
        if (dd.IsReadOnly) throw new OpException($"Disk {dstDisk} is read-only.");
        if (sd.IsRaw) throw new OpException($"Disk {srcDisk} has no partitions to copy.");
        if (sd.SectorSize != dd.SectorSize) throw new OpException("The disks use different sector sizes.");
        long end = sd.Parts.Count == 0 ? 0 : sd.Parts.Max(p => p.End);
        if (end > dd.UsableEnd) throw new OpException($"Disk {dstDisk} is too small: the partitions of disk {srcDisk} reach {Format.Size(end)}. Shrink the last partition of disk {srcDisk} first.");
        _map = sd.Ordered.Select(p => new Cloner.Mapping(p.Offset, p.Offset, p.Size)).ToList();
        _bootable = sd.HasWindows && sd.IsGpt;
        var last = sd.Ordered.LastOrDefault();
        _growOffset = growLast && last is { FileSystem: "NTFS", IsRecovery: false } && dd.UsableEnd - last.End >= Units.MiB ? last.Offset : -1;
        dd.Style = sd.Style;
        dd.Parts = sd.Parts.Select(p =>
        {
            var c = p.Clone();
            c.Letter = c.Letter == "" ? "" : "?"; c.IsBoot = c.IsSystem = false; c.HasPageFile = false; c.Changed = true; c.Guid = null;
            return c;
        }).ToList();
        if (_growOffset >= 0) { var g = dd.Parts.First(p => p.Offset == _growOffset); g.Size = Units.AlignDown(dd.UsableEnd - g.Offset); }
    }

    public override void Execute(ExecContext ctx) =>
        new Cloner(ctx.Log, ctx.Progress, ctx.Cancel).CloneDisk(srcDisk, dstDisk, _map, usedOnly, _growOffset, _bootable);
}

public sealed class MigrateOsOp(int dstDisk, bool usedOnly, Cloner.MigrationPlan plan) : PendingOp
{
    public override bool IsDataMove => true;
    public override string Title => $"Migrate Windows to disk {dstDisk}";

    public override void Apply(World w)
    {
        if (plan.Error != null) throw new OpException(plan.Error);
        var sd = w.Disk(plan.SourceDisk);
        var dd = w.Disk(dstDisk);
        if (dd.HasWindows) throw new OpException("The target holds the running Windows.");
        if (dd.IsReadOnly) throw new OpException($"Disk {dstDisk} is read-only.");
        dd.Style = "GPT";
        dd.Parts = plan.Map.Select(m =>
        {
            var src = sd.Get(m.SrcOffset);
            var c = src.Clone();
            c.Offset = m.DstOffset; c.Letter = ""; c.IsBoot = c.IsSystem = false; c.HasPageFile = false; c.Changed = true; c.Guid = null;
            return c;
        }).ToList();
        var win = dd.Parts.First(p => p.Offset == plan.WindowsDstOffset);
        long next = dd.Parts.Where(p => p.Offset > win.Offset).Select(p => p.Offset).DefaultIfEmpty(dd.UsableEnd).Min();
        win.Size = Units.AlignDown(next - win.Offset);
        win.Label = win.Label == "" ? "Windows (copy)" : win.Label;
    }

    public override void Execute(ExecContext ctx) => new Cloner(ctx.Log, ctx.Progress, ctx.Cancel).MigrateOs(dstDisk, usedOnly);
}

public sealed class RecoverPartitionOp(int disk, PartitionRecovery.Found found) : PendingOp
{
    public override string Title => $"Recover the lost {found.Kind} partition at {Format.Size(found.Offset)} ({Format.Size(found.Size)}) on disk {disk}";

    public override void Apply(World w)
    {
        var d = w.Disk(disk);
        Writable(d);
        if (!d.Parts.All(p => p.End <= found.Offset || p.Offset >= found.Offset + found.Size)) throw new OpException("That space is no longer free.");
        if (d.IsMbr && d.Parts.Count(p => !p.IsLogical) >= 4) throw new OpException("No free primary slot on this MBR disk.");
        d.Parts.Add(new PartModel
        {
            Offset = found.Offset, Size = found.Size, FileSystem = found.Kind switch { FsKind.Ntfs => "NTFS", FsKind.Fat32 => "FAT32", FsKind.ExFat => "exFAT", _ => "FAT" },
            Label = found.Label, Letter = "?", Kind = "Recovered", Changed = true,
        });
    }

    public override void Execute(ExecContext ctx) => PartitionRecovery.Recover(disk, found, ctx.Log);
}

// ======================= disk operations =======================

public sealed class InitializeDiskOp(int disk, string style) : PendingOp
{
    public override string Title => $"Initialize disk {disk} as {style}";

    public override void Apply(World w)
    {
        var d = w.Disk(disk);
        Writable(d);
        if (!d.IsRaw) throw new OpException($"Disk {disk} is already initialized.");
        d.Style = style;
    }

    public override void Execute(ExecContext ctx) => DiskOps.Initialize(disk, style, ctx.Log);
}

public sealed class DeleteAllPartitionsOp(int disk) : PendingOp
{
    private string _style = "GPT";
    public override string Title => $"Delete all partitions on disk {disk}";

    public override void Apply(World w)
    {
        var d = w.Disk(disk);
        Writable(d);
        if (d.HasWindows) throw new OpException($"Disk {disk} holds the running Windows.");
        _style = d.IsMbr ? "MBR" : "GPT";
        d.Parts.Clear();
        if (d.IsRaw) d.Style = _style;
    }

    public override void Execute(ExecContext ctx)
    {
        var snap = StorageSnapshot.Query();
        foreach (var p in snap.PartitionsOn(disk).Where(p => !p.IsExtendedContainer)) Safety.ThrowIfBlocked(snap, p);
        DiskOps.DeleteAll(disk, _style, ctx.Log);
    }
}

public sealed class WipeDiskOp(int disk, BlockMover.WipeMethod method) : PendingOp
{
    public override bool IsDataMove => true;
    public override string Title => $"Wipe all of disk {disk} ({WipePartitionOp.MethodName(method)})";

    public override void Apply(World w)
    {
        var d = w.Disk(disk);
        if (d.HasWindows) throw new OpException($"Disk {disk} holds the running Windows.");
        if (d.IsReadOnly) throw new OpException($"Disk {disk} is read-only.");
        d.Parts.Clear();
        d.Style = "RAW";
    }

    public override void Execute(ExecContext ctx)
    {
        var snap = StorageSnapshot.Query();
        var d = snap.Disk(disk);
        foreach (var p in snap.PartitionsOn(disk).Where(p => !p.IsExtendedContainer)) Safety.ThrowIfBlocked(snap, p);
        // Removing the partitions first means no sector belongs to a mounted volume, so Windows lets us write anywhere.
        if (d.IsOffline) DiskOps.SetDiskOffline(disk, false, ctx.Log);
        PowerShell.Run($"$ErrorActionPreference='Stop'\n$d = Get-Disk -Number {disk}\nif (\"$($d.PartitionStyle)\" -ne 'RAW') {{ Clear-Disk -Number {disk} -RemoveData -RemoveOEM -Confirm:$false }}\nUpdate-HostStorageCache");
        ctx.Log($"Wiping {Format.Size(d.Size)} ({WipePartitionOp.MethodName(method)}) ...");
        using (var dev = new RawDiskDevice(disk, d.LogicalSectorSize))
            BlockMover.Wipe(dev, 0, d.Size - d.Size % d.LogicalSectorSize, method, ctx.Progress, ctx.Cancel);
        StorageSnapshot.RefreshWindowsCache();
        ctx.Log("Disk wiped. It is now uninitialized.");
    }
}

public sealed class ConvertDiskStyleOp(int disk, bool toGpt) : PendingOp
{
    private bool _system;
    public override string Title => $"Convert disk {disk} to {(toGpt ? "GPT" : "MBR")}{(_system ? " (system disk, using MBR2GPT)" : "")}";

    public override void Apply(World w)
    {
        var d = w.Disk(disk);
        Writable(d);
        if (toGpt && !d.IsMbr) throw new OpException($"Disk {disk} is not MBR.");
        if (!toGpt && !d.IsGpt) throw new OpException($"Disk {disk} is not GPT.");
        _system = d.HasWindows;
        if (_system && !toGpt) throw new OpException("The Windows disk cannot be converted to MBR.");
        if (d.Parts.Any(p => p.Changed)) throw new OpException("Apply the other changes to this disk first, then convert it.");
        if (!toGpt && d.Parts.Count(p => !p.IsMsr) > 4) throw new OpException("An MBR disk can hold at most 4 partitions this way.");
        d.Style = toGpt ? "GPT" : "MBR";
        if (!toGpt) d.Parts.RemoveAll(p => p.IsMsr);
        foreach (var p in d.Parts) { p.IsLogical = false; p.Changed = true; }
    }

    public override void Execute(ExecContext ctx)
    {
        var conv = new Converter(ctx.Log, ctx.Progress, ctx.AllowForceDismount);
        if (_system) conv.ConvertSystemDiskToGpt(disk);
        else conv.ConvertDataDisk(disk, toGpt);
    }
}

public sealed class DiskOnlineOp(int disk, bool? offline, bool? readOnly) : PendingOp
{
    public override string Title => offline is { } o ? $"Set disk {disk} {(o ? "offline" : "online")}" : $"Set disk {disk} {(readOnly == true ? "read-only" : "writable")}";

    public override void Apply(World w)
    {
        var d = w.Disk(disk);
        if (offline == true && d.HasWindows) throw new OpException("The Windows disk cannot be taken offline.");
        if (offline is { } o) d.IsOffline = o;
        if (readOnly is { } r) { if (r && d.HasWindows) throw new OpException("The Windows disk cannot be made read-only."); d.IsReadOnly = r; }
    }

    public override void Execute(ExecContext ctx)
    {
        if (offline is { } o) DiskOps.SetDiskOffline(disk, o, ctx.Log);
        if (readOnly is { } r) DiskOps.SetDiskReadOnly(disk, r, ctx.Log);
    }
}

/// <summary>Runs a list of pending operations against the real disks.</summary>
public static class Executor
{
    /// <summary>Rebuilds the preview from the real disks plus the operations; returns the error of the first impossible one.</summary>
    public static (World world, int failedAt, string? error) Simulate(World baseWorld, IReadOnlyList<PendingOp> ops)
    {
        var w = baseWorld.Clone();
        for (int i = 0; i < ops.Count; i++)
        {
            try { ops[i].Apply(w); }
            catch (OpException ex) { return (w, i, ex.Message); }
        }
        return (w, -1, null);
    }

    public static void Run(World baseWorld, IReadOnlyList<PendingOp> ops, ExecContext ctx, Action<int, PendingOp>? onStart = null)
    {
        var now = World.FromSnapshot(StorageSnapshot.Query());
        if (now.Fingerprint() != baseWorld.Fingerprint())
            throw new InvalidOperationException("The disks changed since the list was made (another program or a USB drive?). Refresh, check the list and apply again. Nothing was changed.");
        var (_, failedAt, error) = Simulate(baseWorld, ops);
        if (error != null) throw new InvalidOperationException($"Operation {failedAt + 1} cannot run: {error}");

        Native.SetThreadExecutionState(Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED);
        try
        {
            for (int i = 0; i < ops.Count; i++)
            {
                ctx.Cancel.ThrowIfCancellationRequested();
                onStart?.Invoke(i, ops[i]);
                ctx.Log($"--- {i + 1}/{ops.Count}: {ops[i].Title}");
                // Re-run the simulation up to this op so it captures the names/positions it expects.
                var w = baseWorld.Clone();
                for (int k = 0; k < i; k++) ops[k].Apply(w);
                ops[i].Apply(w.Clone());
                ops[i].Execute(ctx);
                StorageSnapshot.RefreshWindowsCache();
            }
        }
        finally { Native.SetThreadExecutionState(Native.ES_CONTINUOUS); }
    }
}
