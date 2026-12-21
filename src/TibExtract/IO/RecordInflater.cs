using System.Buffers;
using System.Buffers.Binary;
using LibDeflate;
using LibDeflate.Checksums;
using TibExtract.Format;

namespace TibExtract.IO;

/// <summary>Attributes, times and data layout of one entry, read from its metadata chain.</summary>
public struct EntryMetadata
{
    /// <summary>Win32 file attributes.</summary>
    public uint Attributes;

    /// <summary>Last write time in milliseconds since 1970-01-01 UTC.</summary>
    public long ModifiedUnixMs;

    /// <summary>Creation time in milliseconds since 1970-01-01 UTC.</summary>
    public long CreatedUnixMs;

    /// <summary>Length of the unnamed data stream; 0 when the entry has no chunk index.</summary>
    public long DataLength;

    /// <summary>Number of chunk handles copied into the caller's handle buffer.</summary>
    public int ChunkCount;

    /// <summary>Bit mask of the BackupRead streams of the entry; see <see cref="StreamHeaders.Scan"/>.</summary>
    public uint Streams;
}

/// <summary>
/// Reads and inflates records. An instance owns native libdeflate state, a scratch buffer and two read-ahead
/// windows, so it serves one thread at a time; give every worker its own.
/// </summary>
/// <remarks>
/// A record does not store its compressed length. The inflater therefore reads a window of archive bytes and
/// lets libdeflate report how much of it the record used. When the window turns out too short it is read again,
/// four times larger. Neighbouring records are served from the same window: metadata chains and the chunks of
/// small files lie next to each other, so one read usually covers many of them.
/// </remarks>
public sealed class RecordInflater : IDisposable
{
    private const int MinimumRead = 128 * 1024;
    private const int MaximumRead = 1 << 30;
    private const int MaximumChunkRead = 1 + (2 * TibConstants.ChunkSize) + 4096;

    private readonly ZlibDecompressor _zlib = new();
    private readonly DeflateDecompressor _raw = new();
    private byte[] _payload = new byte[64 * 1024];
    private Window _metadata = new() { Buffer = [] };
    private Window _data = new() { Buffer = [] };

    /// <summary>Upper bound for the compressed size of <paramref name="length"/> bytes, with a generous margin over deflate's worst case.</summary>
    public static int CompressedBound(int length) => length + (length >> 3) + 64;

    /// <summary>Reads the record at <paramref name="offset"/> and verifies its checksum.</summary>
    /// <param name="archive">The archive to read from.</param>
    /// <param name="offset">Archive offset of the record type byte.</param>
    /// <param name="type">Type of the record.</param>
    /// <param name="nextOffset">Archive offset right after the record.</param>
    /// <param name="sizeHint">Expected compressed size, to fetch a large record with one read. 0 when unknown.</param>
    /// <returns>The inflated payload. It is valid until the next call on this instance.</returns>
    /// <exception cref="InvalidDataException">The type is unknown, the stream is damaged, or the checksum does not match.</exception>
    public ReadOnlySpan<byte> Read(TibArchive archive, long offset, out RecordType type, out long nextOffset, int sizeHint = 0)
    {
        int want = Math.Max(sizeHint, 1);

        while (true)
        {
            ReadOnlySpan<byte> input = Fill(ref _metadata, archive, offset, want);
            type = (RecordType)input[0];

            bool raw = type is RecordType.Attributes or RecordType.StreamHeaders or RecordType.Timestamps
                or RecordType.Config or RecordType.EntryStart or RecordType.Listing or RecordType.End;

            if (!raw && type is not (RecordType.ChunkIndex or RecordType.Chunk or RecordType.ChunkEnd))
                throw new InvalidDataException($"Unknown record type {input[0]} at offset {offset}.");

            Decompressor decompressor = raw ? _raw : _zlib;
            OperationStatus status = decompressor.Decompress(input[1..], _payload, out int written, out int read);

            if (status == OperationStatus.DestinationTooSmall && _payload.Length < Array.MaxLength)
            {
                _payload = new byte[(int)Math.Min((long)_payload.Length * 4, Array.MaxLength)];
                continue;
            }

            int length = 1 + read;

            // A raw deflate record ends with the CRC-32 of its payload; a zlib record carries its own Adler-32.
            if (status != OperationStatus.Done || (raw && input.Length < length + 4))
            {
                // libdeflate reports a stream that the window cuts short like a damaged one. Widen the window
                // until it reaches the end of the slice; only then is the record really damaged.
                if (_metadata.AtSliceEnd || input.Length >= MaximumRead)
                    throw new InvalidDataException($"Record of type {type} at offset {offset} is damaged ({status}).");

                // A record cut short by the end of a window first gets a window of its own, then larger ones.
                want = input.Length < MinimumRead ? MinimumRead : (int)Math.Min((long)input.Length * 4, MaximumRead);
                continue;
            }

            ReadOnlySpan<byte> payload = _payload.AsSpan(0, written);

            if (raw)
            {
                if (BinaryPrimitives.ReadUInt32LittleEndian(input[length..]) != new Crc32().Compute(payload))
                    throw new InvalidDataException($"Record of type {type} at offset {offset} fails its CRC-32.");

                length += 4;
            }

            nextOffset = offset + length;
            return payload;
        }
    }

    /// <summary>Reads the data chunk at <paramref name="offset"/> and inflates it into <paramref name="destination"/>.</summary>
    /// <param name="archive">The archive to read from.</param>
    /// <param name="offset">Archive offset of the chunk record.</param>
    /// <param name="destination">The chunk's range of the file; its length bounds what the chunk may hold.</param>
    /// <returns>Number of bytes written. It is smaller than the destination when the writer trimmed trailing zeros.</returns>
    /// <exception cref="InvalidDataException">The record is not a chunk, is damaged, or holds more data than the destination.</exception>
    public int ReadChunk(TibArchive archive, long offset, Span<byte> destination)
    {
        int want = 1 + CompressedBound(destination.Length);

        while (true)
        {
            ReadOnlySpan<byte> input = Fill(ref _data, archive, offset, want);

            if (TryInflateChunk(input, destination, out int written))
                return written;

            if (input[0] != (byte)RecordType.Chunk)
                throw new InvalidDataException($"Expected a data chunk at offset {offset}, found record type {input[0]}.");

            if (_data.AtSliceEnd || want >= MaximumChunkRead)
                throw new InvalidDataException($"Data chunk at offset {offset} is damaged or larger than its index entry says.");

            want = MaximumChunkRead;
        }
    }

    /// <summary>Inflates a chunk record that the caller has already read.</summary>
    /// <param name="record">Archive bytes starting at the record type byte; bytes after the record are ignored.</param>
    /// <param name="destination">The chunk's range of the file.</param>
    /// <param name="written">Number of bytes written.</param>
    /// <returns>False when the bytes are not a complete chunk record that fits the destination.</returns>
    public bool TryInflateChunk(ReadOnlySpan<byte> record, Span<byte> destination, out int written)
    {
        written = 0;

        return record.Length > 1
            && record[0] == (byte)RecordType.Chunk
            && _zlib.Decompress(record[1..], destination, out written, out _) == OperationStatus.Done;
    }

    /// <summary>Reads the metadata chain of an entry: entry start, attributes, chunk index or stream headers, timestamps.</summary>
    /// <param name="archive">The archive to read from.</param>
    /// <param name="metaOffset">The <see cref="TibEntry.MetaOffset"/> of the entry.</param>
    /// <param name="handles">
    /// Receives the chunk handle table (see <see cref="ChunkIndex"/>). The buffer is replaced by a larger one when needed.
    /// </param>
    /// <exception cref="InvalidDataException">The chain does not have the expected records.</exception>
    public EntryMetadata ReadEntry(TibArchive archive, long metaOffset, ref byte[] handles)
    {
        ReadOnlySpan<byte> payload = Read(archive, metaOffset, out RecordType type, out long offset);

        if (type != RecordType.EntryStart)
            throw new InvalidDataException($"Expected an entry start at offset {metaOffset}, found record type {type}.");

        EntryMetadata metadata = default;

        for (int i = 0; i < 8; i++)
        {
            long recordOffset = offset;
            payload = Read(archive, offset, out type, out offset);

            switch (type)
            {
                case RecordType.Attributes when payload.Length >= 4:
                    metadata.Attributes = BinaryPrimitives.ReadUInt32LittleEndian(payload);
                    break;

                case RecordType.StreamHeaders:
                    metadata.Streams |= StreamHeaders.Scan(payload);
                    break;

                case RecordType.ChunkIndex:
                    ChunkIndex.Parse(payload, out metadata.DataLength, out ReadOnlySpan<byte> table, out ReadOnlySpan<byte> streams);

                    if (handles.Length < table.Length)
                        handles = new byte[Math.Max(table.Length, handles.Length * 2)];

                    table.CopyTo(handles);
                    metadata.ChunkCount = table.Length / ChunkIndex.HandleLength;
                    metadata.Streams |= StreamHeaders.Scan(streams);
                    break;

                case RecordType.Timestamps when payload.Length >= 16:
                    metadata.ModifiedUnixMs = BinaryPrimitives.ReadInt64LittleEndian(payload);
                    metadata.CreatedUnixMs = BinaryPrimitives.ReadInt64LittleEndian(payload[8..]);
                    return metadata;

                default:
                    throw new InvalidDataException($"Unexpected record of type {type} at offset {recordOffset} in the metadata of an entry.");
            }
        }

        throw new InvalidDataException($"Metadata chain at offset {metaOffset} has no timestamps record.");
    }

    public void Dispose()
    {
        _zlib.Dispose();
        _raw.Dispose();
    }

    /// <summary>
    /// Returns the archive bytes from <paramref name="offset"/> on: at least <paramref name="want"/> of them unless
    /// the slice ends earlier. Serves them from the window when it holds them, otherwise reads the window anew.
    /// </summary>
    private static ReadOnlySpan<byte> Fill(ref Window window, TibArchive archive, long offset, int want)
    {
        long held = window.Offset + window.Length - offset;

        if (offset >= window.Offset && held > 0 && (held >= want || window.AtSliceEnd))
            return window.Buffer.AsSpan((int)(offset - window.Offset), (int)held);

        int size = Math.Max(want, MinimumRead);

        if (window.Buffer.Length < size)
            window.Buffer = new byte[size];

        window.Offset = offset;
        window.Length = archive.Read(offset, window.Buffer.AsSpan(0, size));
        window.AtSliceEnd = window.Length < size;

        return window.Buffer.AsSpan(0, window.Length);
    }

    private struct Window
    {
        public byte[] Buffer;
        public long Offset;
        public int Length;
        public bool AtSliceEnd;
    }
}
