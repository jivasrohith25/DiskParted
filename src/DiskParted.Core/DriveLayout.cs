using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DiskParted.Core;

/// <summary>
/// DRIVE_LAYOUT_INFORMATION_EX kept as raw bytes, so fields we do not touch (names,
/// attributes, type GUIDs) go back to Windows exactly as they came out.
///
/// Header (48 bytes): PartitionStyle@0, PartitionCount@4, then a union at @8:
///   MBR: Signature@8, CheckSum@12
///   GPT: DiskId@8, StartingUsableOffset@24, UsableLength@32, MaxPartitionCount@40
/// Each PARTITION_INFORMATION_EX is 144 bytes:
///   PartitionStyle@0, StartingOffset@8, PartitionLength@16, PartitionNumber@24, RewritePartition@28,
///   union @32:
///     MBR: PartitionType@32 (byte), BootIndicator@33, RecognizedPartition@34, HiddenSectors@36, PartitionId@40
///     GPT: PartitionType@32 (GUID), PartitionId@48, Attributes@64, Name@72 (36 WCHARs)
/// x64 and x86 agree on these offsets.
/// </summary>
public sealed class DriveLayout
{
    public const int PartitionStyleMbr = 0, PartitionStyleGpt = 1, PartitionStyleRaw = 2;
    public const int HeaderSize = 48, EntrySize = 144;

    public byte[] Raw { get; private set; }

    public DriveLayout(byte[] raw) => Raw = raw;

    public int Style => BinaryPrimitives.ReadInt32LittleEndian(Raw.AsSpan(0));
    public int Count => BinaryPrimitives.ReadInt32LittleEndian(Raw.AsSpan(4));
    public int UsedSize => HeaderSize + Count * EntrySize;
    public bool IsGpt => Style == PartitionStyleGpt;
    public bool IsMbr => Style == PartitionStyleMbr;

    // ---- header ----
    public Guid DiskId { get => new(Raw.AsSpan(8, 16)); set => value.TryWriteBytes(Raw.AsSpan(8, 16)); }
    public uint MbrSignature { get => BinaryPrimitives.ReadUInt32LittleEndian(Raw.AsSpan(8)); set => BinaryPrimitives.WriteUInt32LittleEndian(Raw.AsSpan(8), value); }
    public long GptStartingUsableOffset => BinaryPrimitives.ReadInt64LittleEndian(Raw.AsSpan(24));
    public long GptUsableLength => BinaryPrimitives.ReadInt64LittleEndian(Raw.AsSpan(32));

    private Span<byte> Entry(int i)
    {
        if ((uint)i >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(i));
        return Raw.AsSpan(HeaderSize + i * EntrySize, EntrySize);
    }

    // ---- common entry fields ----
    public long GetStart(int i) => BinaryPrimitives.ReadInt64LittleEndian(Entry(i)[8..]);
    public void SetStart(int i, long v) => BinaryPrimitives.WriteInt64LittleEndian(Entry(i)[8..], v);
    public long GetLength(int i) => BinaryPrimitives.ReadInt64LittleEndian(Entry(i)[16..]);
    public void SetLength(int i, long v) => BinaryPrimitives.WriteInt64LittleEndian(Entry(i)[16..], v);
    public int GetNumber(int i) => BinaryPrimitives.ReadInt32LittleEndian(Entry(i)[24..]);

    // ---- GPT entry fields ----
    public Guid GetType(int i) => new(Entry(i).Slice(32, 16));
    public void SetType(int i, Guid g) => g.TryWriteBytes(Entry(i).Slice(32, 16));
    public Guid GetId(int i) => new(Entry(i).Slice(48, 16));
    public void SetId(int i, Guid g) => g.TryWriteBytes(Entry(i).Slice(48, 16));
    public ulong GetAttributes(int i) => BinaryPrimitives.ReadUInt64LittleEndian(Entry(i)[64..]);
    public void SetAttributes(int i, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(Entry(i)[64..], v);
    public string GetName(int i) => Encoding.Unicode.GetString(Entry(i).Slice(72, 72)).TrimEnd('\0');
    public void SetName(int i, string name)
    {
        var dst = Entry(i).Slice(72, 72);
        dst.Clear();
        var bytes = Encoding.Unicode.GetBytes(name.Length > 35 ? name[..35] : name);
        bytes.CopyTo(dst);
    }

    // ---- MBR entry fields ----
    public byte GetMbrType(int i) => Entry(i)[32];
    public void SetMbrType(int i, byte t) => Entry(i)[32] = t;
    public bool GetBootIndicator(int i) => Entry(i)[33] != 0;
    public void SetBootIndicator(int i, bool v) => Entry(i)[33] = (byte)(v ? 1 : 0);
    public uint GetHiddenSectors(int i) => BinaryPrimitives.ReadUInt32LittleEndian(Entry(i)[36..]);
    public void SetHiddenSectors(int i, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(Entry(i)[36..], v);

    /// <summary>True for real partitions (not empty MBR slots).</summary>
    public bool IsUsed(int i) => IsGpt ? GetType(i) != Guid.Empty : GetMbrType(i) != 0 && GetLength(i) > 0;

    public static bool IsExtendedType(byte t) => t is 0x05 or 0x0F or 0x85;

    public int IndexOf(Guid partitionId)
    {
        for (int i = 0; i < Count; i++)
            if (IsGpt && GetId(i) == partitionId) return i;
        return -1;
    }

    public int IndexOfStart(long start)
    {
        for (int i = 0; i < Count; i++)
            if (IsUsed(i) && GetStart(i) == start && !(IsMbr && IsExtendedType(GetMbrType(i)))) return i;
        return -1;
    }

    public IEnumerable<int> UsedIndices() => Enumerable.Range(0, Count).Where(IsUsed);

    // ---- building ----

    private static DriveLayout Empty(int style, int count)
    {
        var raw = new byte[HeaderSize + count * EntrySize];
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(0), style);
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(4), count);
        for (int i = 0; i < count; i++)
            BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(HeaderSize + i * EntrySize), style);
        return new DriveLayout(raw);
    }

    public DriveLayout Clone() => new((byte[])Raw.Clone());

    /// <summary>A copy of this layout's header with a different number of entries; existing entries are kept.</summary>
    public DriveLayout WithCount(int count)
    {
        var l = Empty(Style, count);
        Raw.AsSpan(8, HeaderSize - 8).CopyTo(l.Raw.AsSpan(8));
        int keep = Math.Min(count, Count);
        Raw.AsSpan(HeaderSize, keep * EntrySize).CopyTo(l.Raw.AsSpan(HeaderSize));
        return l;
    }

    public int AddGpt(long start, long length, Guid type, Guid id, string name, ulong attributes = 0)
    {
        if (!IsGpt) throw new InvalidOperationException("Not a GPT layout.");
        var l = WithCount(Count + 1);
        Raw = l.Raw;
        int i = Count - 1;
        SetStart(i, start); SetLength(i, length); SetType(i, type); SetId(i, id); SetName(i, name); SetAttributes(i, attributes);
        return i;
    }

    /// <summary>Puts a primary partition in a free MBR slot (slots 0-3).</summary>
    public int AddMbrPrimary(long start, long length, byte type, int sectorSize, bool boot = false)
    {
        if (!IsMbr) throw new InvalidOperationException("Not an MBR layout.");
        for (int i = 0; i < Math.Min(4, Count); i++)
        {
            if (IsUsed(i)) continue;
            SetStart(i, start); SetLength(i, length); SetMbrType(i, type); SetBootIndicator(i, boot);
            SetHiddenSectors(i, checked((uint)(start / sectorSize)));
            Entry(i)[34] = 1; // RecognizedPartition
            return i;
        }
        throw new InvalidOperationException("All four MBR primary partition slots are in use.");
    }

    public static DriveLayout NewGpt(Guid diskId, long usableStart, long usableLength)
    {
        var l = Empty(PartitionStyleGpt, 0);
        l.DiskId = diskId;
        BinaryPrimitives.WriteInt64LittleEndian(l.Raw.AsSpan(24), usableStart);
        BinaryPrimitives.WriteInt64LittleEndian(l.Raw.AsSpan(32), usableLength);
        BinaryPrimitives.WriteInt32LittleEndian(l.Raw.AsSpan(40), 128);
        return l;
    }

    public static DriveLayout NewMbr(uint signature)
    {
        var l = Empty(PartitionStyleMbr, 4);
        l.MbrSignature = signature;
        return l;
    }

    // ---- Windows I/O ----

    public static DriveLayout Read(SafeFileHandle disk)
    {
        int size = HeaderSize + EntrySize * 256;
        while (true)
        {
            var buf = new byte[size];
            if (Native.DeviceIoControl(disk, Native.IOCTL_DISK_GET_DRIVE_LAYOUT_EX, null, 0, buf, size, out _, IntPtr.Zero))
                return new DriveLayout(buf);
            int err = Marshal.GetLastWin32Error();
            if ((err == Native.ERROR_INSUFFICIENT_BUFFER || err == Native.ERROR_MORE_DATA) && size < 4_000_000) { size *= 2; continue; }
            throw new Win32Exception(err, "Reading the partition table failed");
        }
    }

    public void Write(SafeFileHandle disk)
    {
        for (int i = 0; i < Count; i++) Entry(i)[28] = 1; // RewritePartition
        if (!Native.DeviceIoControl(disk, Native.IOCTL_DISK_SET_DRIVE_LAYOUT_EX, Raw, UsedSize, null, 0, out _, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Writing the partition table failed");
        Native.Ioctl(disk, Native.IOCTL_DISK_UPDATE_PROPERTIES);
    }

    /// <summary>
    /// IOCTL_DISK_CREATE_DISK: gives the disk a new, empty partition table of the given style.
    /// The data in the partitions is not touched, only the table.
    /// </summary>
    public static void CreateDisk(SafeFileHandle disk, int style, Guid gptDiskId, uint mbrSignature)
    {
        var buf = new byte[24];
        BinaryPrimitives.WriteInt32LittleEndian(buf, style);
        if (style == PartitionStyleGpt)
        {
            gptDiskId.TryWriteBytes(buf.AsSpan(4, 16));
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(20), 128);
        }
        else BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), mbrSignature);
        if (!Native.DeviceIoControl(disk, Native.IOCTL_DISK_CREATE_DISK, buf, buf.Length, null, 0, out _, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Creating the new partition table failed");
        Native.Ioctl(disk, Native.IOCTL_DISK_UPDATE_PROPERTIES);
    }

    public static uint NewMbrSignature()
    {
        Span<byte> b = stackalloc byte[4];
        System.Security.Cryptography.RandomNumberGenerator.Fill(b);
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(b);
        return v == 0 ? 1u : v;
    }
}

/// <summary>Well-known partition type IDs.</summary>
public static class PartitionTypes
{
    public static readonly Guid BasicData = new("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7");
    public static readonly Guid Efi = new("c12a7328-f81f-11d2-ba4b-00a0c93ec93b");
    public static readonly Guid Msr = new("e3c9e316-0b5c-4db8-817d-f92df00215ae");
    public static readonly Guid Recovery = new("de94bba4-06d1-4d40-a16a-bfd50179d6ac");
    public static readonly Guid LinuxData = new("0fc63daf-8483-4772-8e79-3d69d8477de4");
    public static readonly Guid LinuxSwap = new("0657fd6d-a4ab-43c4-84e5-0933c84b4f4f");
    public static readonly Guid LdmMetadata = new("5808c8aa-7e8f-42e0-85d2-e1e90434cfb3");
    public static readonly Guid LdmData = new("af9b60a0-1431-4f62-bc68-3311714a69ad");

    public const ulong GptAttrRequired = 0x0000000000000001;
    public const ulong GptAttrNoDriveLetter = 0x8000000000000000;
    public const ulong GptAttrHidden = 0x4000000000000000;
    public const ulong GptAttrReadOnly = 0x1000000000000000;

    public static string GptName(Guid t) =>
        t == BasicData ? "Basic data" : t == Efi ? "EFI System" : t == Msr ? "Microsoft Reserved" : t == Recovery ? "Recovery" :
        t == LinuxData ? "Linux" : t == LinuxSwap ? "Linux swap" : t == LdmMetadata || t == LdmData ? "Dynamic (LDM)" : t.ToString("B");

    public static string MbrName(int t) => t switch
    {
        0x01 or 0x04 or 0x06 or 0x0E => "FAT",
        0x07 => "NTFS / exFAT",
        0x0B or 0x0C => "FAT32",
        0x05 or 0x0F => "Extended",
        0x11 or 0x14 or 0x16 or 0x1B or 0x1C or 0x1E or 0x17 => "Hidden",
        0x27 => "Recovery",
        0x42 => "Dynamic (LDM)",
        0x82 => "Linux swap",
        0x83 => "Linux",
        0xEE => "GPT protective",
        0xEF => "EFI System",
        _ => $"0x{t:X2}",
    };

    /// <summary>MBR type byte for a file system.</summary>
    public static byte MbrTypeFor(string? fs) => fs?.ToUpperInvariant() switch
    {
        "FAT32" => 0x0C,
        "FAT" or "FAT16" => 0x0E,
        _ => 0x07,
    };
}
