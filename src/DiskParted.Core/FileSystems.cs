using System.Buffers.Binary;
using System.Text;

namespace DiskParted.Core;

public enum FsKind { Unknown, Ntfs, Fat32, Fat16, ExFat, ReFS, BitLocker }

/// <summary>Reads and edits the boot sectors of NTFS, FAT and exFAT volumes.</summary>
public static class BootSector
{
    public static string OemId(ReadOnlySpan<byte> s) => Encoding.ASCII.GetString(s.Slice(3, 8));
    private static bool HasSignature(ReadOnlySpan<byte> s) => s[510] == 0x55 && s[511] == 0xAA;

    public static FsKind Detect(ReadOnlySpan<byte> s)
    {
        if (s.Length < 512) return FsKind.Unknown;
        string oem = OemId(s);
        if (oem == "-FVE-FS-") return FsKind.BitLocker;
        if (s[3] == (byte)'R' && s[4] == (byte)'e' && s[5] == (byte)'F' && s[6] == (byte)'S') return FsKind.ReFS;
        if (!HasSignature(s)) return FsKind.Unknown;
        if (oem == "NTFS    ") return FsKind.Ntfs;
        if (oem == "EXFAT   ") return FsKind.ExFat;
        if (Encoding.ASCII.GetString(s.Slice(0x52, 8)) == "FAT32   ") return FsKind.Fat32;
        string f16 = Encoding.ASCII.GetString(s.Slice(0x36, 8));
        if (f16 is "FAT16   " or "FAT12   " or "FAT     ") return FsKind.Fat16;
        return FsKind.Unknown;
    }

    public static int BytesPerSector(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadUInt16LittleEndian(s[0x0B..]);

    /// <summary>The size of the partition the boot sector describes, or 0 if it does not look valid.</summary>
    public static long VolumeBytes(ReadOnlySpan<byte> s)
    {
        var kind = Detect(s);
        int bps = kind == FsKind.ExFat ? 1 << s[0x6C] : BytesPerSector(s);
        if (bps is not (512 or 1024 or 2048 or 4096)) return 0;
        return kind switch
        {
            // NTFS keeps a backup boot sector just past the volume, in the partition's last sector.
            FsKind.Ntfs => (BinaryPrimitives.ReadInt64LittleEndian(s[0x28..]) + 1) * bps,
            FsKind.Fat32 or FsKind.Fat16 => (BinaryPrimitives.ReadUInt16LittleEndian(s[0x13..]) is ushort t16 and > 0 ? t16 : BinaryPrimitives.ReadUInt32LittleEndian(s[0x20..])) * (long)bps,
            FsKind.ExFat => BinaryPrimitives.ReadInt64LittleEndian(s[0x48..]) * bps,
            _ => 0,
        };
    }

    // ---------------- editing in place ----------------

    /// <summary>
    /// Calls <paramref name="edit"/> on the main boot sector and every backup copy of it, then writes
    /// them back (recomputing the exFAT boot checksum). Returns how many sectors were written.
    /// </summary>
    public static int EditBootSectors(IBlockDevice dev, long partStart, long partLength, Action<FsKind, Span<byte>> edit, Action<string>? log = null)
    {
        int ss = dev.SectorSize;
        using var buf = new AlignedBuffer(Math.Max(ss, 4096));
        var s = buf.Span[..ss];
        dev.Read(partStart, s);
        var kind = Detect(s);
        int written = 0;

        switch (kind)
        {
            case FsKind.Ntfs:
            {
                int bps = BytesPerSector(s);
                long backup = partStart + BinaryPrimitives.ReadInt64LittleEndian(s[0x28..]) * bps;
                edit(kind, s);
                dev.Write(partStart, s); written++;
                if (backup + ss <= partStart + partLength && backup % ss == 0)
                {
                    dev.Read(backup, s);
                    if (Detect(s) == FsKind.Ntfs) { edit(kind, s); dev.Write(backup, s); written++; }
                    else log?.Invoke("Backup NTFS boot sector not found where expected; left unchanged.");
                }
                break;
            }
            case FsKind.Fat32:
            case FsKind.Fat16:
            {
                int bps = BytesPerSector(s);
                int bk = kind == FsKind.Fat32 ? BinaryPrimitives.ReadUInt16LittleEndian(s[0x32..]) : 0;
                edit(kind, s);
                dev.Write(partStart, s); written++;
                if (bk is > 0 and < 32 && bps == ss)
                {
                    long off = partStart + (long)bk * bps;
                    dev.Read(off, s);
                    if (Detect(s) == kind) { edit(kind, s); dev.Write(off, s); written++; }
                }
                break;
            }
            case FsKind.ExFat:
            {
                int bps = 1 << s[0x6C];
                if (bps != ss) throw new InvalidOperationException("exFAT sector size differs from the disk's sector size.");
                using var region = new AlignedBuffer(24 * bps);
                var r = region.Span;
                dev.Read(partStart, r);
                for (int copy = 0; copy < 2; copy++)
                {
                    var boot = r.Slice(copy * 12 * bps, 12 * bps);
                    if (Detect(boot[..bps]) != FsKind.ExFat) { log?.Invoke("exFAT backup boot region not found; left unchanged."); continue; }
                    edit(kind, boot[..bps]);
                    uint sum = ExFatChecksum(boot[..(11 * bps)], bps);
                    var sumSector = boot.Slice(11 * bps, bps);
                    for (int k = 0; k < bps; k += 4) BinaryPrimitives.WriteUInt32LittleEndian(sumSector[k..], sum);
                    written++;
                }
                dev.Write(partStart, r);
                break;
            }
            default:
                throw new InvalidOperationException($"No supported boot sector at offset {partStart} (found {kind}).");
        }
        dev.Flush();
        return written;
    }

    public static uint ExFatChecksum(ReadOnlySpan<byte> elevenSectors, int bps)
    {
        uint sum = 0;
        for (int i = 0; i < 11 * bps; i++)
        {
            if (i is 106 or 107 or 112) continue;
            sum = ((sum & 1) != 0 ? 0x80000000u : 0) + (sum >> 1) + elevenSectors[i];
        }
        return sum;
    }

    /// <summary>After a move, point the boot sectors at the partition's new start.</summary>
    public static int PatchPartitionStart(IBlockDevice dev, long partStart, long partLength, Action<string>? log = null)
    {
        long lba = partStart / dev.SectorSize;
        return EditBootSectors(dev, partStart, partLength, (kind, s) =>
        {
            switch (kind)
            {
                case FsKind.Ntfs:
                case FsKind.Fat32:
                case FsKind.Fat16:
                    BinaryPrimitives.WriteUInt32LittleEndian(s[0x1C..], checked((uint)lba));
                    break;
                case FsKind.ExFat:
                    BinaryPrimitives.WriteUInt64LittleEndian(s[0x40..], (ulong)lba);
                    break;
            }
        }, log);
    }

    public static ulong ReadSerial(ReadOnlySpan<byte> s) => Detect(s) switch
    {
        FsKind.Ntfs => BinaryPrimitives.ReadUInt64LittleEndian(s[0x48..]),
        FsKind.Fat32 => BinaryPrimitives.ReadUInt32LittleEndian(s[0x43..]),
        FsKind.Fat16 => BinaryPrimitives.ReadUInt32LittleEndian(s[0x27..]),
        FsKind.ExFat => BinaryPrimitives.ReadUInt32LittleEndian(s[0x64..]),
        _ => 0,
    };

    public static int SetSerial(IBlockDevice dev, long partStart, long partLength, ulong serial) =>
        EditBootSectors(dev, partStart, partLength, (kind, s) =>
        {
            switch (kind)
            {
                case FsKind.Ntfs: BinaryPrimitives.WriteUInt64LittleEndian(s[0x48..], serial); break;
                case FsKind.Fat32: BinaryPrimitives.WriteUInt32LittleEndian(s[0x43..], (uint)serial); break;
                case FsKind.Fat16: BinaryPrimitives.WriteUInt32LittleEndian(s[0x27..], (uint)serial); break;
                case FsKind.ExFat: BinaryPrimitives.WriteUInt32LittleEndian(s[0x64..], (uint)serial); break;
            }
        });

    /// <summary>Formats a serial the way Windows shows it: XXXX-XXXX for 32-bit serials, 16 hex digits for NTFS.</summary>
    public static string FormatSerial(ulong serial, FsKind kind) =>
        kind == FsKind.Ntfs ? serial.ToString("X16") : $"{(serial >> 16) & 0xFFFF:X4}-{serial & 0xFFFF:X4}";
}

/// <summary>
/// Writes an empty FAT32 file system. Windows' own format refuses FAT32 above 32 GB;
/// the on-disk format itself goes up to 2 TB with 512-byte sectors.
/// </summary>
public static class Fat32Formatter
{
    public const int ReservedSectors = 32;

    public static int DefaultClusterSize(long volumeBytes) => volumeBytes switch
    {
        <= 260L << 20 => 512,
        <= 8L << 30 => 4096,
        <= 16L << 30 => 8192,
        <= 32L << 30 => 16384,
        _ => 32768,
    };

    public sealed record Layout(long TotalSectors, int SectorsPerCluster, uint FatSectors, long Clusters);

    public static Layout Compute(long volumeBytes, int bps, int clusterBytes)
    {
        if (clusterBytes % bps != 0 || clusterBytes / bps is < 1 or > 128) throw new ArgumentException("Invalid cluster size for this sector size.");
        long total = volumeBytes / bps;
        if (total > uint.MaxValue) throw new InvalidOperationException("FAT32 supports at most 2^32 sectors (2 TB with 512-byte sectors).");
        int spc = clusterBytes / bps;
        uint fat = 1;
        long clusters = 0;
        for (int iter = 0; iter < 20; iter++)
        {
            clusters = (total - ReservedSectors - 2L * fat) / spc;
            uint need = (uint)(((clusters + 2) * 4 + bps - 1) / bps);
            if (need == fat) break;
            fat = need;
        }
        if (clusters < 65525) throw new InvalidOperationException("The partition is too small for FAT32 with this cluster size. Pick a smaller cluster size or use FAT/exFAT.");
        if (clusters > 0x0FFFFFF5) throw new InvalidOperationException("Too many clusters for FAT32. Pick a larger cluster size.");
        return new Layout(total, spc, fat, clusters);
    }

    public static void Format(IBlockDevice dev, long volumeBytes, long hiddenSectors, string label, int clusterBytes = 0, uint? serial = null, IProgress<CopyProgress>? progress = null)
    {
        int bps = dev.SectorSize;
        Layout L;
        if (clusterBytes == 0)
        {
            // Start from the usual size and go smaller until there are enough clusters for FAT32.
            clusterBytes = Math.Max(DefaultClusterSize(volumeBytes), bps);
            while (true)
            {
                try { L = Compute(volumeBytes, bps, clusterBytes); break; }
                catch (InvalidOperationException) when (clusterBytes > bps) { clusterBytes /= 2; }
            }
        }
        else L = Compute(volumeBytes, bps, clusterBytes);
        uint id = serial ?? (uint)Random.Shared.NextInt64(1, uint.MaxValue);
        string lbl = (label.Length == 0 ? "NO NAME" : label.ToUpperInvariant()).PadRight(11)[..11];

        // 1. Zero the reserved area, both FATs and the root directory cluster.
        long dataStartSector = ReservedSectors + 2L * L.FatSectors;
        long zeroBytes = (dataStartSector + L.SectorsPerCluster) * bps;
        int chunk = 4 * 1024 * 1024;
        using (var zero = new AlignedBuffer(chunk))
        {
            for (long off = 0; off < zeroBytes; off += chunk)
            {
                int n = (int)Math.Min(chunk, zeroBytes - off);
                dev.Write(off, zero.Span[..n]);
                progress?.Report(new CopyProgress(off + n, zeroBytes, 0));
            }
        }

        using var buf = new AlignedBuffer(bps);
        var s = buf.Span;

        // 2. Boot sector (sector 0) and its backup (sector 6).
        s.Clear();
        s[0] = 0xEB; s[1] = 0x58; s[2] = 0x90;
        Encoding.ASCII.GetBytes("MSWIN4.1").CopyTo(s[3..]);
        BinaryPrimitives.WriteUInt16LittleEndian(s[0x0B..], (ushort)bps);
        s[0x0D] = (byte)L.SectorsPerCluster;
        BinaryPrimitives.WriteUInt16LittleEndian(s[0x0E..], ReservedSectors);
        s[0x10] = 2;
        s[0x15] = 0xF8;
        BinaryPrimitives.WriteUInt16LittleEndian(s[0x18..], 63);
        BinaryPrimitives.WriteUInt16LittleEndian(s[0x1A..], 255);
        BinaryPrimitives.WriteUInt32LittleEndian(s[0x1C..], checked((uint)hiddenSectors));
        BinaryPrimitives.WriteUInt32LittleEndian(s[0x20..], (uint)L.TotalSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(s[0x24..], L.FatSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(s[0x2C..], 2); // root cluster
        BinaryPrimitives.WriteUInt16LittleEndian(s[0x30..], 1); // FSInfo sector
        BinaryPrimitives.WriteUInt16LittleEndian(s[0x32..], 6); // backup boot sector
        s[0x40] = 0x80;
        s[0x42] = 0x29;
        BinaryPrimitives.WriteUInt32LittleEndian(s[0x43..], id);
        Encoding.ASCII.GetBytes(lbl).CopyTo(s[0x47..]);
        Encoding.ASCII.GetBytes("FAT32   ").CopyTo(s[0x52..]);
        s[0x5A] = 0xF4; s[0x5B] = 0xEB; s[0x5C] = 0xFD; // not bootable: hlt; jmp $-1
        s[510] = 0x55; s[511] = 0xAA;
        dev.Write(0, s);
        dev.Write(6L * bps, s);

        // 3. FSInfo (sector 1) and its backup (sector 7).
        s.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(s, 0x41615252);
        BinaryPrimitives.WriteUInt32LittleEndian(s[484..], 0x61417272);
        BinaryPrimitives.WriteUInt32LittleEndian(s[488..], (uint)(L.Clusters - 1));
        BinaryPrimitives.WriteUInt32LittleEndian(s[492..], 3);
        BinaryPrimitives.WriteUInt32LittleEndian(s[508..], 0xAA550000);
        dev.Write(1L * bps, s);
        dev.Write(7L * bps, s);

        // 4. First sector of each FAT: media byte, end-of-chain marker, root directory end-of-chain.
        s.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(s, 0x0FFFFFF8);
        BinaryPrimitives.WriteUInt32LittleEndian(s[4..], 0x0FFFFFFF);
        BinaryPrimitives.WriteUInt32LittleEndian(s[8..], 0x0FFFFFFF);
        dev.Write((long)ReservedSectors * bps, s);
        dev.Write(((long)ReservedSectors + L.FatSectors) * bps, s);

        // 5. Volume label entry in the root directory.
        s.Clear();
        Encoding.ASCII.GetBytes(lbl).CopyTo(s);
        s[11] = 0x08;
        dev.Write(dataStartSector * bps, s);
        dev.Flush();
    }
}
