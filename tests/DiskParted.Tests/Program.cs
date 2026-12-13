using System.Buffers.Binary;
using DiskParted.Core;
using DiskParted.Tests;

// Unit tests run against disk image files and in-memory models, never a real disk.
// Commands:
//   (no args)                 run the unit tests
//   plan <letter>             read-only: print the layout around a drive letter
//   vhd-suite <dir>           ADMIN: run every operation on throwaway virtual disks created in <dir>
//   vhd-move <file.vhdx>      ADMIN: legacy practice move of the "Practice" partition on a virtual disk

if (args is ["plan", var letter])
{
    var snap = StorageSnapshot.Query();
    var target = snap.Partitions.First(p => p.DriveLetter.Equals(letter, StringComparison.OrdinalIgnoreCase));
    var disk = snap.Disk(target.DiskNumber);
    Console.WriteLine(disk);
    foreach (var seg in snap.Segments(disk))
        Console.WriteLine($"  {seg.Offset,18:N0}  {Format.Size(seg.Size),10}  {(seg.IsFree ? "UNALLOCATED" : seg.Partition!.Describe(seg.Volume) + "  " + seg.Partition.KindName)}");
    Console.WriteLine();
    foreach (var b in Safety.OfflineBlockers(snap, target)) Console.WriteLine("Cannot take offline: " + b);
    return 0;
}
if (args is ["vhd-suite", var suiteDir]) return VhdSuite.Run(suiteDir);
if (args is ["vhd-move", var vhdPath]) return VhdSuite.LegacyMove(vhdPath);

int failed = 0;
void Test(string name, Action body)
{
    try { body(); Console.WriteLine($"PASS  {name}"); }
    catch (Exception ex) { failed++; Console.WriteLine($"FAIL  {name}: {ex.Message}"); }
}
void Assert(bool cond, string msg) { if (!cond) throw new Exception(msg); }
void Throws<T>(Action a, string msg) where T : Exception
{
    try { a(); } catch (T) { return; }
    throw new Exception(msg);
}

string dir = Path.Combine(Path.GetTempPath(), "DiskPartedTests");
Directory.CreateDirectory(dir);
const int MiB = 1024 * 1024;
const int Sector = 512;

// ============================================================ block moves

// Image of random bytes. The partition is [oldStart, oldStart+len); everything outside the moved range must not change.
(string path, byte[] before) MakeImage(int imageLen, int seed)
{
    var image = new byte[imageLen];
    new Random(seed).NextBytes(image);
    string path = Path.Combine(dir, $"img{seed}.bin");
    File.WriteAllBytes(path, image);
    return (path, image);
}

void CheckMoved(string path, byte[] before, long oldStart, long newStart, int len)
{
    var after = File.ReadAllBytes(path);
    Assert(after.AsSpan((int)newStart, len).SequenceEqual(before.AsSpan((int)oldStart, len)), "moved data differs from original");
    long lo = Math.Min(oldStart, newStart), hi = Math.Max(oldStart, newStart) + len;
    Assert(after.AsSpan(0, (int)lo).SequenceEqual(before.AsSpan(0, (int)lo)), "data before the moved range was touched");
    Assert(after.AsSpan((int)hi).SequenceEqual(before.AsSpan((int)hi)), "data after the moved range was touched");
}

MoveJournal NewJournal(long oldStart, long newStart, int len, int chunk) => new()
{
    OldStart = oldStart, NewStart = newStart, Length = len, ChunkSize = chunk, SectorSize = Sector, Phase = MovePhase.Copying,
};

foreach (var (oldS, newS, len, label) in new[]
{
    (20L * MiB, 5L * MiB, 30 * MiB + 7 * Sector, "left, overlapping, odd tail"),
    (3L * MiB, 2L * MiB, 20 * MiB, "left, shift smaller than a chunk"),
    (5L * MiB, 20L * MiB, 30 * MiB + 7 * Sector, "right, overlapping, odd tail"),
    (2L * MiB, 3L * MiB, 20 * MiB, "right, shift smaller than a chunk"),
    (2L * MiB, 40L * MiB, 10 * MiB, "right, no overlap"),
})
{
    Test($"move {label}", () =>
    {
        var (path, before) = MakeImage(64 * MiB, (int)(oldS + newS) / MiB + len);
        var j = NewJournal(oldS, newS, len, BlockMover.ChooseChunk(newS - oldS, Sector));
        using (var dev = new FileBlockDevice(path)) BlockMover.Move(dev, j, _ => { });
        CheckMoved(path, before, oldS, newS, len);
        Assert(j.CopiedBytes == len, "journal not at end");
    });
}

Test("chunk larger than shift is refused", () =>
{
    var (path, _) = MakeImage(16 * MiB, 3);
    var j = NewJournal(3 * MiB, 2 * MiB, 4 * MiB, 2 * MiB);
    using var dev = new FileBlockDevice(path);
    Throws<InvalidOperationException>(() => BlockMover.Move(dev, j, _ => { }), "expected refusal");
});

// Crash simulation: the device dies after N writes, the last one torn (half written). Only what reached the journal survives.
foreach (bool right in new[] { false, true })
foreach (var (crashAfter, shiftMiB, label) in new[] { (5, 1, "tiny shift"), (10, 3, "small shift"), (2, 17, "shift > 16 MiB chunk"), (1, 2, "first write") })
{
    Test($"crash after {crashAfter} writes then resume, moving {(right ? "right" : "left")} ({label})", () =>
    {
        int len = 48 * MiB + 3 * Sector;
        long a = 2 * MiB, b = a + shiftMiB * (long)MiB;
        long oldStart = right ? a : b, newStart = right ? b : a;
        var (path, before) = MakeImage((int)(b + len + 4 * MiB), 100 + crashAfter + (right ? 50 : 0));
        string journalPath = Path.Combine(dir, $"j{crashAfter}{right}.json");
        var j = NewJournal(oldStart, newStart, len, BlockMover.ChooseChunk(newStart - oldStart, Sector));
        j.Save(journalPath);
        bool crashed = false;
        using (var dev = new CrashingDevice(new FileBlockDevice(path), crashAfter))
        {
            try { BlockMover.Move(dev, j, jj => jj.Save(journalPath)); }
            catch (SimulatedCrash) { crashed = true; }
        }
        Assert(crashed, "crash did not happen");
        var resumed = MoveJournal.Load(journalPath)!;
        using (var dev = new FileBlockDevice(path)) BlockMover.Move(dev, resumed, jj => jj.Save(journalPath));
        CheckMoved(path, before, oldStart, newStart, len);
    });
}

Test("verification catches a bad write", () =>
{
    var (path, _) = MakeImage(20 * MiB, 7);
    var j = NewJournal(8 * MiB, 2 * MiB, 8 * MiB, BlockMover.ChooseChunk(6 * MiB, Sector));
    using var dev = new CorruptingDevice(new FileBlockDevice(path));
    Throws<IOException>(() => BlockMover.Move(dev, j, _ => { }), "corruption not detected");
});

Test("version 1 journals load as GPT moves that grow afterwards", () =>
{
    string p = Path.Combine(dir, "v1.json");
    File.WriteAllText(p, """{ "Version": 1, "OldStart": 100, "NewStart": 50, "Length": 10, "Phase": 0 }""");
    var j = MoveJournal.Load(p)!;
    Assert(j.IsGpt && j.ResizeAfter == -1, "v1 defaults");
});

Test("copy between devices and wipe", () =>
{
    var (path, before) = MakeImage(8 * MiB, 9);
    using (var dev = new FileBlockDevice(path))
    {
        BlockMover.Copy(dev, 0, dev, 4 * MiB, 2 * MiB);
        BlockMover.Wipe(dev, 6 * MiB, MiB, BlockMover.WipeMethod.ThreePass);
    }
    var after = File.ReadAllBytes(path);
    Assert(after.AsSpan(4 * MiB, 2 * MiB).SequenceEqual(before.AsSpan(0, 2 * MiB)), "copy");
    Assert(!after.AsSpan(6 * MiB, MiB).SequenceEqual(before.AsSpan(6 * MiB, MiB)), "wipe changed nothing");
    Assert(after.AsSpan(7 * MiB).SequenceEqual(before.AsSpan(7 * MiB)), "wipe overran");
});

Test("surface scan reports unreadable sectors", () =>
{
    var (path, _) = MakeImage(4 * MiB, 10);
    using var dev = new BadSectorDevice(new FileBlockDevice(path), 3 * MiB + 5 * Sector);
    var bad = BlockMover.SurfaceScan(dev, 0, 4 * MiB);
    Assert(bad.Count == 1 && bad[0] == 3 * MiB + 5 * Sector, $"found {string.Join(",", bad)}");
});

// ============================================================ boot sectors

byte[] NtfsBoot(long totalSectors, uint hidden)
{
    var s = new byte[Sector];
    s[0] = 0xEB; "NTFS    "u8.CopyTo(s.AsSpan(3));
    BinaryPrimitives.WriteUInt16LittleEndian(s.AsSpan(0x0B), Sector);
    s[0x0D] = 8;
    BinaryPrimitives.WriteUInt32LittleEndian(s.AsSpan(0x1C), hidden);
    BinaryPrimitives.WriteInt64LittleEndian(s.AsSpan(0x28), totalSectors);
    BinaryPrimitives.WriteUInt64LittleEndian(s.AsSpan(0x48), 0x1122334455667788);
    s[510] = 0x55; s[511] = 0xAA;
    return s;
}

Test("NTFS: detect, size, patch start and serial in main and backup boot sector", () =>
{
    long start = 4 * MiB; int len = 2 * MiB;
    var image = new byte[8 * MiB];
    long total = len / Sector - 1;
    NtfsBoot(total, 999).CopyTo(image, start);
    NtfsBoot(total, 999).CopyTo(image, start + total * Sector);
    Assert(BootSector.Detect(image.AsSpan((int)start, Sector)) == FsKind.Ntfs, "detect");
    Assert(BootSector.VolumeBytes(image.AsSpan((int)start, Sector)) == len, "size");
    string path = Path.Combine(dir, "ntfs.bin");
    File.WriteAllBytes(path, image);
    using (var dev = new FileBlockDevice(path))
    {
        Assert(BootSector.PatchPartitionStart(dev, start, len) == 2, "expected 2 sectors patched");
        BootSector.SetSerial(dev, start, len, 0xABCDEF0123456789);
    }
    var after = File.ReadAllBytes(path);
    foreach (long at in new[] { start, start + total * Sector })
    {
        Assert(BinaryPrimitives.ReadUInt32LittleEndian(after.AsSpan((int)at + 0x1C)) == start / Sector, $"hidden sectors at {at}");
        Assert(BootSector.ReadSerial(after.AsSpan((int)at, Sector)) == 0xABCDEF0123456789, $"serial at {at}");
    }
});

Test("FAT32 formatter writes a valid volume; patching updates main and backup", () =>
{
    long start = MiB; long len = 100 * MiB;
    string path = Path.Combine(dir, "fat32.bin");
    using (var fs = new FileStream(path, FileMode.Create)) fs.SetLength(start + len + MiB);
    using (var dev = new FileBlockDevice(path))
    {
        Fat32Formatter.Format(new SliceDevice(dev, start, len), len, start / Sector, "Test Label", serial: 0xCAFEBABE);
    }
    var img = File.ReadAllBytes(path);
    var boot = img.AsSpan((int)start, Sector);
    Assert(BootSector.Detect(boot) == FsKind.Fat32, "detect");
    Assert(BootSector.VolumeBytes(boot) == len, "size " + BootSector.VolumeBytes(boot));
    Assert(boot.SequenceEqual(img.AsSpan((int)start + 6 * Sector, Sector)), "backup boot sector differs");
    Assert(BinaryPrimitives.ReadUInt32LittleEndian(img.AsSpan((int)start + Sector)) == 0x41615252, "FSInfo lead signature");
    Assert(BinaryPrimitives.ReadUInt32LittleEndian(img.AsSpan((int)start + Sector + 484)) == 0x61417272, "FSInfo struct signature");
    int fat1 = (int)start + Fat32Formatter.ReservedSectors * Sector;
    Assert(BinaryPrimitives.ReadUInt32LittleEndian(img.AsSpan(fat1)) == 0x0FFFFFF8, "FAT[0]");
    Assert(BinaryPrimitives.ReadUInt32LittleEndian(img.AsSpan(fat1 + 8)) == 0x0FFFFFFF, "FAT[2] root end-of-chain");
    Assert(BootSector.ReadSerial(boot) == 0xCAFEBABE, "serial");
    var spc = boot[0x0D];
    uint fatSz = BinaryPrimitives.ReadUInt32LittleEndian(boot[0x24..]);
    long clusters = (len / Sector - 32 - 2 * fatSz) / spc;
    Assert(clusters >= 65525, "too few clusters for FAT32: " + clusters);
    Assert((clusters + 2) * 4 <= (long)fatSz * Sector, "FAT too small for the cluster count");
    using (var dev = new FileBlockDevice(path)) Assert(BootSector.PatchPartitionStart(dev, start, len) == 2, "patched main+backup");
});

Test("FAT32 layout arithmetic for 40 GB and 2 TB", () =>
{
    foreach (long size in new[] { 40L << 30, (2L << 40) - MiB })
    {
        var L = Fat32Formatter.Compute(size, 512, Fat32Formatter.DefaultClusterSize(size));
        Assert(L.Clusters >= 65525 && L.Clusters <= 0x0FFFFFF5, "cluster count");
        Assert((L.Clusters + 2) * 4 <= (long)L.FatSectors * 512, "FAT big enough");
        Assert(32 + 2L * L.FatSectors + L.Clusters * L.SectorsPerCluster <= L.TotalSectors, "fits");
    }
    Throws<InvalidOperationException>(() => Fat32Formatter.Compute(3L << 40, 512, 32768), "over 2 TB must be refused");
});

Test("exFAT: patch start recomputes the boot checksum in both boot regions", () =>
{
    long start = 2 * MiB; long len = 64 * MiB;
    var image = new byte[start + len];
    for (int copy = 0; copy < 2; copy++)
    {
        int b = (int)start + copy * 12 * Sector;
        var s = image.AsSpan(b, Sector);
        s[0] = 0xEB; "EXFAT   "u8.CopyTo(s[3..]);
        BinaryPrimitives.WriteUInt64LittleEndian(s[0x40..], 12345);
        BinaryPrimitives.WriteInt64LittleEndian(s[0x48..], len / Sector);
        BinaryPrimitives.WriteUInt32LittleEndian(s[0x64..], 0x0BADF00D);
        s[0x6C] = 9; s[0x6D] = 3;
        s[510] = 0x55; s[511] = 0xAA;
    }
    string path = Path.Combine(dir, "exfat.bin");
    File.WriteAllBytes(path, image);
    using (var dev = new FileBlockDevice(path)) BootSector.PatchPartitionStart(dev, start, len);
    var after = File.ReadAllBytes(path);
    for (int copy = 0; copy < 2; copy++)
    {
        int b = (int)start + copy * 12 * Sector;
        Assert(BinaryPrimitives.ReadUInt64LittleEndian(after.AsSpan(b + 0x40)) == (ulong)(start / Sector), "partition offset");
        uint sum = BootSector.ExFatChecksum(after.AsSpan(b, 11 * Sector), Sector);
        for (int k = 0; k < Sector; k += 4)
            Assert(BinaryPrimitives.ReadUInt32LittleEndian(after.AsSpan(b + 11 * Sector + k)) == sum, "checksum sector");
    }
    Assert(BootSector.VolumeBytes(after.AsSpan((int)start, Sector)) == len, "exFAT size");
});

Test("BitLocker and unknown boot sectors are recognised", () =>
{
    var s = new byte[Sector];
    "-FVE-FS-"u8.CopyTo(s.AsSpan(3));
    Assert(BootSector.Detect(s) == FsKind.BitLocker, "bitlocker");
    Assert(BootSector.Detect(new byte[Sector]) == FsKind.Unknown, "zeros");
});

// ============================================================ partition tables

Test("GPT layout: fields at the documented offsets, add entries", () =>
{
    var raw = new byte[48 + 144 * 2];
    BinaryPrimitives.WriteInt32LittleEndian(raw, DriveLayout.PartitionStyleGpt);
    BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(4), 2);
    var diskId = Guid.NewGuid(); diskId.TryWriteBytes(raw.AsSpan(8));
    var partId = Guid.NewGuid();
    int e1 = 48 + 144;
    BinaryPrimitives.WriteInt64LittleEndian(raw.AsSpan(e1 + 8), 79684435968);
    BinaryPrimitives.WriteInt64LittleEndian(raw.AsSpan(e1 + 16), 191023284224);
    PartitionTypes.BasicData.TryWriteBytes(raw.AsSpan(e1 + 32));
    partId.TryWriteBytes(raw.AsSpan(e1 + 48));
    var layout = new DriveLayout(raw);
    Assert(layout.DiskId == diskId, "disk id");
    Assert(layout.IndexOf(partId) == 1 && layout.IndexOfStart(79684435968) == 1, "index");
    layout.SetStart(1, 3171942400);
    Assert(layout.GetStart(1) == 3171942400 && layout.GetLength(1) == 191023284224, "set start");

    var nl = DriveLayout.NewGpt(Guid.NewGuid(), 17408, 1L << 40);
    var id = Guid.NewGuid();
    nl.AddGpt(MiB, 100 * MiB, PartitionTypes.Recovery, id, "Recovery", PartitionTypes.GptAttrRequired | PartitionTypes.GptAttrNoDriveLetter);
    nl.AddGpt(101 * MiB, 50 * MiB, PartitionTypes.BasicData, Guid.NewGuid(), "Basic data partition");
    Assert(nl.Count == 2 && nl.UsedSize == 48 + 2 * 144, "count");
    Assert(nl.GetType(0) == PartitionTypes.Recovery && nl.GetId(0) == id && nl.GetName(0) == "Recovery", "entry 0");
    Assert(nl.GetAttributes(0) == (PartitionTypes.GptAttrRequired | PartitionTypes.GptAttrNoDriveLetter), "attributes");
    Assert(nl.GptStartingUsableOffset == 17408 && nl.GptUsableLength == 1L << 40, "header kept");
});

Test("MBR layout: primaries go into free slots with hidden sectors", () =>
{
    var l = DriveLayout.NewMbr(0xDEADBEEF);
    Assert(l.Count == 4 && l.MbrSignature == 0xDEADBEEF, "header");
    l.AddMbrPrimary(MiB, 10 * MiB, 0x07, Sector, boot: true);
    l.AddMbrPrimary(11 * MiB, 10 * MiB, 0x0C, Sector);
    Assert(l.GetMbrType(0) == 0x07 && l.GetBootIndicator(0) && l.GetHiddenSectors(0) == MiB / Sector, "entry 0");
    Assert(l.GetMbrType(1) == 0x0C && l.GetStart(1) == 11 * MiB, "entry 1");
    Assert(l.UsedIndices().Count() == 2, "used");
    l.AddMbrPrimary(21 * MiB, MiB, 0x07, Sector);
    l.AddMbrPrimary(22 * MiB, MiB, 0x07, Sector);
    Throws<InvalidOperationException>(() => l.AddMbrPrimary(23 * MiB, MiB, 0x07, Sector), "fifth primary must be refused");
});

Test("volume bitmap ranges: merge small gaps, keep the tail", () =>
{
    var runs = new List<(long, long)> { (0, 10), (12, 5), (1000, 3) };
    var r = VolumeBitmap.CopyRanges(runs, 2000, 4096, 2000 * 4096L + 512, 512);
    Assert(r[0] == (0, 17 * 4096), "merged first runs");
    Assert(r[1] == (1000 * 4096, 3 * 4096), "separate run");
    Assert(r[^1] == (2000 * 4096, 512), "tail after last cluster");
});

// ============================================================ partition recovery

Test("recovery scan finds lost NTFS and FAT32 partitions", () =>
{
    long gap = 2 * MiB, gapLen = 60 * MiB;
    var image = new byte[gap + gapLen + MiB];
    long ntfsAt = 4 * MiB, ntfsLen = 10 * MiB;
    NtfsBoot(ntfsLen / Sector - 1, 0).CopyTo(image, ntfsAt);
    long fatAt = 255L * 63 * 512 * 3 + 63 * 512; // old cylinder-aligned position, not on a MiB boundary
    long fatLen = 34 * MiB;
    string fpath = Path.Combine(dir, "fatsrc.bin");
    using (var fs = new FileStream(fpath, FileMode.Create)) fs.SetLength(fatLen);
    using (var fdev = new FileBlockDevice(fpath)) Fat32Formatter.Format(fdev, fatLen, fatAt / Sector, "LOST");
    File.ReadAllBytes(fpath).AsSpan(0, Sector).CopyTo(image.AsSpan((int)fatAt));
    string path = Path.Combine(dir, "lost.bin");
    File.WriteAllBytes(path, image);
    using var dev = new FileBlockDevice(path);
    var quick = PartitionRecovery.Scan(dev, new[] { (gap, gapLen) }, full: false, null, default);
    Assert(quick.Any(f => f.Offset == ntfsAt && f.Size == ntfsLen && f.Kind == FsKind.Ntfs), "quick scan missed NTFS");
    Assert(quick.Any(f => f.Offset == fatAt && f.Kind == FsKind.Fat32 && f.Label == "LOST"), "quick scan missed cylinder-aligned FAT32");
    var full = PartitionRecovery.Scan(dev, new[] { (gap, gapLen) }, full: true, null, default);
    Assert(full.Count == 2, $"full scan found {full.Count}");
    var none = PartitionRecovery.Scan(dev, new[] { (gap, 5L * MiB) }, full: true, null, default);
    Assert(none.Count == 0, "a partition that does not fit in the gap must be ignored");
});

// ============================================================ pending operations on the model

const long GiB = 1024L * MiB;
World Sample()
{
    var d0 = new DiskModel { Number = 0, Name = "System SSD", Size = 500 * GiB, Style = "GPT" };
    d0.Parts.Add(new PartModel { Offset = MiB, Size = 100 * MiB, FileSystem = "FAT32", IsSystem = true, IsEfi = true, Kind = "EFI" });
    d0.Parts.Add(new PartModel { Offset = 101 * MiB, Size = 16 * MiB, IsMsr = true });
    d0.Parts.Add(new PartModel { Offset = 117 * MiB, Size = 200 * GiB, FileSystem = "NTFS", Letter = "C", IsBoot = true, Used = 80 * GiB, HasPageFile = true });
    d0.Parts.Add(new PartModel { Offset = 117 * MiB + 200 * GiB + 70 * GiB, Size = 178 * GiB, FileSystem = "NTFS", Letter = "D", Label = "Data", Used = 160 * GiB });
    var d1 = new DiskModel { Number = 1, Name = "USB", Size = 64 * GiB, Style = "MBR" };
    d1.Parts.Add(new PartModel { Offset = MiB, Size = 30 * GiB, FileSystem = "FAT32", Letter = "F", Used = 2 * GiB, MbrType = 0x0C });
    var d2 = new DiskModel { Number = 2, Name = "Empty", Size = 1000 * GiB, Style = "RAW" };
    return new World { Disks = { d0, d1, d2 } };
}
string? Err(World w, params PendingOp[] ops)
{
    try { foreach (var o in ops) o.Apply(w); return null; } catch (OpException e) { return e.Message; }
}
long D0 = 117 * MiB + 270 * GiB; // D: start

Test("model: segments show the 70 GB gap left of D:", () =>
{
    var d = Sample().Disk(0);
    var segs = d.Segments();
    var gap = segs.Single(s => s.IsFree && s.End == D0);
    Assert(gap.Size == 70 * GiB, "gap size");
    Assert(d.FreeAround(d.Get(D0)).left == 70 * GiB, "free left");
});

Test("model: merging left free space into D: moves it", () =>
{
    var w = Sample();
    var d = w.Disk(0);
    long newStart = 117 * MiB + 200 * GiB;
    Assert(Err(w, new MoveResizeOp(0, D0, newStart, 248 * GiB)) == null, "should be allowed");
    var p = d.At(newStart)!;
    Assert(p.Size == 248 * GiB && p.Changed && p.Letter == "D", "result");
});

Test("model: Windows partition cannot be moved, deleted, formatted or wiped", () =>
{
    long c = 117 * MiB;
    Assert(Err(Sample(), new MoveResizeOp(0, c, c + GiB, 200 * GiB)) != null, "move C:");
    Assert(Err(Sample(), new DeletePartitionOp(0, c)) != null, "delete C:");
    Assert(Err(Sample(), new FormatOp(0, c, "NTFS", "", 0)) != null, "format C:");
    Assert(Err(Sample(), new WipePartitionOp(0, c, BlockMover.WipeMethod.Zeros)) != null, "wipe C:");
    Assert(Err(Sample(), new MoveResizeOp(0, c, c, 250 * GiB)) == null, "extending C: to the right is fine");
});

Test("model: shrinking below used space and overlapping are refused", () =>
{
    Assert(Err(Sample(), new MoveResizeOp(0, D0, D0, 150 * GiB)) != null, "shrink below used");
    Assert(Err(Sample(), new MoveResizeOp(0, D0, D0 - 71 * GiB, 178 * GiB)) != null, "overlaps C:");
    Assert(Err(Sample(), new CreatePartitionOp(0, D0 - GiB, 2 * GiB, "NTFS", "", "", 0)) != null, "create over D:");
    Assert(Err(Sample(), new CreatePartitionOp(0, D0 - 10 * GiB, 10 * GiB, "NTFS", "X", "", 0)) == null, "create in the gap");
});

Test("model: FAT32 can be moved but not resized", () =>
{
    Assert(Err(Sample(), new MoveResizeOp(1, MiB, 2 * MiB, 30 * GiB)) == null, "move FAT32");
    Assert(Err(Sample(), new MoveResizeOp(1, MiB, MiB, 31 * GiB)) != null, "resize FAT32");
});

Test("model: split, then merge back", () =>
{
    var w = Sample();
    Assert(Err(w, new SplitPartitionOp(0, D0, 170 * GiB, "Two", "*")) == null, "split");
    var d = w.Disk(0);
    var second = d.Parts.Single(p => p.Label == "Two");
    Assert(d.Get(D0).Size == 170 * GiB && second.Offset == D0 + 170 * GiB, "split result");
    Assert(Err(w, new SplitPartitionOp(0, D0, 100 * GiB, "", "")) != null, "split below used refused");
});

Test("model: merging two partitions needs room for the files", () =>
{
    var w = Sample();
    var d = w.Disk(0);
    d.Parts.Add(new PartModel { Offset = D0 - 10 * GiB, Size = 10 * GiB, FileSystem = "NTFS", Letter = "E", Used = 5 * GiB });
    Assert(Err(w.Clone(), new MergePartitionsOp(0, D0, D0 - 10 * GiB, "x")) == null, "D: has 18 GB free for 5 GB");
    d.Get(D0 - 10 * GiB).Used = 9 * GiB;
    d.Get(D0).Used = 170 * GiB;
    Assert(Err(w.Clone(), new MergePartitionsOp(0, D0, D0 - 10 * GiB, "x")) != null, "not enough room");
});

Test("model: allocate free space from D: to a partition on its right", () =>
{
    var w = Sample();
    var d = w.Disk(0);
    long eStart = D0 + 178 * GiB;
    d.Parts.Add(new PartModel { Offset = eStart, Size = 10 * GiB, FileSystem = "NTFS", Letter = "E", Used = GiB });
    d.Get(D0).Used = 100 * GiB;
    var ops = new PendingOp[] { new MoveResizeOp(0, D0, D0, 168 * GiB), new MoveResizeOp(0, eStart, D0 + 168 * GiB, 20 * GiB) };
    Assert(Err(w, ops) == null, "allocate");
    Assert(d.Get(D0 + 168 * GiB).Size == 20 * GiB, "E: grew to the left");
});

Test("model: disk conversions and clones", () =>
{
    Assert(Err(Sample(), new ConvertDiskStyleOp(1, true)) == null, "USB MBR to GPT");
    Assert(Err(Sample(), new ConvertDiskStyleOp(0, false)) != null, "Windows disk to MBR refused");
    Assert(Err(Sample(), new InitializeDiskOp(2, "GPT"), new CreatePartitionOp(2, MiB, 100 * GiB, "NTFS", "", "", 0)) == null, "initialize then create");
    Assert(Err(Sample(), new CreatePartitionOp(2, MiB, GiB, "NTFS", "", "", 0)) != null, "create on raw disk refused");
    Assert(Err(Sample(), new CloneDiskOp(0, 1, true, true)) != null, "500 GB layout onto a 64 GB disk refused");
    var w = Sample();
    Assert(Err(w, new CloneDiskOp(1, 2, true, true)) == null, "USB onto empty disk");
    Assert(w.Disk(2).Parts.Count == 1 && w.Disk(2).Style == "MBR", "clone result");
    Assert(Err(Sample(), new CloneDiskOp(1, 0, true, true)) != null, "overwrite Windows disk refused");
    Assert(Err(Sample(), new WipeDiskOp(0, BlockMover.WipeMethod.Zeros)) != null, "wipe Windows disk refused");
});

Test("model: a later op that no longer fits is reported by Simulate", () =>
{
    var ops = new List<PendingOp> { new DeletePartitionOp(0, D0), new FormatOp(0, D0, "NTFS", "", 0) };
    var (_, failedAt, error) = Executor.Simulate(Sample(), ops);
    Assert(failedAt == 1 && error != null, "second op should fail after the delete");
});

Test("migration plan: EFI, MSR, Windows, recovery laid out on the target", () =>
{
    var snap = new StorageSnapshot
    {
        Disks =
        {
            new DiskInfo { Number = 0, Size = 256 * GiB, PartitionStyle = "GPT", LogicalSectorSize = 512 },
            new DiskInfo { Number = 1, Size = 1000 * GiB, PartitionStyle = "RAW", LogicalSectorSize = 512 },
            new DiskInfo { Number = 2, Size = 64 * GiB, PartitionStyle = "RAW", LogicalSectorSize = 512 },
        },
        Partitions =
        {
            new PartitionInfo { DiskNumber = 0, PartitionNumber = 1, Offset = MiB, Size = 100 * MiB, IsSystem = true, GptType = PartitionTypes.Efi.ToString("B") },
            new PartitionInfo { DiskNumber = 0, PartitionNumber = 2, Offset = 101 * MiB, Size = 16 * MiB, GptType = PartitionTypes.Msr.ToString("B") },
            new PartitionInfo { DiskNumber = 0, PartitionNumber = 3, Offset = 117 * MiB, Size = 200 * GiB, IsBoot = true, DriveLetter = "C", GptType = PartitionTypes.BasicData.ToString("B") },
            new PartitionInfo { DiskNumber = 0, PartitionNumber = 4, Offset = 117 * MiB + 200 * GiB, Size = 700 * MiB, GptType = PartitionTypes.Recovery.ToString("B") },
        },
    };
    var plan = Cloner.PlanMigration(snap, 1);
    Assert(plan.Error == null, plan.Error ?? "");
    Assert(plan.Map.Count == 4 && plan.Map[0].DstOffset == MiB, "EFI first at 1 MB");
    var rec = plan.Map.Single(m => m.SrcOffset == 117 * MiB + 200 * GiB);
    Assert(rec.DstOffset + 700 * MiB <= 1000 * GiB - MiB && rec.DstOffset > 900 * GiB, "recovery at the end");
    Assert(plan.WindowsDstOffset == 117 * MiB, "Windows after MSR");
    Assert(Cloner.PlanMigration(snap, 2).Error != null, "64 GB target is too small for a 200 GB Windows partition");
    Assert(Cloner.PlanMigration(snap, 0).Error != null, "same disk refused");
});

Test("snapshot segments skip MBR extended containers", () =>
{
    var snap = new StorageSnapshot
    {
        Disks = { new DiskInfo { Number = 5, Size = 100 * GiB, PartitionStyle = "MBR", LogicalSectorSize = 512 } },
        Partitions =
        {
            new PartitionInfo { DiskNumber = 5, PartitionNumber = 1, Offset = MiB, Size = 10 * GiB, Type = "IFS" },
            new PartitionInfo { DiskNumber = 5, PartitionNumber = 0, Offset = 10 * GiB + MiB, Size = 50 * GiB, Type = "Extended" },
            new PartitionInfo { DiskNumber = 5, PartitionNumber = 2, Offset = 10 * GiB + 2 * MiB, Size = 20 * GiB, Type = "Logical" },
        },
    };
    var segs = snap.Segments(snap.Disks[0]);
    Assert(segs.All(s => s.Partition?.IsExtendedContainer != true), "container listed");
    Assert(segs.Count(s => !s.IsFree) == 2, "two real partitions");
    var w = World.FromSnapshot(snap);
    Assert(w.Disk(5).Parts.Count == 2 && w.Disk(5).ExtendedStart == 10 * GiB + MiB, "model");
    Assert(Err(w, new MoveResizeOp(5, 10 * GiB + 2 * MiB, 10 * GiB + 4 * MiB, 20 * GiB)) != null, "logical move refused");
});

Directory.Delete(dir, true);
Console.WriteLine(failed == 0 ? "All tests passed." : $"{failed} test(s) failed.");
return failed == 0 ? 0 : 1;

sealed class SimulatedCrash : Exception { }

sealed class CrashingDevice(IBlockDevice inner, int crashAfterWrites) : IBlockDevice
{
    private int _writes;
    public int SectorSize => inner.SectorSize;
    public void Read(long offset, Span<byte> buffer) => inner.Read(offset, buffer);
    public void Write(long offset, ReadOnlySpan<byte> buffer)
    {
        if (++_writes > crashAfterWrites)
        {
            inner.Write(offset, buffer[..(buffer.Length / 2 / SectorSize * SectorSize)]); // torn write
            throw new SimulatedCrash();
        }
        inner.Write(offset, buffer);
    }
    public void Flush() => inner.Flush();
    public void Dispose() => inner.Dispose();
}

sealed class CorruptingDevice(IBlockDevice inner) : IBlockDevice
{
    public int SectorSize => inner.SectorSize;
    public void Read(long offset, Span<byte> buffer) => inner.Read(offset, buffer);
    public void Write(long offset, ReadOnlySpan<byte> buffer)
    {
        var copy = buffer.ToArray();
        copy[^1] ^= 0xFF;
        inner.Write(offset, copy);
    }
    public void Flush() => inner.Flush();
    public void Dispose() => inner.Dispose();
}

sealed class BadSectorDevice(IBlockDevice inner, long badOffset) : IBlockDevice
{
    public int SectorSize => inner.SectorSize;
    public void Read(long offset, Span<byte> buffer)
    {
        if (badOffset >= offset && badOffset < offset + buffer.Length) throw new IOException("CRC error");
        inner.Read(offset, buffer);
    }
    public void Write(long offset, ReadOnlySpan<byte> buffer) => inner.Write(offset, buffer);
    public void Flush() => inner.Flush();
    public void Dispose() => inner.Dispose();
}
