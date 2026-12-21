using Microsoft.Win32.SafeHandles;
using TibExtract.Format;

namespace TibExtract.IO;

/// <summary>One `.tib` file, opened read-only. Reads are positional, so any number of threads can share a volume.</summary>
public sealed class TibVolume : IDisposable
{
    private const int FooterProbeLength = 4096;

    private readonly SafeFileHandle _handle;

    private TibVolume(string path, SafeFileHandle handle, long length)
    {
        Path = path;
        _handle = handle;
        FileLength = length;

        Span<byte> header = stackalloc byte[TibConstants.HeaderLength];
        ReadExactly(handle, header, 0);

        byte[] tail = new byte[(int)Math.Min(FooterProbeLength, length)];
        ReadExactly(handle, tail, length - tail.Length);

        Header = VolumeHeader.Parse(header);
        SliceTable = VolumeFooter.Parse(header, tail, length);
    }

    public string Path { get; }

    public long FileLength { get; }

    public VolumeHeader Header { get; }

    /// <summary>Slices of the chain up to and including this volume's slice, oldest first.</summary>
    public SliceTableEntry[] SliceTable { get; }

    /// <summary>Length of this volume's slice data, which starts right after the header.</summary>
    public long SliceLength => SliceTable[^1].Length;

    /// <summary>Reads only the header of a volume, to identify it without reading its footer.</summary>
    /// <exception cref="InvalidDataException">The file is not a Windows `.tib` volume.</exception>
    public static VolumeHeader ReadHeader(string path)
    {
        Span<byte> header = stackalloc byte[TibConstants.HeaderLength];

        using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        int read = RandomAccess.Read(handle, header, 0);

        return VolumeHeader.Parse(header[..read]);
    }

    /// <summary>Opens a volume and reads its header and footer. The file is opened read-only and shared for reading.</summary>
    /// <exception cref="InvalidDataException">The file is not a complete Windows `.tib` volume.</exception>
    public static TibVolume Open(string path)
    {
        SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);

        try
        {
            long length = RandomAccess.GetLength(handle);

            if (length < TibConstants.HeaderLength * 2)
                throw new InvalidDataException($"'{path}' is too short to be a .tib volume.");

            return new TibVolume(path, handle, length);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Reads slice data. The read stops at the end of the slice.</summary>
    /// <param name="sliceOffset">Offset from the start of the slice data.</param>
    /// <param name="buffer">Receives the bytes.</param>
    /// <returns>Number of bytes read; less than the buffer length only at the end of the slice.</returns>
    public int Read(long sliceOffset, Span<byte> buffer)
    {
        int wanted = (int)Math.Min(buffer.Length, SliceLength - sliceOffset);
        int total = 0;

        while (total < wanted)
        {
            int read = RandomAccess.Read(_handle, buffer[total..wanted], TibConstants.HeaderLength + sliceOffset + total);

            if (read == 0)
                throw new EndOfStreamException($"'{Path}' ended before its slice data did.");

            total += read;
        }

        return total;
    }

    public void Dispose() => _handle.Dispose();

    private static void ReadExactly(SafeFileHandle handle, Span<byte> buffer, long offset)
    {
        int total = 0;

        while (total < buffer.Length)
        {
            int read = RandomAccess.Read(handle, buffer[total..], offset + total);

            if (read == 0)
                throw new EndOfStreamException("The volume is shorter than its reported length.");

            total += read;
        }
    }
}
