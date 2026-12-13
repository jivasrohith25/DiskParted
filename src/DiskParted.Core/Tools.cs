using System.Diagnostics;
using System.Text;

namespace DiskParted.Core;

/// <summary>Things that run right away instead of going into the pending list.</summary>
public static class Tools
{
    /// <summary>Disk health and wear counters, as text.</summary>
    public static string Health(int disk)
    {
        return PowerShell.Run($$"""
            $ErrorActionPreference = 'Continue'
            $d = Get-Disk -Number {{disk}}
            $pd = Get-PhysicalDisk | Where-Object { $_.DeviceId -eq '{{disk}}' } | Select-Object -First 1
            "Model:              $($d.Model)"
            "Serial number:      $($d.SerialNumber)"
            "Firmware:           $($d.FirmwareVersion)"
            "Bus / media:        $($d.BusType) / $($pd.MediaType)"
            "Size:               {0:N0} bytes" -f $d.Size
            "Sector size:        $($d.LogicalSectorSize) logical, $($d.PhysicalSectorSize) physical"
            "Partition style:    $($d.PartitionStyle)"
            "Health:             $($d.HealthStatus)"
            "Status:             $(@($d.OperationalStatus) -join ', ')"
            if ($pd) {
              $r = $pd | Get-StorageReliabilityCounter -ErrorAction SilentlyContinue
              if ($r) {
                "Temperature:        $($r.Temperature) C (max $($r.TemperatureMax) C)"
                "Wear:               $($r.Wear) %"
                "Power-on hours:     $($r.PowerOnHours)"
                "Start/stop cycles:  $($r.StartStopCycleCount)"
                "Read errors:        $($r.ReadErrorsTotal) total, $($r.ReadErrorsUncorrected) uncorrected"
                "Write errors:       $($r.WriteErrorsTotal) total, $($r.WriteErrorsUncorrected) uncorrected"
                "Latency (read/write max): $($r.ReadLatencyMax) / $($r.WriteLatencyMax) ms"
              } else { "Reliability counters: not reported by this disk or driver." }
            }
            """);
    }

    /// <summary>Runs chkdsk on a volume (drive letter or volume path).</summary>
    public static int CheckVolume(string target, bool fix, bool scanSectors, Action<string> log, CancellationToken cancel)
    {
        string args = target.Length == 1 ? target + ":" : target.TrimEnd('\\');
        if (fix) args += " /f";
        if (scanSectors) args += " /r";
        if (fix || scanSectors) args += " /x";
        log($"chkdsk {args}");
        // chkdsk asks "Would you like to schedule this volume to be checked the next time the system restarts?" for C:
        return Proc.Run("chkdsk.exe", args, log, TimeSpan.FromHours(24), stdin: "Y\r\n", cancel: cancel);
    }

    public static int Optimize(string letter, bool trim, Action<string> log, CancellationToken cancel) =>
        Proc.Run("defrag.exe", $"{letter}: {(trim ? "/L" : "/O")} /U /V", log, TimeSpan.FromHours(24), cancel: cancel);

    /// <summary>Overwrites the free space of a volume so deleted files cannot be recovered.</summary>
    public static int WipeFreeSpace(string letter, Action<string> log, CancellationToken cancel) =>
        Proc.Run("cipher.exe", $"/w:{letter}:\\", log, TimeSpan.FromHours(48), cancel: cancel);

    /// <summary>Recreates the boot files of the running Windows on its EFI/system partition.</summary>
    public static void RepairBoot(Action<string> log)
    {
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        int code = Proc.Run("bcdboot.exe", $"\"{win}\"", log, TimeSpan.FromMinutes(5));
        if (code != 0) throw new InvalidOperationException($"bcdboot failed with code {code}.");
    }

    public sealed record SpeedResult(double SeqWriteMBs, double SeqReadMBs, double Random4kReadIops, double Random4kWriteIops)
    {
        public override string ToString() =>
            $"Sequential write: {SeqWriteMBs:0} MB/s\nSequential read:  {SeqReadMBs:0} MB/s\n4K random read:   {Random4kReadIops:0} IOPS ({Random4kReadIops * 4 / 1024:0.0} MB/s)\n4K random write:  {Random4kWriteIops:0} IOPS ({Random4kWriteIops * 4 / 1024:0.0} MB/s)";
    }

    /// <summary>Simple benchmark with a temporary file on the volume, bypassing the Windows cache.</summary>
    public static SpeedResult SpeedTest(string letter, long fileSize, Action<string> log, IProgress<CopyProgress>? progress, CancellationToken cancel)
    {
        string path = $@"{letter}:\DiskParted-speedtest-{Guid.NewGuid():N}.tmp";
        var free = new DriveInfo(letter).AvailableFreeSpace;
        if (free < fileSize + 256L * 1024 * 1024) throw new InvalidOperationException($"Not enough free space on {letter}: for a {Format.Size(fileSize)} test file.");
        using (var fs = new FileStream(path, FileMode.CreateNew)) fs.SetLength(fileSize);
        try
        {
            using var dev = new RawDevice(path, 4096);
            const int block = 4 * 1024 * 1024;
            using var buf = new AlignedBuffer(block);
            System.Security.Cryptography.RandomNumberGenerator.Fill(buf.Span);

            log("Sequential write ...");
            var sw = Stopwatch.StartNew();
            for (long off = 0; off < fileSize; off += block) { cancel.ThrowIfCancellationRequested(); dev.Write(off, buf.Span); progress?.Report(new CopyProgress(off + block, fileSize * 2, 0)); }
            dev.Flush();
            double w = fileSize / sw.Elapsed.TotalSeconds / 1e6;

            log("Sequential read ...");
            sw.Restart();
            for (long off = 0; off < fileSize; off += block) { cancel.ThrowIfCancellationRequested(); dev.Read(off, buf.Span); progress?.Report(new CopyProgress(fileSize + off + block, fileSize * 2, 0)); }
            double r = fileSize / sw.Elapsed.TotalSeconds / 1e6;

            var rnd = new Random(1);
            long blocks4k = fileSize / 4096;
            log("4K random read (5 s) ...");
            int n = 0; sw.Restart();
            while (sw.Elapsed.TotalSeconds < 5) { cancel.ThrowIfCancellationRequested(); dev.Read(rnd.NextInt64(blocks4k) * 4096, buf.Span[..4096]); n++; }
            double rr = n / sw.Elapsed.TotalSeconds;

            log("4K random write (5 s) ...");
            n = 0; sw.Restart();
            while (sw.Elapsed.TotalSeconds < 5) { cancel.ThrowIfCancellationRequested(); dev.Write(rnd.NextInt64(blocks4k) * 4096, buf.Span[..4096]); n++; }
            dev.Flush();
            double rw = n / sw.Elapsed.TotalSeconds;
            return new SpeedResult(w, r, rr, rw);
        }
        finally { File.Delete(path); }
    }

    // ---------------- virtual disks for practice ----------------

    public static void CreateVirtualDisk(string path, long sizeMb, Action<string> log)
    {
        if (File.Exists(path)) throw new InvalidOperationException($"{path} already exists.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Proc.DiskPart($"create vdisk file=\"{path}\" maximum={sizeMb} type=expandable\nselect vdisk file=\"{path}\"\nattach vdisk\n", log);
        log($"Virtual disk {path} created and attached. Initialize it from the disk's menu to start practising.");
    }

    public static void AttachVirtualDisk(string path, Action<string> log) =>
        Proc.DiskPart($"select vdisk file=\"{path}\"\nattach vdisk\n", log);

    public static void DetachVirtualDisk(string path, Action<string> log) =>
        Proc.DiskPart($"select vdisk file=\"{path}\"\ndetach vdisk\n", log);

    /// <summary>File paths of attached virtual disks, by disk number.</summary>
    public static Dictionary<int, string> VirtualDiskFiles()
    {
        var map = new Dictionary<int, string>();
        try
        {
            string r = PowerShell.Run("Get-Disk | Where-Object { $_.BusType -eq 'File Backed Virtual' } | ForEach-Object { $img = Get-DiskImage -DevicePath $_.Path -ErrorAction SilentlyContinue; if ($img) { \"$($_.Number)|$($img.ImagePath)\" } }");
            foreach (var line in r.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var p = line.Trim().Split('|', 2);
                if (p.Length == 2 && int.TryParse(p[0], out int n)) map[n] = p[1];
            }
        }
        catch { }
        return map;
    }

    /// <summary>Plain-text summary of a partition, for the Properties window.</summary>
    public static string Properties(StorageSnapshot snap, PartitionInfo p)
    {
        var v = snap.VolumeOf(p);
        var d = snap.Disk(p.DiskNumber);
        var sb = new StringBuilder();
        sb.AppendLine($"Name:            {p.Describe(v)}");
        sb.AppendLine($"Disk:            {d}");
        sb.AppendLine($"Partition #:     {p.PartitionNumber}");
        sb.AppendLine($"Type:            {p.KindName}{(p.GptType != null ? "  " + p.GptType : "")}{(p.MbrType is int mt ? $"  ID 0x{mt:X2}" : "")}");
        sb.AppendLine($"Start:           {p.Offset:N0} bytes (sector {p.Offset / d.LogicalSectorSize:N0}){(p.Offset % (1024 * 1024) == 0 ? ", 1 MB aligned" : p.Offset % 4096 == 0 ? ", 4 KB aligned" : ", NOT 4 KB aligned")}");
        sb.AppendLine($"Size:            {Format.Size(p.Size)} ({p.Size:N0} bytes)");
        if (p.Guid != null) sb.AppendLine($"Partition ID:    {p.Guid}");
        sb.AppendLine($"Flags:           {string.Join(", ", new[] { p.IsBoot ? "boot (Windows)" : null, p.IsSystem ? "system" : null, p.IsActive ? "active" : null, p.IsHidden ? "hidden" : null, p.IsReadOnly ? "read-only" : null, p.IsOffline ? "offline" : null }.Where(x => x != null).DefaultIfEmpty("none"))}");
        if (v != null)
        {
            sb.AppendLine($"File system:     {v.FileSystem}  (cluster size {v.AllocationUnitSize:N0} bytes)");
            sb.AppendLine($"Label:           {v.FileSystemLabel}");
            sb.AppendLine($"Used / free:     {Format.Size(v.Used)} / {Format.Size(v.SizeRemaining)}");
            sb.AppendLine($"Health:          {v.HealthStatus}");
            sb.AppendLine($"Volume path:     {v.Path}");
        }
        try
        {
            using var dev = new RawDiskDevice(d.Number, d.LogicalSectorSize, readOnly: true);
            using var b = new AlignedBuffer(4096);
            dev.Read(p.Offset, b.Span[..d.LogicalSectorSize]);
            var kind = BootSector.Detect(b.Span[..d.LogicalSectorSize]);
            if (kind != FsKind.Unknown) sb.AppendLine($"Boot sector:     {kind}, serial {BootSector.FormatSerial(BootSector.ReadSerial(b.Span[..d.LogicalSectorSize]), kind)}");
        }
        catch { }
        return sb.ToString();
    }
}
