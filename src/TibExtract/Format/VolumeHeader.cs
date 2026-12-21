using System.Buffers.Binary;
using LibDeflate.Checksums;

namespace TibExtract.Format;

/// <summary>The 32-byte header at the start of a Windows `.tib` volume.</summary>
/// <param name="Variant">0 for the Windows container, 1 for the macOS container.</param>
/// <param name="ArchiveId">Eight bytes shared by every volume of one backup chain.</param>
/// <param name="SliceKey">Random value that identifies the slice; the footer slice table refers to it.</param>
/// <param name="Sequence">One-based position of the volume in the chain.</param>
/// <param name="Alignment">Always 32 in the Windows variant.</param>
public readonly record struct VolumeHeader(ushort Variant, ulong ArchiveId, uint SliceKey, uint Sequence, uint Alignment)
{
    /// <summary>Parses and validates a volume header.</summary>
    /// <param name="data">At least the first 32 bytes of the volume.</param>
    /// <exception cref="InvalidDataException">
    /// The magic is missing, the header describes another container variant, or the Adler-32 checksum does not match.
    /// </exception>
    public static VolumeHeader Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < TibConstants.HeaderLength)
            throw new InvalidDataException("File is too short to hold a .tib volume header.");

        if (BinaryPrimitives.ReadUInt32LittleEndian(data) != TibConstants.VolumeMagic)
            throw new InvalidDataException("Not a .tib volume: magic CE 24 B9 A2 is missing. (.tibx archives use another format.)");

        ushort length = BinaryPrimitives.ReadUInt16LittleEndian(data[4..]);
        ushort variant = BinaryPrimitives.ReadUInt16LittleEndian(data[6..]);

        if (length != TibConstants.HeaderLength || variant != 0)
            throw new InvalidDataException($"Unsupported .tib variant (header length {length}, variant {variant}); only the Windows container is supported.");

        Span<byte> copy = stackalloc byte[TibConstants.HeaderLength];
        data[..TibConstants.HeaderLength].CopyTo(copy);
        uint stored = BinaryPrimitives.ReadUInt32LittleEndian(copy[24..]);
        copy.Slice(24, 4).Clear();

        uint computed = new Adler32().Compute(copy);

        if (computed != stored)
            throw new InvalidDataException($"Volume header checksum mismatch (stored {stored:X8}, computed {computed:X8}).");

        return new VolumeHeader(
            variant,
            BinaryPrimitives.ReadUInt64LittleEndian(data[8..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[16..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[20..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[28..]));
    }
}

/// <summary>One entry of the slice table in a volume footer.</summary>
/// <param name="SliceKey">The <see cref="VolumeHeader.SliceKey"/> of the slice.</param>
/// <param name="Length">Length of the slice data in bytes, without header, padding and footer.</param>
public readonly record struct SliceTableEntry(uint SliceKey, long Length);

/// <summary>Parser for the footer at the end of the last volume of a slice.</summary>
public static class VolumeFooter
{
    /// <summary>
    /// Reads the slice table from the end of a volume. The footer is the header mirrored byte by byte,
    /// preceded by one 12-byte entry per slice of the chain up to this one, oldest first.
    /// </summary>
    /// <param name="header">The first 32 bytes of the volume.</param>
    /// <param name="tail">The last bytes of the volume; 4 KiB is ample.</param>
    /// <param name="volumeLength">Length of the whole volume file. It bounds the table, which lies between the slice data and the mirrored header.</param>
    /// <returns>The slice table, oldest slice first. The last entry describes this volume's slice.</returns>
    /// <exception cref="InvalidDataException">The mirrored header is missing (truncated or unfinished backup) or the table is inconsistent.</exception>
    public static SliceTableEntry[] Parse(ReadOnlySpan<byte> header, ReadOnlySpan<byte> tail, long volumeLength)
    {
        const int h = TibConstants.HeaderLength;
        const int e = TibConstants.SliceTableEntryLength;

        if (tail.Length < h + e)
            throw new InvalidDataException("Volume is too short to hold a footer.");

        ReadOnlySpan<byte> mirror = tail[^h..];

        for (int i = 0; i < h; i++)
        {
            if (mirror[h - 1 - i] != header[i])
                throw new InvalidDataException("Volume footer is missing: the file is truncated or the backup did not finish.");
        }

        var entries = new List<SliceTableEntry> { ReadEntry(tail.Slice(tail.Length - h - e, e)) };

        // The table sits in the gap between the end of this volume's slice data and the mirrored header.
        long gap = volumeLength - h - h - entries[0].Length;

        if (entries[0].Length < TibConstants.SliceTrailerLength || gap < e)
            throw new InvalidDataException("Volume footer is inconsistent: the slice length does not fit the file. A slice split into several volumes is not supported.");

        long maxEntries = Math.Min(gap / e, (tail.Length - h) / e);

        for (int i = 1; i < maxEntries; i++)
        {
            ReadOnlySpan<byte> entry = tail.Slice(tail.Length - h - ((i + 1) * e), e);

            if (entry.IndexOfAnyExcept((byte)0) < 0)
                break;

            entries.Add(ReadEntry(entry));
        }

        entries.Reverse();
        return [.. entries];
    }

    private static SliceTableEntry ReadEntry(ReadOnlySpan<byte> entry)
    {
        ulong length = BinaryPrimitives.ReadUInt64LittleEndian(entry[4..]);

        if (length > long.MaxValue)
            throw new InvalidDataException("Volume footer is inconsistent: slice length is out of range.");

        return new SliceTableEntry(BinaryPrimitives.ReadUInt32LittleEndian(entry), (long)length);
    }
}
