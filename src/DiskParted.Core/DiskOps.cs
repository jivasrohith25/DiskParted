using System.Globalization;

namespace DiskParted.Core;

/// <summary>
/// Partition and disk changes done through Windows' own Storage cmdlets. Partitions are found by
/// disk number and starting offset, which stay valid across the steps of a pending-operation list.
/// </summary>
public static class DiskOps
{
    private static string Find(int disk, long offset) =>
        $"$p = Get-Partition -DiskNumber {disk} | Where-Object {{ $_.Offset -eq {offset} }} | Select-Object -First 1\n" +
        $"if (-not $p) {{ throw 'No partition at offset {offset} on disk {disk}.' }}\n";

    private static string Inv(long v) => v.ToString(CultureInfo.InvariantCulture);

    public static (long min, long max) SupportedSize(int disk, long offset)
    {
        var r = PowerShell.Run("$ErrorActionPreference='Stop'\n" + Find(disk, offset) +
            "$s = Get-PartitionSupportedSize -InputObject $p\n\"$($s.SizeMin)|$($s.SizeMax)\"");
        var parts = r.Split('|');
        return (long.Parse(parts[0], CultureInfo.InvariantCulture), long.Parse(parts[1], CultureInfo.InvariantCulture));
    }

    /// <summary>Creates a partition and returns its actual starting offset.</summary>
    public static long Create(int disk, long offset, long size, Guid? gptType, int? mbrType, bool active, Action<string> log)
    {
        string type = gptType is { } g ? $" -GptType '{g:B}'" : mbrType is { } m ? $" -MbrType {m}" : "";
        string act = active ? " -IsActive" : "";
        var r = PowerShell.Run($"$ErrorActionPreference='Stop'\n$p = New-Partition -DiskNumber {disk} -Offset {Inv(offset)} -Size {Inv(size)}{type}{act}\n\"$($p.Offset)\"");
        long actual = long.Parse(r.Trim(), CultureInfo.InvariantCulture);
        log($"Created a {Format.Size(size)} partition on disk {disk} at {Format.Size(actual)}.");
        if (actual != offset) log($"Windows placed it at offset {actual} instead of {offset}.");
        return actual;
    }

    public static void Delete(int disk, long offset, Action<string> log)
    {
        PowerShell.Run("$ErrorActionPreference='Stop'\n" + Find(disk, offset) + "Remove-Partition -InputObject $p -Confirm:$false");
        log($"Deleted the partition at {Format.Size(offset)} on disk {disk}.");
    }

    public static void FormatVolume(int disk, long offset, string fs, string label, int clusterSize, Action<string> log, IProgress<CopyProgress>? progress = null)
    {
        if (fs == "FAT32")
        {
            var snap = StorageSnapshot.Query();
            var p = snap.Find(disk, offset) ?? throw new InvalidOperationException("Partition not found.");
            if (p.Size > 32L * 1024 * 1024 * 1024)
            {
                FormatLargeFat32(snap, p, label, clusterSize, log, progress);
                return;
            }
        }
        string au = clusterSize > 0 ? $" -AllocationUnitSize {clusterSize}" : "";
        PowerShell.Run("$ErrorActionPreference='Stop'\n" + Find(disk, offset) +
            $"Format-Volume -Partition $p -FileSystem {fs} -NewFileSystemLabel {PowerShell.Q(label)}{au} -Force -Confirm:$false | Out-Null", TimeSpan.FromHours(4));
        log($"Formatted as {fs}{(label != "" ? $" with label \"{label}\"" : "")}.");
    }

    private static void FormatLargeFat32(StorageSnapshot snap, PartitionInfo p, string label, int clusterSize, Action<string> log, IProgress<CopyProgress>? progress)
    {
        var disk = snap.Disk(p.DiskNumber);
        Safety.ThrowIfBlocked(snap, p);
        log($"Windows cannot format FAT32 above 32 GB; using the built-in FAT32 formatter for {Format.Size(p.Size)}.");
        using (var dev = new RawDiskDevice(disk.Number, disk.LogicalSectorSize))
        using (VolumeLock.ForPartition(p, () => true, log))
        {
            var slice = new SliceDevice(dev, p.Offset, p.Size);
            Fat32Formatter.Format(slice, p.Size, p.Offset / disk.LogicalSectorSize, label, clusterSize, progress: progress);
        }
        if (disk.IsMbr && p.MbrType != 0x0C) SetMbrType(disk.Number, p.Offset, 0x0C, log);
        StorageSnapshot.RefreshWindowsCache();
        log("Formatted as FAT32.");
    }

    /// <summary>Resizes a partition (keeping its start). newSize = -1 grows it to the largest size possible.</summary>
    public static void Resize(int disk, long offset, long newSize, Action<string> log, int retries = 1)
    {
        string script = "$ErrorActionPreference='Stop'\nUpdate-HostStorageCache\n" + Find(disk, offset) +
            "$s = Get-PartitionSupportedSize -InputObject $p\n" +
            (newSize < 0
                ? "$target = $s.SizeMax\n"
                : $"$target = [Int64]{Inv(newSize)}\nif ($target -gt $s.SizeMax) {{ throw \"Windows allows at most $($s.SizeMax) bytes here.\" }}\nif ($target -lt $s.SizeMin) {{ throw \"Windows cannot shrink it below $($s.SizeMin) bytes (files that cannot be moved are in the way).\" }}\n") +
            "if ($target -ne $p.Size) { Resize-Partition -InputObject $p -Size $target }\n" +
            "(Get-Partition -DiskNumber $p.DiskNumber -PartitionNumber $p.PartitionNumber).Size";
        Exception? last = null;
        for (int attempt = 1; attempt <= retries; attempt++)
        {
            try
            {
                string size = PowerShell.Run(script, TimeSpan.FromHours(4));
                log($"Partition size is now {Format.Size(long.Parse(size, CultureInfo.InvariantCulture))}.");
                return;
            }
            catch (Exception ex)
            {
                last = ex;
                if (attempt < retries) { log($"Resize attempt {attempt} failed, retrying: {ex.Message}"); Thread.Sleep(3000); }
            }
        }
        throw new InvalidOperationException("Resizing failed: " + last?.Message, last);
    }

    public static void SetLetter(int disk, long offset, string letter, Action<string> log)
    {
        string script = "$ErrorActionPreference='Stop'\n" + Find(disk, offset);
        script += "if ($p.DriveLetter -and $p.DriveLetter -ne [char]0) { Remove-PartitionAccessPath -InputObject $p -AccessPath \"$($p.DriveLetter):\\\" }\n";
        if (letter == "*") script += "Add-PartitionAccessPath -InputObject (Get-Partition -DiskNumber $p.DiskNumber -PartitionNumber $p.PartitionNumber) -AssignDriveLetter\n";
        else if (letter != "") script += $"Set-Partition -InputObject (Get-Partition -DiskNumber $p.DiskNumber -PartitionNumber $p.PartitionNumber) -NewDriveLetter {letter[0]}\n";
        PowerShell.Run(script);
        log(letter == "" ? "Drive letter removed." : $"Drive letter set to {(letter == "*" ? "the next free letter" : letter + ":")}.");
    }

    public static void SetLabel(int disk, long offset, string label, Action<string> log)
    {
        PowerShell.Run("$ErrorActionPreference='Stop'\n" + Find(disk, offset) +
            $"Get-Volume -Partition $p | Set-Volume -NewFileSystemLabel {PowerShell.Q(label)}");
        log($"Label set to \"{label}\".");
    }

    public static void SetActive(int disk, long offset, Action<string> log)
    {
        PowerShell.Run("$ErrorActionPreference='Stop'\n" + Find(disk, offset) + "Set-Partition -InputObject $p -IsActive $true");
        log("Partition marked active.");
    }

    public static void SetHidden(int disk, long offset, bool hidden, Action<string> log)
    {
        string script = "$ErrorActionPreference='Stop'\n" + Find(disk, offset);
        if (hidden) script += "if ($p.DriveLetter -and $p.DriveLetter -ne [char]0) { Remove-PartitionAccessPath -InputObject $p -AccessPath \"$($p.DriveLetter):\\\" }\n";
        script += $"Set-Partition -DiskNumber $p.DiskNumber -PartitionNumber $p.PartitionNumber -IsHidden ${hidden.ToString().ToLowerInvariant()}\n";
        if (!hidden) script += "Add-PartitionAccessPath -DiskNumber $p.DiskNumber -PartitionNumber $p.PartitionNumber -AssignDriveLetter -ErrorAction SilentlyContinue\n";
        PowerShell.Run(script);
        log(hidden ? "Partition hidden." : "Partition unhidden.");
    }

    public static void SetGptType(int disk, long offset, Guid type, Action<string> log)
    {
        PowerShell.Run("$ErrorActionPreference='Stop'\n" + Find(disk, offset) + $"Set-Partition -InputObject $p -GptType '{type:B}'");
        log($"Partition type set to {PartitionTypes.GptName(type)}.");
    }

    public static void SetMbrType(int disk, long offset, int type, Action<string> log)
    {
        PowerShell.Run("$ErrorActionPreference='Stop'\n" + Find(disk, offset) + $"Set-Partition -InputObject $p -MbrType {type}");
        log($"Partition type ID set to 0x{type:X2}.");
    }

    /// <summary>GPT attributes, via diskpart (the cmdlets do not expose them).</summary>
    public static void SetGptAttributes(int disk, long offset, ulong attributes, Action<string> log)
    {
        int number = PartitionNumber(disk, offset);
        Proc.DiskPart($"select disk {disk}\nselect partition {number}\ngpt attributes=0x{attributes:X16}\n", log);
    }

    public static int PartitionNumber(int disk, long offset) =>
        int.Parse(PowerShell.Run("$ErrorActionPreference='Stop'\n" + Find(disk, offset) + "$p.PartitionNumber"), CultureInfo.InvariantCulture);

    public static void SetDiskOffline(int disk, bool offline, Action<string> log)
    {
        PowerShell.Run($"$ErrorActionPreference='Stop'\nSet-Disk -Number {disk} -IsOffline ${offline.ToString().ToLowerInvariant()}");
        log($"Disk {disk} is now {(offline ? "offline" : "online")}.");
    }

    public static void SetDiskReadOnly(int disk, bool readOnly, Action<string> log)
    {
        PowerShell.Run($"$ErrorActionPreference='Stop'\nSet-Disk -Number {disk} -IsReadOnly ${readOnly.ToString().ToLowerInvariant()}");
        log($"Disk {disk} is now {(readOnly ? "read-only" : "writable")}.");
    }

    public static void Initialize(int disk, string style, Action<string> log)
    {
        PowerShell.Run($"$ErrorActionPreference='Stop'\nInitialize-Disk -Number {disk} -PartitionStyle {style}");
        log($"Disk {disk} initialized as {style}.");
    }

    /// <summary>Removes every partition and leaves an empty table of the same style.</summary>
    public static void DeleteAll(int disk, string style, Action<string> log)
    {
        PowerShell.Run($"$ErrorActionPreference='Stop'\nClear-Disk -Number {disk} -RemoveData -RemoveOEM -Confirm:$false\nUpdate-HostStorageCache\n" +
                       $"$d = Get-Disk -Number {disk}\nif (\"$($d.PartitionStyle)\" -eq 'RAW') {{ Initialize-Disk -Number {disk} -PartitionStyle {style} }}");
        log($"All partitions on disk {disk} deleted.");
    }

    /// <summary>Returns a drive letter that is not in use, from the end of the alphabet.</summary>
    public static char FreeLetter()
    {
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        for (char c = 'Z'; c >= 'D'; c--) if (!used.Contains(c)) return c;
        throw new InvalidOperationException("No free drive letter.");
    }
}
