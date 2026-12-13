using System.Diagnostics;
using System.Security.Cryptography;

namespace DiskParted.Core;

public readonly record struct CopyProgress(long Done, long Total, double BytesPerSecond);

/// <summary>
/// Moves a byte range inside one device, in place, toward the start (left) or the end (right).
///
/// Why this is safe with overlapping ranges: chunks are copied starting from the end the data is
/// moving toward, so every write lands outside the source of every chunk not yet copied, as long as
/// the chunk size is no larger than the shift.
///
/// Why it is resumable: the journal is saved at most <c>checkpointLag</c> chunks behind the real
/// position, and <c>checkpointLag * chunk &lt;= shift</c>. So writes made after the last checkpoint
/// never reach the source of the first chunk a resume will re-read.
/// </summary>
public static class BlockMover
{
    public const int DefaultChunk = 16 * 1024 * 1024;

    public static int ChooseChunk(long shift, int sectorSize)
    {
        long c = Math.Min(DefaultChunk, Math.Abs(shift));
        c -= c % sectorSize;
        if (c < sectorSize) throw new InvalidOperationException("Shift is smaller than one sector.");
        return (int)c;
    }

    public static void Move(IBlockDevice dev, MoveJournal j, Action<MoveJournal> checkpoint,
        IProgress<CopyProgress>? progress = null, bool verify = true)
    {
        long shift = Math.Abs(j.OldStart - j.NewStart);
        bool right = j.NewStart > j.OldStart;
        int chunk = j.ChunkSize;
        int sector = dev.SectorSize;
        if (shift == 0) throw new InvalidOperationException("The partition is already at that position.");
        if (chunk <= 0 || chunk > shift || chunk % sector != 0) throw new InvalidOperationException("Invalid chunk size.");
        if (j.Length % sector != 0 || j.OldStart % sector != 0 || j.NewStart % sector != 0)
            throw new InvalidOperationException("Partition is not sector aligned.");
        if (j.CopiedBytes % chunk != 0 && j.CopiedBytes != j.Length)
            throw new InvalidOperationException("Journal position is not on a chunk boundary.");

        int checkpointLag = (int)Math.Max(1, Math.Min(8, shift / chunk));

        using var buf = new AlignedBuffer(chunk);
        using var check = verify ? new AlignedBuffer(chunk) : null;
        var sw = Stopwatch.StartNew();
        long startedAt = j.CopiedBytes;
        long done = j.CopiedBytes;
        int sinceCheckpoint = 0;

        while (done < j.Length)
        {
            int n = (int)Math.Min(chunk, j.Length - done);
            // Moving left: copy from the front. Moving right: copy from the back.
            long off = right ? j.Length - done - n : done;
            var data = buf.Span[..n];
            dev.Read(j.OldStart + off, data);
            dev.Write(j.NewStart + off, data);
            if (check != null)
            {
                var back = check.Span[..n];
                dev.Read(j.NewStart + off, back);
                if (!back.SequenceEqual(data))
                    throw new IOException($"Verification failed at partition offset {off}. Do not use the disk; resume the move.");
            }
            done += n;
            sinceCheckpoint++;

            if (sinceCheckpoint >= checkpointLag || done == j.Length)
            {
                dev.Flush();
                j.CopiedBytes = done;
                checkpoint(j);
                sinceCheckpoint = 0;
                double secs = Math.Max(sw.Elapsed.TotalSeconds, 0.001);
                progress?.Report(new CopyProgress(done, j.Length, (done - startedAt) / secs));
            }
        }
    }

    /// <summary>Copies a range from one device to another (or to a non-overlapping range of the same one).</summary>
    public static void Copy(IBlockDevice src, long srcOffset, IBlockDevice dst, long dstOffset, long length,
        IProgress<CopyProgress>? progress = null, bool verify = true, CancellationToken cancel = default, long progressBase = 0, long progressTotal = 0)
    {
        int sector = Math.Max(src.SectorSize, dst.SectorSize);
        if (length % sector != 0) throw new InvalidOperationException("Copy length is not sector aligned.");
        int chunk = DefaultChunk;
        using var buf = new AlignedBuffer(chunk);
        using var check = verify ? new AlignedBuffer(chunk) : null;
        var sw = Stopwatch.StartNew();
        long total = progressTotal > 0 ? progressTotal : length;
        for (long off = 0; off < length; off += chunk)
        {
            cancel.ThrowIfCancellationRequested();
            int n = (int)Math.Min(chunk, length - off);
            var data = buf.Span[..n];
            src.Read(srcOffset + off, data);
            dst.Write(dstOffset + off, data);
            if (check != null)
            {
                var back = check.Span[..n];
                dst.Read(dstOffset + off, back);
                if (!back.SequenceEqual(data)) throw new IOException($"Verification failed at offset {dstOffset + off} of the target.");
            }
            if ((off / chunk) % 4 == 3 || off + n == length)
                progress?.Report(new CopyProgress(progressBase + off + n, total, (off + n) / Math.Max(sw.Elapsed.TotalSeconds, 0.001)));
        }
        dst.Flush();
    }

    public enum WipeMethod { Zeros, Random, ThreePass, SevenPass }

    public static IReadOnlyList<int> Passes(WipeMethod m) => m switch
    {
        // -1 = random data, otherwise the byte value to fill with
        WipeMethod.Zeros => new[] { 0 },
        WipeMethod.Random => new[] { -1 },
        WipeMethod.ThreePass => new[] { 0x00, 0xFF, -1 },
        _ => new[] { 0x00, 0xFF, -1, 0x00, 0xFF, -1, 0x00 },
    };

    /// <summary>Overwrites a range with zeros or random data, once per pass.</summary>
    public static void Wipe(IBlockDevice dev, long offset, long length, WipeMethod method,
        IProgress<CopyProgress>? progress = null, CancellationToken cancel = default)
    {
        var passes = Passes(method);
        int chunk = DefaultChunk;
        using var buf = new AlignedBuffer(chunk);
        long total = length * passes.Count;
        long doneAll = 0;
        var sw = Stopwatch.StartNew();
        foreach (int pattern in passes)
        {
            if (pattern >= 0) buf.Span.Fill((byte)pattern);
            for (long off = 0; off < length; off += chunk)
            {
                cancel.ThrowIfCancellationRequested();
                int n = (int)Math.Min(chunk, length - off);
                if (pattern < 0) RandomNumberGenerator.Fill(buf.Span[..n]);
                dev.Write(offset + off, buf.Span[..n]);
                doneAll += n;
                if ((off / chunk) % 4 == 3 || off + n == length)
                    progress?.Report(new CopyProgress(doneAll, total, doneAll / Math.Max(sw.Elapsed.TotalSeconds, 0.001)));
            }
            dev.Flush();
        }
    }

    /// <summary>Reads every sector of a range. Returns the byte offsets of sectors that could not be read.</summary>
    public static List<long> SurfaceScan(IBlockDevice dev, long offset, long length,
        IProgress<CopyProgress>? progress = null, CancellationToken cancel = default, Action<long>? onBad = null)
    {
        var bad = new List<long>();
        int chunk = 1024 * 1024;
        int ss = dev.SectorSize;
        using var buf = new AlignedBuffer(chunk);
        var sw = Stopwatch.StartNew();
        for (long off = 0; off < length; off += chunk)
        {
            cancel.ThrowIfCancellationRequested();
            int n = (int)Math.Min(chunk, length - off);
            try { dev.Read(offset + off, buf.Span[..n]); }
            catch (Exception) when (!cancel.IsCancellationRequested)
            {
                // Narrow it down to single sectors.
                for (int s = 0; s < n; s += ss)
                {
                    try { dev.Read(offset + off + s, buf.Span[..ss]); }
                    catch (Exception) { bad.Add(offset + off + s); onBad?.Invoke(offset + off + s); }
                }
            }
            if ((off / chunk) % 32 == 31 || off + n == length)
                progress?.Report(new CopyProgress(off + n, length, (off + n) / Math.Max(sw.Elapsed.TotalSeconds, 0.001)));
        }
        return bad;
    }
}
