using System.Text.Json;

namespace DiskParted.Core;

public enum MovePhase { Copying, Copied, BootSectorPatched, LayoutUpdated, Done }

/// <summary>
/// Progress record kept on a different volume than the one being moved, so an interrupted
/// move (power loss, crash) can be resumed. A half-moved partition is unreadable until resumed.
/// </summary>
public sealed class MoveJournal
{
    public int Version { get; set; } = 2;
    /// <summary>"GPT" or "MBR". Version 1 journals were always GPT.</summary>
    public string Style { get; set; } = "GPT";
    public Guid DiskId { get; set; }
    public uint DiskSignature { get; set; }
    public Guid PartitionId { get; set; }
    public string PartitionLabel { get; set; } = "";
    public long OldStart { get; set; }
    public long NewStart { get; set; }
    public long Length { get; set; }
    public int ChunkSize { get; set; }
    public int SectorSize { get; set; }
    public long CopiedBytes { get; set; }
    public MovePhase Phase { get; set; }
    /// <summary>After the move: 0 = leave the size alone, -1 = grow into all free space beside it, else the new size in bytes.</summary>
    public long ResizeAfter { get; set; } = -1;
    public DateTime StartedUtc { get; set; } = DateTime.UtcNow;

    public bool IsGpt => !string.Equals(Style, "MBR", StringComparison.OrdinalIgnoreCase);

    /// <summary>C:\ProgramData\DiskParted: the move journal and partition-table backups.</summary>
    public static string DataFolder
    {
        get
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            string folder = Path.Combine(root, "DiskParted");
            // Before 2.0 the app was called Partition Mover. Move its folder once, so an unfinished
            // move and saved partition tables are still found. A rename on one volume is atomic.
            string legacy = Path.Combine(root, "PartitionMover");
            try { if (!Directory.Exists(folder) && Directory.Exists(legacy)) Directory.Move(legacy, folder); }
            catch { /* not elevated: the move happens on the next elevated run */ }
            return folder;
        }
    }

    public static string DefaultPath => Path.Combine(DataFolder, "move-journal.json");

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(fs, this, Options);
            fs.Flush(true);
        }
        File.Move(tmp, path, overwrite: true);
    }

    public static MoveJournal? Load(string path) =>
        File.Exists(path) ? JsonSerializer.Deserialize<MoveJournal>(File.ReadAllText(path), Options) : null;
}
