using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace DiskParted.Core;

public sealed class DiskInfo
{
    public int Number { get; set; }
    public string FriendlyName { get; set; } = "";
    public long Size { get; set; }
    public string PartitionStyle { get; set; } = "";
    public int LogicalSectorSize { get; set; }
    public int PhysicalSectorSize { get; set; }
    public string? Guid { get; set; }
    public uint? Signature { get; set; }
    public string? BusType { get; set; }
    public bool IsOffline { get; set; }
    public bool IsReadOnly { get; set; }
    public bool IsBoot { get; set; }
    public bool IsSystem { get; set; }
    public string? Model { get; set; }
    public string? SerialNumber { get; set; }
    public string? FirmwareVersion { get; set; }
    public string? HealthStatus { get; set; }
    public string? OperationalStatus { get; set; }
    public string? MediaType { get; set; }

    public bool IsGpt => string.Equals(PartitionStyle, "GPT", StringComparison.OrdinalIgnoreCase);
    public bool IsMbr => string.Equals(PartitionStyle, "MBR", StringComparison.OrdinalIgnoreCase);
    public bool IsVirtual => BusType is "File Backed Virtual" or "Virtual";
    public override string ToString() => $"Disk {Number}: {FriendlyName} ({Format.Size(Size)}, {PartitionStyle})";
}

public sealed class PartitionInfo
{
    public int DiskNumber { get; set; }
    public int PartitionNumber { get; set; }
    public string DriveLetter { get; set; } = "";
    public long Offset { get; set; }
    public long Size { get; set; }
    public string? GptType { get; set; }
    public int? MbrType { get; set; }
    public string? Guid { get; set; }
    public bool IsBoot { get; set; }
    public bool IsSystem { get; set; }
    public bool IsActive { get; set; }
    public bool IsHidden { get; set; }
    public bool IsReadOnly { get; set; }
    public bool IsOffline { get; set; }
    public string Type { get; set; } = "";
    public string AccessPaths { get; set; } = "";
    /// <summary>File system read from the boot sector, for partitions Windows reports no volume for (EFI, hidden).</summary>
    public string? ProbedFileSystem { get; set; }

    public long End => Offset + Size;
    public string? VolumePath => AccessPaths.Split('|').FirstOrDefault(p => p.StartsWith(@"\\?\Volume", StringComparison.OrdinalIgnoreCase));
    public Guid? PartitionGuid => System.Guid.TryParse(Guid, out var g) ? g : null;
    public Guid? GptTypeGuid => System.Guid.TryParse(GptType, out var g) ? g : null;
    public bool IsBasicData => GptTypeGuid == PartitionTypes.BasicData || Type is "IFS" or "Basic" or "FAT32" or "FAT32 XINT13" or "Logical" or "Huge" or "FAT16" or "XINT13";
    public bool IsExtendedContainer => Type is "Extended" or "XINT13 Extended" || MbrType is 0x05 or 0x0F;
    public bool IsLogical => Type == "Logical";
    public bool IsEfi => GptTypeGuid == PartitionTypes.Efi || MbrType == 0xEF || Type == "System";
    public bool IsMsr => GptTypeGuid == PartitionTypes.Msr || Type == "Reserved";
    public bool IsRecovery => GptTypeGuid == PartitionTypes.Recovery || MbrType == 0x27 || Type == "Recovery";

    public string KindName =>
        IsEfi ? "EFI System" : IsMsr ? "Microsoft Reserved" : IsRecovery ? "Recovery" :
        IsBoot ? "Windows (boot)" : IsLogical ? "Logical" : MbrType != null ? "Primary" :
        GptTypeGuid is { } g ? PartitionTypes.GptName(g) : Type;

    public string Describe(VolumeInfo? v)
    {
        string name = DriveLetter != "" ? $"{(v?.FileSystemLabel is { Length: > 0 } l ? l + " " : "")}({DriveLetter}:)"
            : v?.FileSystemLabel is { Length: > 0 } l2 ? l2 : $"Partition {PartitionNumber}";
        return name;
    }
}

public sealed class VolumeInfo
{
    public string Path { get; set; } = "";
    public string? FileSystem { get; set; }
    public string? FileSystemLabel { get; set; }
    public long Size { get; set; }
    public long SizeRemaining { get; set; }
    public string? DriveType { get; set; }
    public string? HealthStatus { get; set; }
    public long AllocationUnitSize { get; set; }
    public long Used => Size - SizeRemaining;
}

public sealed class PhysicalDiskInfo
{
    public string? DeviceId { get; set; }
    public string? MediaType { get; set; }
}

/// <summary>A gap between partitions, or a partition, in disk order.</summary>
public sealed record DiskSegment(long Offset, long Size, PartitionInfo? Partition, VolumeInfo? Volume)
{
    public bool IsFree => Partition == null;
}

public sealed class StorageSnapshot
{
    public List<DiskInfo> Disks { get; set; } = new();
    public List<PartitionInfo> Partitions { get; set; } = new();
    public List<VolumeInfo> Volumes { get; set; } = new();
    public List<PhysicalDiskInfo> PhysicalDisks { get; set; } = new();
    public List<string> PageFiles { get; set; } = new();

    public const long MiB = 1024 * 1024;

    public VolumeInfo? VolumeOf(PartitionInfo p) =>
        p.VolumePath is { } vp ? Volumes.FirstOrDefault(v => string.Equals(v.Path.TrimEnd('\\'), vp.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) : null;

    public List<PartitionInfo> PartitionsOn(int disk) =>
        Partitions.Where(p => p.DiskNumber == disk).OrderBy(p => p.Offset).ToList();

    public PartitionInfo? Find(int disk, long offset) =>
        Partitions.FirstOrDefault(p => p.DiskNumber == disk && p.Offset == offset && !p.IsExtendedContainer);

    public DiskInfo Disk(int number) => Disks.FirstOrDefault(d => d.Number == number)
        ?? throw new InvalidOperationException($"Disk {number} is not connected.");

    /// <summary>Partitions and free gaps of at least 1 MiB, in disk order. MBR extended containers are not listed.</summary>
    public List<DiskSegment> Segments(DiskInfo disk)
    {
        var list = new List<DiskSegment>();
        long pos = MiB;
        foreach (var p in PartitionsOn(disk.Number))
        {
            if (p.Offset - pos >= MiB) list.Add(new DiskSegment(pos, p.Offset - pos, null, null));
            if (!p.IsExtendedContainer) list.Add(new DiskSegment(p.Offset, p.Size, p, VolumeOf(p)));
            pos = Math.Max(pos, p.IsExtendedContainer ? p.Offset + MiB : p.End);
        }
        long usableEnd = disk.Size - (disk.IsGpt ? MiB : 0);
        if (usableEnd - pos >= MiB) list.Add(new DiskSegment(pos, usableEnd - pos, null, null));
        return list;
    }

    private const string Script = """
        $ErrorActionPreference = 'Stop'
        [Console]::OutputEncoding = [Text.Encoding]::UTF8
        $d = @(Get-Disk | Select-Object Number,FriendlyName,Size,@{n='PartitionStyle';e={"$($_.PartitionStyle)"}},LogicalSectorSize,PhysicalSectorSize,Guid,Signature,@{n='BusType';e={"$($_.BusType)"}},IsOffline,IsReadOnly,IsBoot,IsSystem,Model,SerialNumber,FirmwareVersion,@{n='HealthStatus';e={"$($_.HealthStatus)"}},@{n='OperationalStatus';e={(@($_.OperationalStatus) | ForEach-Object { "$_" }) -join ', '}})
        $p = @(Get-Partition | Select-Object DiskNumber,PartitionNumber,@{n='DriveLetter';e={if($_.DriveLetter -and $_.DriveLetter -ne [char]0){[string]$_.DriveLetter}else{''}}},Offset,Size,GptType,MbrType,Guid,IsBoot,IsSystem,IsActive,IsHidden,IsReadOnly,IsOffline,@{n='Type';e={"$($_.Type)"}},@{n='AccessPaths';e={(@($_.AccessPaths) -join '|')}})
        $v = @(Get-Volume | Select-Object Path,FileSystem,FileSystemLabel,Size,SizeRemaining,@{n='DriveType';e={"$($_.DriveType)"}},@{n='HealthStatus';e={"$($_.HealthStatus)"}},AllocationUnitSize)
        $pd = @(Get-PhysicalDisk | Select-Object DeviceId,@{n='MediaType';e={"$($_.MediaType)"}})
        $pf = @(Get-CimInstance Win32_PageFileUsage | ForEach-Object { [string]$_.Name })
        [pscustomobject]@{ Disks = $d; Partitions = $p; Volumes = $v; PhysicalDisks = $pd; PageFiles = $pf } | ConvertTo-Json -Depth 4 -Compress
        """;

    public static StorageSnapshot Query()
    {
        string json = PowerShell.Run(Script);
        var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        opts.Converters.Add(new LenientBool());
        var snap = JsonSerializer.Deserialize<StorageSnapshot>(json, opts)
                   ?? throw new InvalidOperationException("Could not read the disk list.");
        foreach (var d in snap.Disks)
            d.MediaType = snap.PhysicalDisks.FirstOrDefault(p => p.DeviceId == d.Number.ToString())?.MediaType;
        snap.ProbeFileSystems();
        return snap;
    }

    /// <summary>Reads the boot sector of partitions without a reported file system. Needs administrator rights; skipped otherwise.</summary>
    private void ProbeFileSystems()
    {
        foreach (var group in Partitions.Where(p => !p.IsExtendedContainer && string.IsNullOrEmpty(VolumeOf(p)?.FileSystem)).GroupBy(p => p.DiskNumber))
        {
            try
            {
                var disk = Disk(group.Key);
                if (disk.IsOffline) continue;
                using var dev = new RawDiskDevice(disk.Number, disk.LogicalSectorSize > 0 ? disk.LogicalSectorSize : 512, readOnly: true);
                foreach (var p in group)
                {
                    p.ProbedFileSystem = Safety.ProbeFileSystem(dev, p.Offset) switch
                    {
                        FsKind.Ntfs => "NTFS", FsKind.Fat32 => "FAT32", FsKind.Fat16 => "FAT", FsKind.ExFat => "exFAT",
                        FsKind.ReFS => "ReFS", FsKind.BitLocker => "BitLocker", _ => null,
                    };
                }
            }
            catch { /* not elevated, or the disk is busy: leave unknown */ }
        }
    }

    public static void RefreshWindowsCache()
    {
        try { PowerShell.Run("Update-HostStorageCache"); } catch { /* best effort */ }
    }
}

/// <summary>Windows leaves some yes/no fields empty (null) for some partitions; read those as false.</summary>
internal sealed class LenientBool : System.Text.Json.Serialization.JsonConverter<bool>
{
    public override bool HandleNull => true;
    public override bool Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => r.TokenType switch
    {
        JsonTokenType.True => true,
        JsonTokenType.String => bool.TryParse(r.GetString(), out var b) && b,
        JsonTokenType.Number => r.GetInt64() != 0,
        _ => false,
    };
    public override void Write(Utf8JsonWriter w, bool v, JsonSerializerOptions o) => w.WriteBooleanValue(v);
}

public static class PowerShell
{
    /// <summary>Single-quotes a value for a PowerShell script.</summary>
    public static string Q(string s) => "'" + s.Replace("'", "''") + "'";

    public static string Run(string script, TimeSpan? timeout = null)
    {
        var psi = new ProcessStartInfo("powershell.exe",
            "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " +
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script)))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(timeout ?? TimeSpan.FromMinutes(10)))
        {
            proc.Kill(true);
            throw new TimeoutException("PowerShell command timed out.");
        }
        if (proc.ExitCode != 0)
            throw new InvalidOperationException(CleanError(stderr.Result));
        return stdout.Result.Trim();
    }

    private static string CleanError(string err)
    {
        // Keep the first meaningful line of a PowerShell error record.
        var lines = err.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("+") && !l.StartsWith("At line")).ToList();
        return lines.Count > 0 ? string.Join(" ", lines.Take(3)) : "PowerShell command failed.";
    }
}

/// <summary>Runs a console program and streams its output to a log.</summary>
public static class Proc
{
    // Console tools (chkdsk, diskpart) write in the OEM code page.
    static Proc() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static int Run(string exe, string args, Action<string>? log, TimeSpan? timeout = null, string? stdin = null, CancellationToken cancel = default)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin != null,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage is int cp && cp > 0 ? cp : 437),
        };
        using var p = new Process { StartInfo = psi };
        p.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log?.Invoke(e.Data.TrimEnd()); };
        p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log?.Invoke(e.Data.TrimEnd()); };
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        if (stdin != null) { p.StandardInput.Write(stdin); p.StandardInput.Close(); }
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromHours(24));
        while (!p.WaitForExit(250))
        {
            if (cancel.IsCancellationRequested) { try { p.Kill(true); } catch { } cancel.ThrowIfCancellationRequested(); }
            if (DateTime.UtcNow > deadline) { try { p.Kill(true); } catch { } throw new TimeoutException($"{exe} timed out."); }
        }
        p.WaitForExit();
        return p.ExitCode;
    }

    /// <summary>Runs a diskpart script. Throws if diskpart reports an error.</summary>
    public static void DiskPart(string script, Action<string>? log)
    {
        string path = Path.Combine(Path.GetTempPath(), $"pm-diskpart-{Guid.NewGuid():N}.txt");
        File.WriteAllText(path, script);
        try
        {
            var output = new List<string>();
            int code = Run("diskpart.exe", $"/s \"{path}\"", l => { output.Add(l); log?.Invoke("  " + l); }, TimeSpan.FromMinutes(30));
            if (code != 0 || output.Any(l => l.Contains("DiskPart has encountered an error", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("diskpart failed: " + string.Join(" ", output.TakeLast(3)));
        }
        finally { File.Delete(path); }
    }
}

public static class Format
{
    public static string Size(long bytes)
    {
        string[] u = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes; int i = 0;
        while (Math.Abs(v) >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return $"{v:0.##} {u[i]}";
    }
}
