using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DiskParted.Core;

/// <summary>Sector-addressable storage: a physical disk, a volume, a shadow copy, or a plain file in tests.</summary>
public interface IBlockDevice : IDisposable
{
    int SectorSize { get; }
    void Read(long offset, Span<byte> buffer);
    void Write(long offset, ReadOnlySpan<byte> buffer);
    void Flush();
}

/// <summary>Native memory aligned for unbuffered disk I/O.</summary>
public sealed unsafe class AlignedBuffer : IDisposable
{
    private byte* _ptr;
    public int Length { get; }

    public AlignedBuffer(int length, int alignment = 4096)
    {
        Length = length;
        _ptr = (byte*)NativeMemory.AlignedAlloc((nuint)length, (nuint)alignment);
        Span.Clear();
    }

    public Span<byte> Span => _ptr == null ? throw new ObjectDisposedException(nameof(AlignedBuffer)) : new Span<byte>(_ptr, Length);

    public void Dispose()
    {
        if (_ptr != null) { NativeMemory.AlignedFree(_ptr); _ptr = null; }
    }
}

/// <summary>A Windows device path (\\.\PhysicalDriveN, a volume, a shadow copy) opened unbuffered.</summary>
public unsafe class RawDevice : IBlockDevice
{
    public SafeFileHandle Handle { get; }
    public int SectorSize { get; }
    public string Path { get; }

    public RawDevice(string path, int sectorSize, bool readOnly = false)
    {
        Path = path;
        SectorSize = sectorSize;
        Handle = Native.Open(path, Native.FILE_FLAG_NO_BUFFERING | (readOnly ? 0 : Native.FILE_FLAG_WRITE_THROUGH), readOnly);
    }

    public long Length => Native.GetLength(Handle);

    /// <summary>Lets a volume handle read past the end of the file system (the NTFS backup boot sector).</summary>
    public void AllowExtendedIo() => Native.Ioctl(Handle, Native.FSCTL_ALLOW_EXTENDED_DASD_IO);

    public void Read(long offset, Span<byte> buffer)
    {
        fixed (byte* p = buffer) Io(offset, p, buffer.Length, write: false);
    }

    public void Write(long offset, ReadOnlySpan<byte> buffer)
    {
        fixed (byte* p = buffer) Io(offset, p, buffer.Length, write: true);
    }

    private void Io(long offset, byte* p, int length, bool write)
    {
        if (offset % SectorSize != 0 || length % SectorSize != 0 || (nuint)p % (nuint)SectorSize != 0)
            throw new ArgumentException("Raw disk I/O must be sector aligned.");
        var ov = new NativeOverlapped { OffsetLow = unchecked((int)offset), OffsetHigh = (int)(offset >> 32) };
        uint done;
        bool ok = write
            ? Native.WriteFile(Handle, p, (uint)length, out done, &ov)
            : Native.ReadFile(Handle, p, (uint)length, out done, &ov);
        if (!ok)
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"{(write ? "Write" : "Read")} failed at byte offset {offset} of {Path}");
        if (done != length)
            throw new IOException($"Short {(write ? "write" : "read")} at byte offset {offset} of {Path}: {done} of {length} bytes");
    }

    public void Flush()
    {
        if (!Native.FlushFileBuffers(Handle))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Flushing the disk failed");
    }

    public void Dispose() => Handle.Dispose();
}

/// <summary>\\.\PhysicalDriveN opened unbuffered and write-through.</summary>
public sealed class RawDiskDevice : RawDevice
{
    public RawDiskDevice(int diskNumber, int sectorSize, bool readOnly = false)
        : base($@"\\.\PhysicalDrive{diskNumber}", sectorSize, readOnly) { }
}

/// <summary>A disk image file. Used by the tests.</summary>
public sealed class FileBlockDevice : IBlockDevice
{
    private readonly FileStream _fs;
    public int SectorSize { get; }

    public FileBlockDevice(string path, int sectorSize = 512)
    {
        SectorSize = sectorSize;
        _fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    public long Length => _fs.Length;
    public void Read(long offset, Span<byte> buffer) { _fs.Position = offset; _fs.ReadExactly(buffer); }
    public void Write(long offset, ReadOnlySpan<byte> buffer) { _fs.Position = offset; _fs.Write(buffer); }
    public void Flush() => _fs.Flush(true);
    public void Dispose() => _fs.Dispose();
}

/// <summary>A window onto part of another device, e.g. one partition of a disk image.</summary>
public sealed class SliceDevice : IBlockDevice
{
    private readonly IBlockDevice _inner;
    private readonly long _start, _length;
    public SliceDevice(IBlockDevice inner, long start, long length) { _inner = inner; _start = start; _length = length; }
    public int SectorSize => _inner.SectorSize;
    public long Length => _length;
    public void Read(long offset, Span<byte> buffer) { Check(offset, buffer.Length); _inner.Read(_start + offset, buffer); }
    public void Write(long offset, ReadOnlySpan<byte> buffer) { Check(offset, buffer.Length); _inner.Write(_start + offset, buffer); }
    private void Check(long offset, int n) { if (offset < 0 || offset + n > _length) throw new ArgumentOutOfRangeException(nameof(offset), "I/O outside the partition."); }
    public void Flush() => _inner.Flush();
    public void Dispose() { }
}
