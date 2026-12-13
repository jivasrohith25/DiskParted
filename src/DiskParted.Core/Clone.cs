using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DiskParted.Core;

/// <summary>A Volume Shadow Copy: a frozen, consistent view of a volume that is in use (such as C:).</summary>
public sealed class ShadowCopy : IDisposable
{
    public string Id { get; }
    public string DevicePath { get; }
    private ShadowCopy(string id, string device) { Id = id; DevicePath = device; }

    public static ShadowCopy Create(string volumePath, Action<string> log)
    {
        string vol = volumePath.EndsWith('\\') ? volumePath : volumePath + "\\";
        log($"Creating a shadow copy of {vol} ...");
        string r = PowerShell.Run($$"""
            $ErrorActionPreference = 'Stop'
            $r = Invoke-CimMethod -ClassName Win32_ShadowCopy -MethodName Create -Arguments @{ Volume = {{PowerShell.Q(vol)}}; Context = 'ClientAccessible' }
            if ($r.ReturnValue -ne 0) { throw "Volume Shadow Copy failed with code $($r.ReturnValue)." }
            $s = Get-CimInstance Win32_ShadowCopy | Where-Object { $_.ID -eq $r.ShadowID }
            "$($s.ID)|$($s.DeviceObject)"
            """, TimeSpan.FromMinutes(10));
        var parts = r.Split('|');
        log($"Shadow copy ready: {parts[1]}");
        return new ShadowCopy(parts[0], parts[1]);
    }

    public void Dispose()
    {
        try { PowerShell.Run($"Get-CimInstance Win32_ShadowCopy | Where-Object {{ $_.ID -eq {PowerShell.Q(Id)} }} | Remove-CimInstance"); }
        catch { /* Windows removes client-accessible shadows eventually; nothing more to do */ }
    }
}

/// <summary>Which clusters of an NTFS volume hold data.</summary>
public static class VolumeBitmap
{
    private const uint FSCTL_GET_VOLUME_BITMAP = 0x0009006F;

    /// <summary>Runs of allocated clusters as (first cluster, cluster count).</summary>
    public static List<(long Start, long Count)> AllocatedRuns(SafeFileHandle volume, out long totalClusters)
    {
        var runs = new List<(long, long)>();
        const int bitmapBytes = 1 << 20;
        var outBuf = new byte[16 + bitmapBytes];
        var inBuf = new byte[8];
        long lcn = 0;
        totalClusters = 0;
        long runStart = -1;
        while (true)
        {
            BinaryPrimitives.WriteInt64LittleEndian(inBuf, lcn);
            bool ok = Native.DeviceIoControl(volume, FSCTL_GET_VOLUME_BITMAP, inBuf, 8, outBuf, outBuf.Length, out int returned, IntPtr.Zero);
            int err = ok ? 0 : Marshal.GetLastWin32Error();
            if (!ok && err != Native.ERROR_MORE_DATA) throw new Win32Exception(err, "Reading the volume bitmap failed");
            long start = BinaryPrimitives.ReadInt64LittleEndian(outBuf);
            long size = BinaryPrimitives.ReadInt64LittleEndian(outBuf.AsSpan(8));
            totalClusters = start + size;
            long bits = Math.Min(size, (long)(returned - 16) * 8);
            for (long b = 0; b < bits; b++)
            {
                bool used = (outBuf[16 + (b >> 3)] & (1 << (int)(b & 7))) != 0;
                long c = start + b;
                if (used && runStart < 0) runStart = c;
                else if (!used && runStart >= 0) { runs.Add((runStart, c - runStart)); runStart = -1; }
            }
            lcn = start + bits;
            if (ok || bits == 0) break;
        }
        if (runStart >= 0) runs.Add((runStart, totalClusters - runStart));
        return runs;
    }

    /// <summary>Byte ranges to copy: allocated clusters, merged when the gap is small, plus everything past the last cluster.</summary>
    public static List<(long Offset, long Length)> CopyRanges(List<(long Start, long Count)> runs, long totalClusters, int clusterSize, long partitionLength, int sectorSize)
    {
        var ranges = new List<(long, long)>();
        foreach (var (s, c) in runs)
        {
            long off = s * clusterSize, len = c * clusterSize;
            if (ranges.Count > 0 && off - (ranges[^1].Item1 + ranges[^1].Item2) < 1024 * 1024)
                ranges[^1] = (ranges[^1].Item1, off + len - ranges[^1].Item1);
            else ranges.Add((off, len));
        }
        long tail = totalClusters * clusterSize;
        if (tail < partitionLength) ranges.Add((tail, partitionLength - tail));
        // keep every range inside the partition and sector aligned
        return ranges.Select(r => (r.Item1, Math.Min(r.Item2, partitionLength - r.Item1)))
                     .Where(r => r.Item2 > 0)
                     .Select(r => (r.Item1, r.Item2 - r.Item2 % sectorSize)).Where(r => r.Item2 > 0).ToList();
    }
}

/// <summary>A readable, consistent view of one partition's contents.</summary>
public sealed class PartitionSource : IDisposable
{
    private readonly List<IDisposable> _owned = new();
    public required IBlockDevice Device { get; init; }
    public long Offset { get; init; }
    /// <summary>How much of the partition can be read from <see cref="Device"/>; the rest comes from <see cref="TailDevice"/>.</summary>
    public long ReadableLength { get; init; }
    public IBlockDevice? TailDevice { get; init; }
    public long TailDeviceOffset { get; init; }
    public SafeFileHandle? BitmapHandle { get; init; }
    public long Length { get; init; }
    public string How { get; init; } = "";

    internal void Own(IDisposable d) => _owned.Add(d);
    public void Dispose() { for (int i = _owned.Count - 1; i >= 0; i--) _owned[i].Dispose(); }

    /// <summary>
    /// Opens a partition for copying. In order of preference: lock it (nothing else can change it),
    /// a shadow copy (for volumes in use such as C:), or read it live (EFI and other small partitions).
    /// </summary>
    public static PartitionSource Open(StorageSnapshot snap, PartitionInfo p, Action<string> log)
    {
        var disk = snap.Disk(p.DiskNumber);
        var dev = new RawDiskDevice(disk.Number, disk.LogicalSectorSize, readOnly: true);
        var vol = snap.VolumeOf(p);
        try
        {
            if (p.VolumePath is { } vp && Safety.OfflineBlockers(snap, p).Count == 0 && VolumeLock.TryLockMounted(vp) is { } lk)
            {
                var src = new PartitionSource { Device = dev, Offset = p.Offset, ReadableLength = p.Size, Length = p.Size, BitmapHandle = vol?.FileSystem == "NTFS" ? lk.Handle : null, How = "locked" };
                src.Own(dev); src.Own(lk);
                return src;
            }
            if (p.VolumePath is { } vp2 && vol?.FileSystem == "NTFS")
            {
                using (var probe = new AlignedBuffer(4096))
                {
                    dev.Read(p.Offset, probe.Span[..dev.SectorSize]);
                    if (BootSector.Detect(probe.Span[..dev.SectorSize]) == FsKind.BitLocker)
                        throw new InvalidOperationException($"{p.Describe(vol)} is BitLocker encrypted. Turn BitLocker off (or decrypt) before copying it.");
                }
                var shadow = ShadowCopy.Create(vp2, log);
                var sdev = new RawDevice(shadow.DevicePath, disk.LogicalSectorSize, readOnly: true);
                long len;
                try { len = Math.Min(sdev.Length, p.Size); } catch { len = p.Size - disk.LogicalSectorSize; }
                len -= len % disk.LogicalSectorSize;
                var src = new PartitionSource
                {
                    Device = sdev, Offset = 0, ReadableLength = len, Length = p.Size,
                    TailDevice = dev, TailDeviceOffset = p.Offset, BitmapHandle = sdev.Handle, How = "shadow copy",
                };
                src.Own(dev); src.Own(shadow); src.Own(sdev);
                return src;
            }
            log($"Reading {p.Describe(vol)} while it is online (it cannot be locked or snapshotted).");
            var live = new PartitionSource { Device = dev, Offset = p.Offset, ReadableLength = p.Size, Length = p.Size, How = "live" };
            live.Own(dev);
            return live;
        }
        catch
        {
            dev.Dispose();
            throw;
        }
    }

    /// <summary>Copies the partition to <paramref name="dst"/> at <paramref name="dstOffset"/>. Returns bytes copied.</summary>
    public long CopyTo(IBlockDevice dst, long dstOffset, bool usedOnly, Action<string> log, IProgress<CopyProgress>? progress, CancellationToken cancel)
    {
        int ss = Device.SectorSize;
        var ranges = new List<(long Offset, long Length)>();
        if (usedOnly && BitmapHandle != null)
        {
            try
            {
                int cluster = ClusterSize();
                var runs = VolumeBitmap.AllocatedRuns(BitmapHandle, out long clusters);
                ranges = VolumeBitmap.CopyRanges(runs, clusters, cluster, Length, ss);
                log($"Copying only used space: {Format.Size(ranges.Sum(r => r.Length))} of {Format.Size(Length)}.");
            }
            catch (Exception ex)
            {
                log($"Could not read which clusters are in use ({ex.Message}); copying every sector instead.");
                ranges.Clear();
            }
        }
        if (ranges.Count == 0) ranges.Add((0, Length));

        long total = ranges.Sum(r => r.Length), done = 0;
        foreach (var (off, len) in ranges)
        {
            // The part of this range we can read from the main device, then any tail from the live disk.
            long a = Math.Min(len, Math.Max(0, ReadableLength - off));
            if (a > 0) BlockMover.Copy(Device, Offset + off, dst, dstOffset + off, a, progress, true, cancel, done, total);
            if (len > a)
            {
                if (TailDevice == null) throw new InvalidOperationException("Part of the partition could not be read.");
                BlockMover.Copy(TailDevice, TailDeviceOffset + off + a, dst, dstOffset + off + a, len - a, progress, true, cancel, done + a, total);
            }
            done += len;
        }
        return total;
    }

    private int ClusterSize()
    {
        using var b = new AlignedBuffer(4096);
        var s = b.Span[..Device.SectorSize];
        Device.Read(Offset, s);
        int bps = BootSector.BytesPerSector(s);
        int spcRaw = s[0x0D];
        int spc = spcRaw <= 0x80 ? spcRaw : 1 << (256 - spcRaw);
        return bps * spc;
    }
}

/// <summary>Disk and partition copies: Clone Partition, Clone Disk and Migrate OS.</summary>
public sealed class Cloner
{
    private readonly Action<string> _log;
    private readonly IProgress<CopyProgress>? _progress;
    private readonly CancellationToken _cancel;

    public Cloner(Action<string> log, IProgress<CopyProgress>? progress, CancellationToken cancel = default)
    {
        _log = log; _progress = progress; _cancel = cancel;
    }

    public sealed record Mapping(long SrcOffset, long DstOffset, long DstSize);

    /// <summary>Copies a partition into unallocated space (on any disk), creating the new partition there.</summary>
    public void ClonePartition(int srcDisk, long srcOffset, int dstDisk, long dstOffset, long dstSize, bool usedOnly)
    {
        var snap = StorageSnapshot.Query();
        var p = snap.Find(srcDisk, srcOffset) ?? throw new InvalidOperationException("Source partition not found.");
        var sd = snap.Disk(srcDisk);
        var dd = snap.Disk(dstDisk);
        if (sd.LogicalSectorSize != dd.LogicalSectorSize) throw new InvalidOperationException("The two disks use different sector sizes; the copy would not be readable.");
        if (dstSize < p.Size) throw new InvalidOperationException("The target must be at least as large as the source partition.");

        Guid? gptType = dd.IsGpt ? (p.GptTypeGuid ?? PartitionTypes.BasicData) : null;
        int? mbrType = dd.IsMbr ? (p.MbrType ?? PartitionTypes.MbrTypeFor(snap.VolumeOf(p)?.FileSystem)) : null;
        if (gptType == PartitionTypes.Efi || gptType == PartitionTypes.Msr) gptType = PartitionTypes.BasicData;
        long actual = DiskOps.Create(dstDisk, dstOffset, p.Size, gptType, mbrType, false, _log);

        var after = StorageSnapshot.Query();
        var target = after.Find(dstDisk, actual) ?? throw new InvalidOperationException("The new partition did not appear.");
        using (var src = PartitionSource.Open(snap, p, _log))
        using (var dst = new RawDiskDevice(dstDisk, dd.LogicalSectorSize))
        using (VolumeLock.ForPartition(target, () => true, _log))
        {
            _log($"Copying {p.Describe(snap.VolumeOf(p))} ({src.How}) ...");
            src.CopyTo(dst, actual, usedOnly, _log, _progress, _cancel);
            if (Safety.ProbeFileSystem(dst, actual) is FsKind.Ntfs or FsKind.Fat32 or FsKind.Fat16 or FsKind.ExFat)
                BootSector.PatchPartitionStart(dst, actual, p.Size, _log);
        }
        StorageSnapshot.RefreshWindowsCache();
        if (dstSize > p.Size && snap.VolumeOf(p)?.FileSystem == "NTFS")
            DiskOps.Resize(dstDisk, actual, Units.AlignDown(dstSize, dd.LogicalSectorSize), _log, retries: 6);
        try { DiskOps.SetLetter(dstDisk, actual, "*", _log); } catch (Exception ex) { _log("Could not give the copy a drive letter: " + ex.Message); }
        _log("Partition copy finished.");
    }

    /// <summary>
    /// Copies partitions of one disk to another disk, replacing everything on the target.
    /// Writes a new partition table with new disk and partition IDs, so both disks can stay connected.
    /// </summary>
    public void CloneDisk(int srcDisk, int dstDisk, IReadOnlyList<Mapping> map, bool usedOnly, long growDstOffset, bool makeBootable)
    {
        var snap = StorageSnapshot.Query();
        var sd = snap.Disk(srcDisk);
        var dd = snap.Disk(dstDisk);
        if (srcDisk == dstDisk) throw new InvalidOperationException("Source and target are the same disk.");
        if (dd.IsBoot || dd.IsSystem || snap.PartitionsOn(dstDisk).Any(x => x.IsBoot || x.IsSystem)) throw new InvalidOperationException("The target disk holds the running Windows.");
        if (sd.LogicalSectorSize != dd.LogicalSectorSize) throw new InvalidOperationException("The two disks use different sector sizes; the copy would not be readable.");
        if (!sd.IsGpt && !sd.IsMbr) throw new InvalidOperationException("The source disk has no partition table.");
        foreach (var t in snap.PartitionsOn(dstDisk))
            if (t.DriveLetter != "" && Safety.IsOnDrive(AppContext.BaseDirectory, t.DriveLetter)) throw new InvalidOperationException("This app is running from the target disk.");

        DriveLayout srcLayout;
        using (var sdev = new RawDiskDevice(srcDisk, sd.LogicalSectorSize, readOnly: true)) srcLayout = DriveLayout.Read(sdev.Handle);

        // 1. Empty the target so none of its sectors belong to a mounted volume.
        if (dd.IsOffline) DiskOps.SetDiskOffline(dstDisk, false, _log);
        if (dd.IsReadOnly) DiskOps.SetDiskReadOnly(dstDisk, false, _log);
        _log($"Removing all partitions from disk {dstDisk} ...");
        PowerShell.Run($"$ErrorActionPreference='Stop'\n$d = Get-Disk -Number {dstDisk}\nif (\"$($d.PartitionStyle)\" -ne 'RAW') {{ Clear-Disk -Number {dstDisk} -RemoveData -RemoveOEM -Confirm:$false }}\nUpdate-HostStorageCache");

        // 2. Copy each partition's contents into the raw target.
        Native.SetThreadExecutionState(Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED);
        try
        {
            using var dst = new RawDiskDevice(dstDisk, dd.LogicalSectorSize);
            long totalPlanned = map.Sum(m => snap.Find(srcDisk, m.SrcOffset)?.Size ?? 0);
            foreach (var m in map)
            {
                _cancel.ThrowIfCancellationRequested();
                var p = snap.Find(srcDisk, m.SrcOffset) ?? throw new InvalidOperationException($"Source partition at {m.SrcOffset} not found.");
                if (m.DstOffset + p.Size > dd.Size) throw new InvalidOperationException("The target disk is too small.");
                if (p.IsMsr) { _log("Skipping the Microsoft Reserved partition's contents (it holds no data)."); continue; }
                using var src = PartitionSource.Open(snap, p, _log);
                _log($"Copying {p.Describe(snap.VolumeOf(p))} [{p.KindName}], {Format.Size(p.Size)} ({src.How}) ...");
                src.CopyTo(dst, m.DstOffset, usedOnly, _log, _progress, _cancel);
                if (m.DstOffset != m.SrcOffset && Safety.ProbeFileSystem(dst, m.DstOffset) is FsKind.Ntfs or FsKind.Fat32 or FsKind.Fat16 or FsKind.ExFat)
                    BootSector.PatchPartitionStart(dst, m.DstOffset, p.Size, _log);
            }

            // 3. Write the new partition table.
            _log("Writing the partition table ...");
            if (srcLayout.IsGpt)
            {
                DriveLayout.CreateDisk(dst.Handle, DriveLayout.PartitionStyleGpt, Guid.NewGuid(), 0);
                var fresh = DriveLayout.Read(dst.Handle);
                var nl = DriveLayout.NewGpt(fresh.DiskId, fresh.GptStartingUsableOffset, fresh.GptUsableLength);
                foreach (var m in map)
                {
                    int i = srcLayout.IndexOfStart(m.SrcOffset);
                    if (i < 0) throw new InvalidOperationException("Source partition not found in its partition table.");
                    long len = srcLayout.GetLength(i);
                    if (m.DstOffset < fresh.GptStartingUsableOffset || m.DstOffset + len > fresh.GptStartingUsableOffset + fresh.GptUsableLength)
                        throw new InvalidOperationException("A partition does not fit inside the target disk's usable area.");
                    nl.AddGpt(m.DstOffset, len, srcLayout.GetType(i), Guid.NewGuid(), srcLayout.GetName(i), srcLayout.GetAttributes(i));
                }
                nl.Write(dst.Handle);
            }
            else
            {
                if (map.Any(m => m.DstOffset != m.SrcOffset)) throw new InvalidOperationException("MBR disks can only be cloned to the same positions.");
                var nl = srcLayout.Clone();
                nl.MbrSignature = DriveLayout.NewMbrSignature();
                // Drop entries we did not copy.
                var keep = map.Select(m => m.SrcOffset).ToHashSet();
                for (int i = 0; i < nl.Count; i++)
                    if (nl.IsUsed(i) && !DriveLayout.IsExtendedType(nl.GetMbrType(i)) && !keep.Contains(nl.GetStart(i)))
                    { nl.SetMbrType(i, 0); nl.SetLength(i, 0); nl.SetStart(i, 0); }
                DriveLayout.CreateDisk(dst.Handle, DriveLayout.PartitionStyleMbr, Guid.Empty, nl.MbrSignature);
                nl.Write(dst.Handle);
                CopyMbrBootCode(srcDisk, sd.LogicalSectorSize, dst);
            }
        }
        finally { Native.SetThreadExecutionState(Native.ES_CONTINUOUS); }

        StorageSnapshot.RefreshWindowsCache();
        Thread.Sleep(2000);
        if (growDstOffset >= 0) DiskOps.Resize(dstDisk, growDstOffset, -1, _log, retries: 6);
        if (makeBootable) MakeBootable(dstDisk);
        _log("Disk copy finished.");
    }

    private void CopyMbrBootCode(int srcDisk, int ss, RawDiskDevice dst)
    {
        using var src = new RawDiskDevice(srcDisk, ss, readOnly: true);
        using var a = new AlignedBuffer(ss);
        using var b = new AlignedBuffer(ss);
        src.Read(0, a.Span);
        dst.Read(0, b.Span);
        a.Span[..440].CopyTo(b.Span);
        dst.Write(0, b.Span);
        dst.Flush();
    }

    /// <summary>Migrate OS: copies the EFI, MSR, Windows and recovery partitions of the running system to another disk.</summary>
    public void MigrateOs(int dstDisk, bool usedOnly)
    {
        var snap = StorageSnapshot.Query();
        var plan = PlanMigration(snap, dstDisk);
        if (plan.Error != null) throw new InvalidOperationException(plan.Error);
        CloneDisk(plan.SourceDisk, dstDisk, plan.Map, usedOnly, plan.WindowsDstOffset, makeBootable: true);
    }

    public sealed record MigrationPlan(int SourceDisk, List<Mapping> Map, long WindowsDstOffset, long Needed, string? Error);

    public static MigrationPlan PlanMigration(StorageSnapshot snap, int dstDisk)
    {
        var win = snap.Partitions.FirstOrDefault(p => p.IsBoot);
        if (win == null) return new(-1, new(), -1, 0, "Could not find the Windows partition.");
        var sd = snap.Disk(win.DiskNumber);
        var dd = snap.Disks.FirstOrDefault(d => d.Number == dstDisk);
        if (dd == null) return new(sd.Number, new(), -1, 0, "Target disk not found.");
        if (!sd.IsGpt) return new(sd.Number, new(), -1, 0, "Migrating Windows is supported from GPT (UEFI) system disks. Convert the system disk to GPT first.");
        if (dd.Number == sd.Number) return new(sd.Number, new(), -1, 0, "Pick a different disk than the one Windows runs from.");
        if (dd.LogicalSectorSize != sd.LogicalSectorSize) return new(sd.Number, new(), -1, 0, "The target disk uses a different sector size.");

        var parts = snap.PartitionsOn(sd.Number);
        var efi = parts.FirstOrDefault(p => p.IsSystem || p.IsEfi);
        if (efi == null) return new(sd.Number, new(), -1, 0, "The EFI system partition is not on the Windows disk.");
        var msr = parts.FirstOrDefault(p => p.IsMsr);
        var rec = parts.Where(p => p.IsRecovery && p.Offset > win.Offset).ToList();
        var vol = snap.VolumeOf(win);

        var map = new List<Mapping>();
        long pos = StorageSnapshot.MiB;
        map.Add(new(efi.Offset, pos, efi.Size)); pos = Units.AlignUp(pos + efi.Size);
        if (msr != null) { map.Add(new(msr.Offset, pos, msr.Size)); pos = Units.AlignUp(pos + msr.Size); }
        long winDst = pos;
        long end = Units.AlignDown(dd.Size - StorageSnapshot.MiB);
        var recMaps = new List<Mapping>();
        foreach (var r in rec.OrderByDescending(r => r.Offset))
        {
            end = Units.AlignDown(end - r.Size);
            recMaps.Insert(0, new(r.Offset, end, r.Size));
        }
        map.Add(new(win.Offset, winDst, win.Size));
        map.AddRange(recMaps);
        long needed = winDst + win.Size + rec.Sum(r => Units.AlignUp(r.Size)) + 2 * StorageSnapshot.MiB;
        if (winDst + win.Size > end)
        {
            string used = vol != null ? $" It uses {Format.Size(vol.Used)}; shrink {win.Describe(vol)} to below {Format.Size(end - winDst)} first (Resize/Move), then try again." : "";
            return new(sd.Number, map, winDst, needed, $"The target disk is too small for the Windows partition ({Format.Size(win.Size)}).{used}");
        }
        return new(sd.Number, map, winDst, needed, null);
    }

    /// <summary>Makes the Windows copy on a disk boot by itself: drive letter mapping and fresh boot files.</summary>
    public void MakeBootable(int disk)
    {
        _log("Making the copy bootable ...");
        var snap = StorageSnapshot.Query();
        var parts = snap.PartitionsOn(disk);
        var efi = parts.FirstOrDefault(p => p.IsEfi) ?? throw new InvalidOperationException("No EFI partition on the target.");
        // The Windows copy is the basic data partition with a Windows folder; find it by mounting.
        char s = DiskOps.FreeLetter();
        Proc.DiskPart($"select disk {disk}\nselect partition {efi.PartitionNumber}\nassign letter={s}\n", _log);
        char? w = null;
        try
        {
            foreach (var p in parts.Where(p => p.IsBasicData))
            {
                string letter = p.DriveLetter;
                if (letter == "")
                {
                    char c = DiskOps.FreeLetter();
                    Proc.DiskPart($"select disk {disk}\nselect partition {p.PartitionNumber}\nassign letter={c}\n", _log);
                    letter = c.ToString();
                }
                if (File.Exists($@"{letter}:\Windows\System32\config\SYSTEM")) { w = letter[0]; break; }
            }
            if (w == null) throw new InvalidOperationException("The Windows copy was not found on the target disk.");
            var winPart = StorageSnapshot.Query().Partitions.First(p => p.DiskNumber == disk && p.DriveLetter == w.ToString());
            var guid = winPart.PartitionGuid ?? throw new InvalidOperationException("The Windows copy has no partition ID.");

            // The copied Windows remembers C: by the partition ID of the original. Point C: at the copy.
            string hive = @"HKLM\PM_CLONE_SYSTEM";
            if (Proc.Run("reg.exe", $"load {hive} \"{w}:\\Windows\\System32\\config\\SYSTEM\"", _log, TimeSpan.FromMinutes(2)) != 0)
                throw new InvalidOperationException("Could not open the copied Windows registry.");
            try
            {
                string hex = Convert.ToHexString("DMIO:ID:"u8.ToArray()) + Convert.ToHexString(guid.ToByteArray());
                if (Proc.Run("reg.exe", $"add {hive}\\MountedDevices /v \"\\DosDevices\\C:\" /t REG_BINARY /d {hex} /f", _log) != 0)
                    throw new InvalidOperationException("Could not update the copied Windows' drive letters.");
            }
            finally
            {
                GC.Collect();
                Proc.Run("reg.exe", $"unload {hive}", _log, TimeSpan.FromMinutes(2));
            }

            // Fresh boot files on the copy's EFI partition. /addlast keeps the current disk first in the boot order.
            int code = Proc.Run("bcdboot.exe", $"{w}:\\Windows /s {s}: /f UEFI /addlast", _log, TimeSpan.FromMinutes(5));
            if (code != 0) throw new InvalidOperationException($"bcdboot failed with code {code}.");
            _log("Boot files written. Pick the new disk in your PC's boot menu (or swap the disks) to start from it.");
        }
        finally
        {
            try { Proc.DiskPart($"select disk {disk}\nselect partition {efi.PartitionNumber}\nremove letter={s}\n", _log); } catch { }
        }
    }
}
