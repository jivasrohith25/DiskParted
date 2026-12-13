namespace DiskParted.Core;

/// <summary>A partition as the user will see it after the pending operations run.</summary>
public sealed class PartModel
{
    public long Offset { get; set; }
    public long Size { get; set; }
    public int Number { get; set; }
    public string? Guid { get; set; }
    public string Letter { get; set; } = "";
    public string FileSystem { get; set; } = "";
    public string Label { get; set; } = "";
    /// <summary>Used bytes, or -1 if unknown (no mounted volume).</summary>
    public long Used { get; set; } = -1;
    public string Kind { get; set; } = "";
    public string? GptType { get; set; }
    public int? MbrType { get; set; }
    public bool IsSystem { get; set; }
    public bool IsBoot { get; set; }
    public bool IsActive { get; set; }
    public bool IsHidden { get; set; }
    public bool IsLogical { get; set; }
    public bool IsEfi { get; set; }
    public bool IsMsr { get; set; }
    public bool IsRecovery { get; set; }
    public bool HasPageFile { get; set; }
    public string? VolumePath { get; set; }
    /// <summary>Touched by a pending operation (drawn highlighted).</summary>
    public bool Changed { get; set; }

    public long End => Offset + Size;
    public long Free => Used >= 0 ? Math.Max(0, Size - Used) : -1;
    public bool HoldsWindows => IsBoot;
    /// <summary>Windows can resize NTFS and ReFS, and empty partitions this app just created or wiped.</summary>
    public bool CanResizeFs => FileSystem is "NTFS" or "ReFS" || (FileSystem == "" && Changed);
    public bool CanMoveFs => FileSystem is "NTFS" or "FAT32" or "FAT" or "exFAT" or "" or "RAW";
    public string FileSystemText => FileSystem != "" ? FileSystem : Changed ? "Unformatted" : IsMsr ? "" : "Other";

    public string Name =>
        Letter != "" ? $"{(Label != "" ? Label + " " : "")}({Letter}:)" :
        Label != "" ? Label :
        IsEfi ? "EFI System" : IsMsr ? "MSR" : IsRecovery ? "Recovery" : Number > 0 ? $"Partition {Number}" : "*";

    public PartModel Clone() => (PartModel)MemberwiseClone();
}

public sealed record Seg(long Offset, long Size, PartModel? Part)
{
    public bool IsFree => Part == null;
    public long End => Offset + Size;
}

public sealed class DiskModel
{
    public int Number { get; set; }
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public string Style { get; set; } = "";
    public int SectorSize { get; set; } = 512;
    public string? BusType { get; set; }
    public string? MediaType { get; set; }
    public string? Health { get; set; }
    public bool IsOffline { get; set; }
    public bool IsReadOnly { get; set; }
    public bool IsVirtual { get; set; }
    public List<PartModel> Parts { get; set; } = new();
    /// <summary>MBR extended container range, if any.</summary>
    public long ExtendedStart { get; set; } = -1;
    public long ExtendedEnd { get; set; } = -1;

    public bool IsGpt => Style == "GPT";
    public bool IsMbr => Style == "MBR";
    public bool IsRaw => !IsGpt && !IsMbr;
    public bool HasWindows => Parts.Any(p => p.IsBoot || p.IsSystem);
    public long UsableStart => StorageSnapshot.MiB;
    public long UsableEnd => Size - (IsGpt ? StorageSnapshot.MiB : 0);

    public IEnumerable<PartModel> Ordered => Parts.OrderBy(p => p.Offset);

    public List<Seg> Segments()
    {
        var list = new List<Seg>();
        if (IsRaw) { list.Add(new Seg(0, Size, null)); return list; }
        long pos = UsableStart;
        foreach (var p in Ordered)
        {
            if (p.Offset - pos >= StorageSnapshot.MiB) list.Add(new Seg(pos, p.Offset - pos, null));
            list.Add(new Seg(p.Offset, p.Size, p));
            pos = Math.Max(pos, p.End);
        }
        if (UsableEnd - pos >= StorageSnapshot.MiB) list.Add(new Seg(pos, UsableEnd - pos, null));
        return list;
    }

    public PartModel? At(long offset) => Parts.FirstOrDefault(p => p.Offset == offset);

    public PartModel Get(long offset) => At(offset)
        ?? throw new OpException($"No partition at {Format.Size(offset)} on disk {Number} (an earlier pending operation may have changed it).");

    /// <summary>Free space directly left and right of a partition (0 if none).</summary>
    public (long left, long right) FreeAround(PartModel p)
    {
        var segs = Segments();
        int i = segs.FindIndex(s => s.Part == p);
        long l = i > 0 && segs[i - 1].IsFree ? segs[i - 1].Size : 0;
        long r = i >= 0 && i + 1 < segs.Count && segs[i + 1].IsFree ? segs[i + 1].Size : 0;
        return (l, r);
    }

    /// <summary>True if [start, end) is inside the usable area and overlaps no partition except <paramref name="except"/>.</summary>
    public bool IsFree(long start, long end, PartModel? except = null) =>
        start >= UsableStart && end <= UsableEnd && Parts.All(p => p == except || p.End <= start || p.Offset >= end);

    public DiskModel Clone()
    {
        var d = (DiskModel)MemberwiseClone();
        d.Parts = Parts.Select(p => p.Clone()).ToList();
        return d;
    }

    public override string ToString() => $"Disk {Number}: {Name} ({Format.Size(Size)}, {(IsRaw ? "Not initialized" : Style)})";
}

public sealed class World
{
    public List<DiskModel> Disks { get; set; } = new();

    public DiskModel Disk(int n) => Disks.FirstOrDefault(d => d.Number == n) ?? throw new OpException($"Disk {n} is not connected.");

    public World Clone() => new() { Disks = Disks.Select(d => d.Clone()).ToList() };

    public static World FromSnapshot(StorageSnapshot snap)
    {
        var w = new World();
        foreach (var d in snap.Disks.OrderBy(d => d.Number))
        {
            var dm = new DiskModel
            {
                Number = d.Number,
                Name = d.FriendlyName,
                Size = d.Size,
                Style = d.IsGpt ? "GPT" : d.IsMbr ? "MBR" : "RAW",
                SectorSize = d.LogicalSectorSize > 0 ? d.LogicalSectorSize : 512,
                BusType = d.BusType,
                MediaType = d.MediaType,
                Health = d.HealthStatus,
                IsOffline = d.IsOffline,
                IsReadOnly = d.IsReadOnly,
                IsVirtual = d.IsVirtual,
            };
            foreach (var p in snap.PartitionsOn(d.Number))
            {
                if (p.IsExtendedContainer) { dm.ExtendedStart = p.Offset; dm.ExtendedEnd = p.End; continue; }
                var v = snap.VolumeOf(p);
                dm.Parts.Add(new PartModel
                {
                    Offset = p.Offset,
                    Size = p.Size,
                    Number = p.PartitionNumber,
                    Guid = p.Guid,
                    Letter = p.DriveLetter,
                    FileSystem = !string.IsNullOrEmpty(v?.FileSystem) ? v!.FileSystem! : p.ProbedFileSystem ?? "",
                    Label = v?.FileSystemLabel ?? "",
                    Used = v is { Size: > 0 } ? v.Used : -1,
                    Kind = p.KindName,
                    GptType = p.GptType,
                    MbrType = p.MbrType,
                    IsSystem = p.IsSystem,
                    IsBoot = p.IsBoot,
                    IsActive = p.IsActive,
                    IsHidden = p.IsHidden,
                    IsLogical = p.IsLogical,
                    IsEfi = p.IsEfi,
                    IsMsr = p.IsMsr,
                    IsRecovery = p.IsRecovery,
                    HasPageFile = p.DriveLetter != "" && snap.PageFiles.Any(f => Safety.IsOnDrive(f, p.DriveLetter)),
                    VolumePath = p.VolumePath,
                });
            }
            w.Disks.Add(dm);
        }
        return w;
    }

    /// <summary>A fingerprint of every disk's layout, to detect changes made outside the app.</summary>
    public string Fingerprint() => string.Join(";", Disks.Select(d =>
        $"{d.Number}:{d.Size}:{d.Style}:" + string.Join(",", d.Ordered.Select(p => $"{p.Offset}+{p.Size}"))));
}

/// <summary>A pending operation that cannot be done on the layout as it will be at that point.</summary>
public sealed class OpException(string message) : Exception(message);

public static class Units
{
    public const long MiB = 1024 * 1024;
    public static long AlignDown(long v, long a = MiB) => v / a * a;
    public static long AlignUp(long v, long a = MiB) => (v + a - 1) / a * a;
}
