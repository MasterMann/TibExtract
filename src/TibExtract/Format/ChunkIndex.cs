using System.Buffers.Binary;

namespace TibExtract.Format;

/// <summary>Parser for the payload of a <see cref="RecordType.ChunkIndex"/> record.</summary>
/// <remarks>
/// Layout: 8-byte prefix that ends in a UInt32 stream count, then one block per data stream of the file, then the
/// BackupRead stream headers. The first block describes the unnamed stream: UInt64 length, UInt32 handle count,
/// the handles. Each further block describes an alternate data stream and starts with a UInt16 name size in bytes
/// and the name, for example <c>:Zone.Identifier:$DATA</c>.
/// <para>
/// A handle is 32 bytes: UInt64 offset in the stream, UInt64 archive offset of the <see cref="RecordType.Chunk"/>
/// record, and the MD5 of the chunk as stored.
/// </para>
/// <para>
/// A chunk covers at most 256 KiB from its offset. Ranges of the stream that no chunk covers are zeros: the writer
/// leaves out chunks that hold only zeros, so a file of zeros has no handles at all.
/// </para>
/// </remarks>
public static class ChunkIndex
{
    public const int PrefixLength = 8;
    public const int HandleLength = 32;
    public const int Md5Length = 16;

    /// <summary>Splits a chunk index into its parts.</summary>
    /// <param name="payload">Decoded record payload.</param>
    /// <param name="dataLength">Length of the unnamed data stream of the file.</param>
    /// <param name="handles">The handle table of the unnamed data stream, <see cref="HandleLength"/> bytes per chunk.</param>
    /// <param name="streamHeaders">The BackupRead stream headers that follow the last stream block.</param>
    /// <returns>Number of alternate data streams the index describes besides the unnamed stream.</returns>
    /// <exception cref="InvalidDataException">The prefix is unknown or a block runs past the payload.</exception>
    public static int Parse(ReadOnlySpan<byte> payload, out long dataLength, out ReadOnlySpan<byte> handles, out ReadOnlySpan<byte> streamHeaders)
    {
        // Prefix: 01 02, two bytes that vary (00 10 with chunks, 07 00 for a file of zeros), then the stream count.
        if (payload.Length < PrefixLength || payload[0] != 1 || payload[1] != 2)
            throw new InvalidDataException("Chunk index has an unknown header.");

        uint streams = BinaryPrimitives.ReadUInt32LittleEndian(payload[4..]);

        if (streams == 0 || streams > (uint)payload.Length)
            throw new InvalidDataException("Chunk index has an unknown header.");

        int position = ReadBlock(payload, PrefixLength, out dataLength, out handles);

        for (uint stream = 1; stream < streams; stream++)
        {
            if (payload.Length - position < 2)
                throw new InvalidDataException("Chunk index is truncated.");

            int nameSize = BinaryPrimitives.ReadUInt16LittleEndian(payload[position..]);

            if (nameSize > payload.Length - position - 2)
                throw new InvalidDataException("Chunk index is truncated.");

            position = ReadBlock(payload, position + 2 + nameSize, out _, out _);
        }

        streamHeaders = payload[position..];
        return (int)streams - 1;
    }

    /// <summary>Reads the length and handle table of one stream and returns the position after them.</summary>
    private static int ReadBlock(ReadOnlySpan<byte> payload, int position, out long length, out ReadOnlySpan<byte> handles)
    {
        if (payload.Length - position < 12)
            throw new InvalidDataException("Chunk index is truncated.");

        length = BinaryPrimitives.ReadInt64LittleEndian(payload[position..]);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(payload[(position + 8)..]);
        position += 12;

        if (length < 0 || count > (uint)(payload.Length - position) / HandleLength)
            throw new InvalidDataException("Chunk index is truncated.");

        handles = payload.Slice(position, (int)count * HandleLength);
        return position + handles.Length;
    }

    /// <summary>Offset of chunk <paramref name="index"/> in the file.</summary>
    public static long FileOffset(ReadOnlySpan<byte> handles, int index) =>
        BinaryPrimitives.ReadInt64LittleEndian(handles[(index * HandleLength)..]);

    /// <summary>
    /// Offset in the file at which the range of chunk <paramref name="index"/> ends: the start of the next chunk,
    /// the end of the file, or 256 KiB past its own start, whichever comes first.
    /// </summary>
    /// <param name="handles">The handle table.</param>
    /// <param name="index">Zero-based chunk number.</param>
    /// <param name="dataLength">Length of the file's data stream.</param>
    public static long FileEnd(ReadOnlySpan<byte> handles, int index, long dataLength)
    {
        long start = FileOffset(handles, index);
        long next = (index + 1) * HandleLength < handles.Length ? FileOffset(handles, index + 1) : dataLength;

        return Math.Min(Math.Min(next, dataLength), start + TibConstants.ChunkSize);
    }

    /// <summary>Archive offset of the chunk record of chunk <paramref name="index"/>.</summary>
    public static long RecordOffset(ReadOnlySpan<byte> handles, int index) =>
        BinaryPrimitives.ReadInt64LittleEndian(handles[((index * HandleLength) + 8)..]);

    /// <summary>MD5 of chunk <paramref name="index"/> as stored, that is without the trailing zeros the writer trimmed.</summary>
    public static ReadOnlySpan<byte> Md5(ReadOnlySpan<byte> handles, int index) =>
        handles.Slice((index * HandleLength) + 16, Md5Length);
}

/// <summary>Scanner for the BackupRead stream headers stored with every entry.</summary>
/// <remarks>
/// Each header is a WIN32_STREAM_ID: UInt32 stream id, UInt32 attributes, UInt64 size, UInt32 name size, then the name.
/// The stream content follows inline, except for the data streams (unnamed and alternate), whose content lives in chunk records.
/// </remarks>
public static class StreamHeaders
{
    private const int HeaderLength = 20;

    /// <summary>Returns a bit mask of the <see cref="BackupStreamId"/> values present, with bit <c>1 &lt;&lt; id</c> per stream.</summary>
    public static uint Scan(ReadOnlySpan<byte> data)
    {
        uint mask = 0;

        while (data.Length >= HeaderLength)
        {
            uint id = BinaryPrimitives.ReadUInt32LittleEndian(data);
            ulong size = BinaryPrimitives.ReadUInt64LittleEndian(data[8..]);
            uint nameSize = BinaryPrimitives.ReadUInt32LittleEndian(data[16..]);

            if (id is 0 or > 31)
                break;

            mask |= 1u << (int)id;

            bool inChunks = id is (uint)BackupStreamId.Data or (uint)BackupStreamId.AlternateData;
            ulong skip = HeaderLength + (ulong)nameSize + (inChunks ? 0 : size);

            if (skip > (ulong)data.Length)
                break;

            data = data[(int)skip..];
        }

        return mask;
    }

    public static bool Has(uint mask, BackupStreamId id) => (mask & (1u << (int)id)) != 0;
}
