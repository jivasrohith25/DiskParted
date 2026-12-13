using Microsoft.Win32.SafeHandles;

namespace DiskParted.Core;

/// <summary>Holds a volume locked and dismounted so nothing else reads or writes it.</summary>
public sealed class VolumeLock : IDisposable
{
    private readonly SafeFileHandle _h;
    private VolumeLock(SafeFileHandle h) => _h = h;

    /// <summary>The volume handle that holds the lock (still usable for FSCTLs if not dismounted).</summary>
    public SafeFileHandle Handle => _h;

    /// <summary>Locks without dismounting, so the file system can still be queried. Returns null if the volume is in use.</summary>
    public static VolumeLock? TryLockMounted(string volumePath)
    {
        var h = Native.Open(volumePath.TrimEnd('\\'));
        if (Native.Ioctl(h, Native.FSCTL_LOCK_VOLUME)) return new VolumeLock(h);
        h.Dispose();
        return null;
    }

    public static VolumeLock Acquire(string volumePath, Func<bool> allowForceDismount, Action<string> log)
    {
        var h = Native.Open(volumePath.TrimEnd('\\'));
        try
        {
            if (!Native.Ioctl(h, Native.FSCTL_LOCK_VOLUME))
            {
                log("The volume is in use by other programs.");
                if (!allowForceDismount())
                    throw new OperationCanceledException("Close the programs using the drive and try again.");
                log("Forcing the volume offline (open files on it are closed without saving).");
                Native.Ioctl(h, Native.FSCTL_DISMOUNT_VOLUME);
                bool locked = false;
                for (int i = 0; i < 10 && !locked; i++)
                {
                    locked = Native.Ioctl(h, Native.FSCTL_LOCK_VOLUME);
                    if (!locked) Thread.Sleep(500);
                }
                if (!locked) throw new InvalidOperationException("Could not lock the volume even after dismounting it. Nothing was changed.");
            }
            Native.IoctlOrThrow(h, Native.FSCTL_DISMOUNT_VOLUME, "Dismounting the volume failed");
            log("Volume locked and dismounted.");
            return new VolumeLock(h);
        }
        catch
        {
            h.Dispose();
            throw;
        }
    }

    /// <summary>Locks the volume of a partition if it has one; returns null for partitions without a volume.</summary>
    public static VolumeLock? ForPartition(PartitionInfo? p, Func<bool> allowForce, Action<string> log) =>
        p?.VolumePath is { } vp ? Acquire(vp, allowForce, log) : null;

    public void Dispose()
    {
        if (_h.IsClosed) return;
        Native.Ioctl(_h, Native.FSCTL_UNLOCK_VOLUME);
        _h.Dispose();
    }
}

/// <summary>Safety checks shared by every operation that takes a partition offline.</summary>
public static class Safety
{
    public static bool IsOnDrive(string path, string letter) =>
        letter != "" && Path.GetPathRoot(Path.GetFullPath(path))!.StartsWith(letter + ":", StringComparison.OrdinalIgnoreCase);

    /// <summary>Reasons a partition cannot be taken offline while Windows runs. Empty if it can.</summary>
    public static List<string> OfflineBlockers(StorageSnapshot snap, PartitionInfo p, string? journalPath = null)
    {
        var b = new List<string>();
        if (p.IsBoot || (p.DriveLetter != "" && IsOnDrive(Environment.SystemDirectory, p.DriveLetter)))
            b.Add("This partition holds the running Windows. It cannot be taken offline while Windows runs.");
        if (p.IsSystem || p.IsEfi) b.Add("This is the EFI/system partition Windows booted from.");
        if (p.DriveLetter != "" && snap.PageFiles.Any(f => IsOnDrive(f, p.DriveLetter))) b.Add($"A page file is on {p.DriveLetter}:. Move it to another drive first (System > Advanced > Performance > Virtual memory).");
        if (p.DriveLetter != "" && IsOnDrive(AppContext.BaseDirectory, p.DriveLetter)) b.Add($"This app is running from {p.DriveLetter}:. Run a copy from another drive.");
        if (journalPath != null && p.DriveLetter != "" && IsOnDrive(journalPath, p.DriveLetter)) b.Add("The progress journal would be on this drive.");
        return b;
    }

    public static void ThrowIfBlocked(StorageSnapshot snap, PartitionInfo p, string? journalPath = null)
    {
        var b = OfflineBlockers(snap, p, journalPath);
        if (b.Count > 0) throw new InvalidOperationException(string.Join(" ", b));
    }

    /// <summary>Reads the first sector of a partition and returns what file system it holds.</summary>
    public static FsKind ProbeFileSystem(IBlockDevice dev, long offset)
    {
        using var s = new AlignedBuffer(Math.Max(dev.SectorSize, 4096));
        dev.Read(offset, s.Span[..dev.SectorSize]);
        return BootSector.Detect(s.Span[..dev.SectorSize]);
    }
}

/// <summary>Moves a partition to a new start on the same disk, resumably.</summary>
public sealed class MoveEngine
{
    private readonly Action<string> _log;
    private readonly IProgress<CopyProgress>? _progress;
    public string JournalPath { get; init; } = MoveJournal.DefaultPath;

    public MoveEngine(Action<string> log, IProgress<CopyProgress>? progress)
    {
        _log = log;
        _progress = progress;
    }

    public static MoveJournal? Pending(string? path = null)
    {
        var j = MoveJournal.Load(path ?? MoveJournal.DefaultPath);
        return j is { Phase: not MovePhase.Done } ? j : null;
    }

    /// <summary>Moves the partition starting at <paramref name="oldStart"/> so it starts at <paramref name="newStart"/>.</summary>
    public void Move(int diskNumber, long oldStart, long newStart, long resizeAfter, Func<bool> allowForceDismount)
    {
        if (Pending(JournalPath) != null) throw new InvalidOperationException("An unfinished move exists. Resume it first.");
        var snap = StorageSnapshot.Query();
        var disk = snap.Disk(diskNumber);
        var p = snap.Find(diskNumber, oldStart) ?? throw new InvalidOperationException("The partition is gone. Refresh and try again.");
        if (disk.IsReadOnly || disk.IsOffline) throw new InvalidOperationException("The disk is offline or read-only.");
        if (!disk.IsGpt && !disk.IsMbr) throw new InvalidOperationException("The disk has no partition table.");
        if (p.IsLogical) throw new InvalidOperationException("Logical partitions inside an MBR extended partition cannot be moved.");
        Safety.ThrowIfBlocked(snap, p, JournalPath);

        using var dev = new RawDiskDevice(disk.Number, disk.LogicalSectorSize);
        var layout = DriveLayout.Read(dev.Handle);
        int idx = layout.IndexOfStart(oldStart);
        if (idx < 0 || layout.GetLength(idx) != p.Size) throw new InvalidOperationException("Partition table does not match what Windows reported. Nothing was changed.");
        if (layout.IsGpt && (p.PartitionGuid is not { } pg || layout.GetId(idx) != pg)) throw new InvalidOperationException("Partition identity check failed. Nothing was changed.");
        if (layout.IsMbr && idx >= 4) throw new InvalidOperationException("Only primary MBR partitions can be moved.");
        if (layout.IsGpt && System.Guid.TryParse(disk.Guid, out var dg) && dg != layout.DiskId) throw new InvalidOperationException("Disk identity check failed. Nothing was changed.");

        long newEnd = newStart + p.Size;
        long minStart = layout.IsGpt ? layout.GptStartingUsableOffset : dev.SectorSize;
        long maxEnd = layout.IsGpt ? layout.GptStartingUsableOffset + layout.GptUsableLength : disk.Size;
        if (newStart < minStart || newEnd > maxEnd) throw new InvalidOperationException("The new position is outside the usable area of the disk.");
        if (newStart % dev.SectorSize != 0) throw new InvalidOperationException("The new position is not sector aligned.");
        foreach (int i in layout.UsedIndices())
        {
            if (i == idx) continue;
            long s = layout.GetStart(i), e = s + layout.GetLength(i);
            if (s < newEnd && e > newStart) throw new InvalidOperationException($"Partition {layout.GetNumber(i)} is in the way of the new position. Nothing was changed.");
        }

        var fs = Safety.ProbeFileSystem(dev, oldStart);
        if (fs == FsKind.BitLocker) throw new InvalidOperationException("The volume is BitLocker encrypted. Turn BitLocker off for it first.");
        if (fs == FsKind.ReFS) throw new InvalidOperationException("ReFS volumes cannot be moved by this app.");
        if (fs == FsKind.Unknown) _log("The partition has no NTFS/FAT/exFAT boot sector; it will be moved as raw data.");

        var journal = new MoveJournal
        {
            Style = layout.IsGpt ? "GPT" : "MBR",
            DiskId = layout.IsGpt ? layout.DiskId : Guid.Empty,
            DiskSignature = layout.IsMbr ? layout.MbrSignature : 0,
            PartitionId = layout.IsGpt ? layout.GetId(idx) : Guid.Empty,
            PartitionLabel = p.Describe(snap.VolumeOf(p)),
            OldStart = oldStart,
            NewStart = newStart,
            Length = p.Size,
            SectorSize = dev.SectorSize,
            ChunkSize = BlockMover.ChooseChunk(newStart - oldStart, dev.SectorSize),
            Phase = MovePhase.Copying,
            ResizeAfter = resizeAfter,
        };

        _log($"Moving {journal.PartitionLabel} {(newStart < oldStart ? "left" : "right")} by {Format.Size(Math.Abs(newStart - oldStart))}.");
        using (var vlock = VolumeLock.ForPartition(p, allowForceDismount, _log))
        {
            journal.Save(JournalPath);
            _log($"Journal: {JournalPath}");
            RunPhases(journal, dev);
        }
        AfterMove(journal, disk.Number);
    }

    public void Resume(MoveJournal journal)
    {
        _log($"Resuming move of {journal.PartitionLabel} at phase {journal.Phase}, {Format.Size(journal.CopiedBytes)} of {Format.Size(journal.Length)} copied.");
        var snap = StorageSnapshot.Query();
        var disk = snap.Disks.FirstOrDefault(d => journal.IsGpt
                       ? System.Guid.TryParse(d.Guid, out var g) && g == journal.DiskId
                       : d.Signature == journal.DiskSignature)
                   ?? throw new InvalidOperationException("The disk from the journal is not connected.");

        if (journal.Phase < MovePhase.LayoutUpdated)
        {
            using var dev = new RawDiskDevice(disk.Number, journal.SectorSize);
            var layout = DriveLayout.Read(dev.Handle);
            int idx = journal.IsGpt ? layout.IndexOf(journal.PartitionId) : layout.IndexOfStart(journal.NewStart);
            if (journal.IsGpt && idx < 0) throw new InvalidOperationException("The partition from the journal is not in the partition table.");

            if (idx >= 0 && layout.GetStart(idx) == journal.NewStart)
            {
                _log("Partition table already points to the new location.");
                journal.Phase = MovePhase.LayoutUpdated;
                journal.Save(JournalPath);
            }
            else
            {
                idx = layout.IndexOfStart(journal.OldStart);
                if (idx < 0 || layout.GetLength(idx) != journal.Length)
                    throw new InvalidOperationException("The partition table does not match the journal. Nothing was changed.");
                var p = snap.Find(disk.Number, journal.OldStart);
                // The contents are half-moved; there is nothing valid on the volume to protect.
                using (VolumeLock.ForPartition(p, () => true, _log))
                    RunPhases(journal, dev);
            }
        }
        AfterMove(journal, disk.Number);
    }

    private void RunPhases(MoveJournal j, RawDiskDevice dev)
    {
        Native.SetThreadExecutionState(Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED);
        try
        {
            if (j.Phase == MovePhase.Copying)
            {
                _log($"Copying {Format.Size(j.Length - j.CopiedBytes)}. Do not turn off the PC.");
                BlockMover.Move(dev, j, jj => jj.Save(JournalPath), _progress);
                j.Phase = MovePhase.Copied;
                j.Save(JournalPath);
                _log("Copy finished and verified.");
            }
            if (j.Phase == MovePhase.Copied)
            {
                var fs = Safety.ProbeFileSystem(dev, j.NewStart);
                if (fs is FsKind.Ntfs or FsKind.Fat32 or FsKind.Fat16 or FsKind.ExFat)
                {
                    int n = BootSector.PatchPartitionStart(dev, j.NewStart, j.Length, _log);
                    _log($"Updated {n} boot sector(s).");
                }
                j.Phase = MovePhase.BootSectorPatched;
                j.Save(JournalPath);
            }
            if (j.Phase == MovePhase.BootSectorPatched)
            {
                var layout = DriveLayout.Read(dev.Handle);
                int idx = j.IsGpt ? layout.IndexOf(j.PartitionId) : layout.IndexOfStart(j.OldStart);
                if (idx < 0 && !j.IsGpt) idx = layout.IndexOfStart(j.NewStart);
                if (idx < 0) throw new InvalidOperationException("Partition vanished from the table.");
                if (layout.GetStart(idx) != j.NewStart)
                {
                    layout.SetStart(idx, j.NewStart);
                    if (layout.IsMbr) layout.SetHiddenSectors(idx, checked((uint)(j.NewStart / dev.SectorSize)));
                    layout.Write(dev.Handle);
                    var check = DriveLayout.Read(dev.Handle);
                    int ci = check.IndexOfStart(j.NewStart);
                    if (ci < 0 || check.GetLength(ci) != j.Length)
                        throw new InvalidOperationException("The partition table did not take the new start. Run Resume.");
                }
                j.Phase = MovePhase.LayoutUpdated;
                j.Save(JournalPath);
                _log("Partition table updated.");
            }
        }
        finally
        {
            Native.SetThreadExecutionState(Native.ES_CONTINUOUS);
        }
    }

    private void AfterMove(MoveJournal j, int diskNumber)
    {
        StorageSnapshot.RefreshWindowsCache();
        if (j.ResizeAfter != 0)
        {
            try { DiskOps.Resize(diskNumber, j.NewStart, j.ResizeAfter, _log, retries: 6); }
            catch (Exception ex)
            {
                j.Phase = MovePhase.Done; j.Save(JournalPath); File.Delete(JournalPath);
                throw new InvalidOperationException("The move succeeded but resizing afterwards failed: " + ex.Message +
                    " Your data is safe; you can resize the partition again from the app.", ex);
            }
        }
        j.Phase = MovePhase.Done;
        j.Save(JournalPath);
        File.Delete(JournalPath);
        _log("Move done.");
    }
}
