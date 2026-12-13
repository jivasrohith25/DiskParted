using System.Security.Cryptography;
using DiskParted.Core;

namespace DiskParted.Tests;

/// <summary>
/// Runs every write operation for real, on virtual disk files it creates itself. Needs an administrator prompt.
/// It refuses to touch any disk that is not one of its own virtual disks.
/// </summary>
internal static class VhdSuite
{
    private const long MiB = 1024 * 1024;
    private static string _dir = "";
    private static readonly HashSet<int> Owned = new();
    private static ExecContext Ctx => new() { Log = s => Console.WriteLine("    " + s), AllowForceDismount = () => true, JournalPath = Path.Combine(_dir, "journal.json") };

    public static int Run(string dir)
    {
        _dir = Path.GetFullPath(dir);
        Directory.CreateDirectory(_dir);
        string a = Path.Combine(_dir, "suite-a.vhdx"), b = Path.Combine(_dir, "suite-b.vhdx"), c = Path.Combine(_dir, "suite-c.vhdx");
        int failures = 0;
        try
        {
            foreach (var f in new[] { a, b, c }) if (File.Exists(f)) throw new InvalidOperationException($"{f} exists; delete it first.");
            Tools.CreateVirtualDisk(a, 4096, Console.WriteLine);
            Tools.CreateVirtualDisk(b, 4096, Console.WriteLine);
            Tools.CreateVirtualDisk(c, 40 * 1024, Console.WriteLine);
            Thread.Sleep(2000);
            int A = Own(a), B = Own(b), C = Own(c);
            Console.WriteLine($"Virtual disks: A = disk {A}, B = disk {B}, C = disk {C}");

            var files = new Dictionary<string, Dictionary<string, string>>();
            long a1 = MiB, a2 = MiB + 600 * MiB + 300 * MiB;

            Step("initialize and create partitions", () =>
            {
                Apply(new InitializeDiskOp(A, "GPT"),
                      new CreatePartitionOp(A, a1, 600 * MiB, "NTFS", "One", "*", 0),
                      new CreatePartitionOp(A, a2, 800 * MiB, "NTFS", "Two", "*", 0));
                files["one"] = Fill(Letter(A, a1), 12, 8);
                files["two"] = Fill(Letter(A, a2), 20, 8);
            });

            long a2Left = Units.AlignUp(a1 + 600 * MiB);
            Step("move left into the gap and grow (the original use case)", () =>
            {
                Apply(new MoveResizeOp(A, a2, a2Left, a2 + 800 * MiB - a2Left));
                Verify(Letter(A, a2Left), files["two"]);
                a2 = a2Left;
            });

            Step("move right", () =>
            {
                long size = Snap().Find(A, a2)!.Size;
                Apply(new MoveResizeOp(A, a2, a2 + 200 * MiB, size));
                a2 += 200 * MiB;
                Verify(Letter(A, a2), files["two"]);
            });

            Step("shrink and extend", () =>
            {
                Apply(new MoveResizeOp(A, a1, a1, 400 * MiB));
                Apply(new MoveResizeOp(A, a1, a1, 600 * MiB));
                Verify(Letter(A, a1), files["one"]);
            });

            Step("split then merge back", () =>
            {
                Apply(new SplitPartitionOp(A, a1, 400 * MiB, "Half", "*"));
                var half = Snap().PartitionsOn(A).Single(p => p.Offset > a1 && p.Offset < a2);
                var extra = Fill(half.DriveLetter, 3, 2);
                Apply(new MergePartitionsOp(A, a1, half.Offset, "merged"));
                Verify(Letter(A, a1), files["one"]);
                Verify(Letter(A, a1) + @":\merged", extra);
            });

            Step("clone partition to another disk", () =>
            {
                Apply(new InitializeDiskOp(B, "GPT"));
                long size = Snap().Find(A, a2)!.Size;
                Apply(new ClonePartitionOp(A, a2, B, MiB, size + 100 * MiB, true));
                Verify(Letter(B, MiB), files["two"]);
                Chkdsk(Letter(B, MiB));
            });

            Step("label, serial, letter, hide and unhide", () =>
            {
                Apply(new SetLabelOp(A, a2, "Renamed"), new ChangeSerialOp(A, a2, 0x12345678ABCDEF01));
                using (var dev = new RawDiskDevice(A, 512, readOnly: true))
                using (var s = new AlignedBuffer(4096))
                {
                    dev.Read(a2, s.Span[..512]);
                    if (BootSector.ReadSerial(s.Span[..512]) != 0x12345678ABCDEF01) throw new Exception("serial not changed");
                }
                Apply(new HideOp(A, a2, true));
                if (Snap().Find(A, a2)!.DriveLetter != "") throw new Exception("hidden partition kept its letter");
                Apply(new HideOp(A, a2, false), new SetLetterOp(A, a2, "*"));
                Verify(Letter(A, a2), files["two"]);
            });

            Step("convert GPT to MBR and back without data loss", () =>
            {
                Apply(new ConvertDiskStyleOp(A, false));
                Verify(Letter(A, a1), files["one"]); Verify(Letter(A, a2), files["two"]);
                Apply(new ConvertDiskStyleOp(A, true));
                Verify(Letter(A, a1), files["one"]); Verify(Letter(A, a2), files["two"]);
            });

            long a3 = 0;
            Step("FAT32 to NTFS and NTFS to FAT32 conversions", () =>
            {
                var end = Snap().Find(A, a2)!.End;
                a3 = Units.AlignUp(end + 10 * MiB);
                Apply(new CreatePartitionOp(A, a3, 500 * MiB, "FAT32", "THREE", "*", 0));
                var f3 = Fill(Letter(A, a3), 5, 4);
                Apply(new ConvertFsOp(A, a3, "NTFS", ""));
                if (Snap().VolumeOf(Snap().Find(A, a3)!)?.FileSystem != "NTFS") throw new Exception("not NTFS after convert");
                Verify(Letter(A, a3), f3);
                string tmp = Path.Combine(_dir, "convert-temp");
                Directory.CreateDirectory(tmp);
                Apply(new ConvertFsOp(A, a3, "FAT32", tmp));
                if (Snap().VolumeOf(Snap().Find(A, a3)!)?.FileSystem != "FAT32") throw new Exception("not FAT32 after convert");
                Verify(Letter(A, a3), f3);
            });

            Step("delete a partition and recover it", () =>
            {
                var p = Snap().Find(A, a2)!;
                Apply(new DeletePartitionOp(A, a2));
                using var dev = new RawDiskDevice(A, 512, readOnly: true);
                var found = PartitionRecovery.Scan(dev, new[] { (p.Offset - MiB, p.Size + 2 * MiB) }, full: false, null, default);
                var f = found.SingleOrDefault(x => x.Offset == p.Offset) ?? throw new Exception("lost partition not found");
                dev.Dispose();
                Apply(new RecoverPartitionOp(A, f));
                Verify(Letter(A, a2), files["two"]);
            });

            Step("wipe partition", () =>
            {
                Apply(new WipePartitionOp(A, a3, BlockMover.WipeMethod.Zeros));
                using var dev = new RawDiskDevice(A, 512, readOnly: true);
                using var s = new AlignedBuffer(4096);
                dev.Read(a3, s.Span[..512]);
                if (s.Span[..512].IndexOfAnyExcept((byte)0) >= 0) throw new Exception("boot sector not wiped");
            });

            Step("clone disk A to disk B", () =>
            {
                Apply(new CloneDiskOp(A, B, usedOnly: true, growLast: false));
                Verify(Letter(B, a1), files["one"]);
                Verify(Letter(B, a2), files["two"]);
                Chkdsk(Letter(B, a2));
            });

            Step("FAT32 larger than 32 GB", () =>
            {
                Apply(new InitializeDiskOp(C, "GPT"));
                var d = Snap().Disk(C);
                long size = Units.AlignDown(d.Size - 3 * MiB);
                Apply(new CreatePartitionOp(C, MiB, size, "FAT32", "BIG", "*", 0));
                var v = Snap().VolumeOf(Snap().Find(C, MiB)!);
                if (v?.FileSystem != "FAT32") throw new Exception($"file system is {v?.FileSystem}");
                Verify(Letter(C, MiB), Fill(Letter(C, MiB), 3, 2));
                Chkdsk(Letter(C, MiB));
            });

            Step("wipe disk", () =>
            {
                Apply(new WipeDiskOp(B, BlockMover.WipeMethod.Zeros));
                if (Snap().Disk(B).PartitionStyle != "RAW") throw new Exception("disk not blank");
            });

            void Step(string name, Action body)
            {
                if (failures > 0) { Console.WriteLine($"SKIP  {name}"); return; }
                Console.WriteLine($"----  {name}");
                try { body(); Console.WriteLine($"PASS  {name}"); }
                catch (Exception ex) { failures++; Console.WriteLine($"FAIL  {name}: {ex.Message}"); Console.WriteLine(ex); }
            }
        }
        finally
        {
            foreach (var f in new[] { a, b, c })
            {
                try { if (File.Exists(f)) Tools.DetachVirtualDisk(f, _ => { }); } catch { }
                try { File.Delete(f); } catch { }
            }
            try { Directory.Delete(Path.Combine(_dir, "convert-temp"), true); } catch { }
        }
        Console.WriteLine(failures == 0 ? "All virtual disk tests passed." : "Virtual disk tests FAILED.");
        return failures == 0 ? 0 : 1;
    }

    private static int Own(string vhd)
    {
        int n = int.Parse(PowerShell.Run($"(Get-DiskImage -ImagePath {PowerShell.Q(vhd)} | Get-Disk).Number"));
        var d = StorageSnapshot.Query().Disk(n);
        if (d.BusType != "File Backed Virtual") throw new InvalidOperationException($"SAFETY STOP: disk {n} is not a virtual disk.");
        Owned.Add(n);
        return n;
    }

    private static StorageSnapshot Snap() => StorageSnapshot.Query();

    /// <summary>Runs operations, refusing any that would touch a disk this suite did not create.</summary>
    private static void Apply(params PendingOp[] ops)
    {
        var snap = Snap();
        var before = World.FromSnapshot(snap);
        var (after, failedAt, err) = Executor.Simulate(before, ops);
        if (err != null) throw new Exception($"op {failedAt + 1} refused: {err}");
        foreach (var d in after.Disks)
        {
            var old = before.Disk(d.Number);
            bool touched = d.Parts.Any(p => p.Changed) || d.Style != old.Style || d.Parts.Count != old.Parts.Count || d.IsOffline != old.IsOffline;
            if (touched && !Owned.Contains(d.Number)) throw new InvalidOperationException($"SAFETY STOP: an operation would change disk {d.Number}, which is not a test disk.");
        }
        Executor.Run(before, ops, Ctx);
        Thread.Sleep(1500);
    }

    private static string Letter(int disk, long offset)
    {
        for (int i = 0; i < 10; i++)
        {
            var p = Snap().Find(disk, offset);
            if (p is { DriveLetter.Length: 1 }) return p.DriveLetter;
            Thread.Sleep(1000);
        }
        throw new Exception($"No drive letter for the partition at {offset} on disk {disk}.");
    }

    private static Dictionary<string, string> Fill(string letterOrPath, int count, int maxMb)
    {
        string root = letterOrPath.Length == 1 ? letterOrPath + @":\" : letterOrPath;
        var map = new Dictionary<string, string>();
        var rng = new Random(count * 7 + maxMb);
        for (int i = 0; i < count; i++)
        {
            var bytes = new byte[rng.Next(64 * 1024, maxMb * 1024 * 1024)];
            rng.NextBytes(bytes);
            string name = $"test{i}.bin";
            File.WriteAllBytes(Path.Combine(root, name), bytes);
            map[name] = Convert.ToHexString(SHA256.HashData(bytes));
        }
        return map;
    }

    private static void Verify(string letterOrPath, Dictionary<string, string> expected)
    {
        string root = letterOrPath.Length == 1 ? letterOrPath + @":\" : letterOrPath;
        foreach (var (name, hash) in expected)
        {
            string path = Path.Combine(root, name);
            if (!File.Exists(path)) throw new Exception($"{path} is missing");
            if (Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) != hash) throw new Exception($"{path} is damaged");
        }
        Console.WriteLine($"    {expected.Count} files intact on {root}");
    }

    private static void Chkdsk(string letter)
    {
        int code = Proc.Run("chkdsk.exe", letter + ":", null, TimeSpan.FromMinutes(10));
        if (code != 0) throw new Exception($"chkdsk {letter}: reported problems (exit code {code})");
        Console.WriteLine($"    chkdsk {letter}: clean");
    }

    /// <summary>The original practice run: moves the "Practice" partition on a virtual disk left.</summary>
    public static int LegacyMove(string vhdPath)
    {
        _dir = Path.GetDirectoryName(Path.GetFullPath(vhdPath))!;
        int n = Own(vhdPath);
        var snap = Snap();
        var target = snap.PartitionsOn(n).Single(p => snap.VolumeOf(p)?.FileSystemLabel == "Practice");
        var d = World.FromSnapshot(snap).Disk(n);
        var p = d.Get(target.Offset);
        var (left, _) = d.FreeAround(p);
        if (left == 0) { Console.WriteLine("No free space left of the Practice partition."); return 2; }
        long newStart = Units.AlignUp(p.Offset - left);
        Apply(new MoveResizeOp(n, p.Offset, newStart, p.End - newStart));
        foreach (var seg in Snap().Segments(Snap().Disk(n)))
            Console.WriteLine($"  after  {seg.Offset,15:N0}  {Format.Size(seg.Size),10}  {(seg.IsFree ? "UNALLOCATED" : seg.Partition!.Describe(seg.Volume))}");
        return 0;
    }
}
