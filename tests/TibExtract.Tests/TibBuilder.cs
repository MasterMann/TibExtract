using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace TibExtract.Tests;

/// <summary>
/// Writes small `.tib` volumes for tests, following FORMAT.md. It compresses with System.IO.Compression and has
/// its own checksums, so it shares no code with the reader under test.
/// </summary>
internal sealed class TibBuilder
{
    public const int ChunkSize = 256 * 1024;

    private readonly MemoryStream _slice = new();
    private readonly long _sliceStart;
    private readonly List<Entry> _entries = [];

    /// <param name="sliceStart">Archive offset at which this slice starts: the summed length of the older slices.</param>
    /// <param name="carriedOver">Entries of older slices that the listing of this slice repeats, present or marked deleted.</param>
    public TibBuilder(long sliceStart = 0, IEnumerable<Entry>? carriedOver = null)
    {
        _sliceStart = sliceStart;

        if (carriedOver is not null)
            _entries.AddRange(carriedOver);
    }

    public IReadOnlyList<Entry> Entries => _entries;

    /// <summary>Set to corrupt the MD5 of every chunk written afterwards.</summary>
    public bool WrongMd5 { get; set; }

    /// <summary>Trailer magic; defaults to the file-level value.</summary>
    public uint TrailerMagic { get; set; } = 0x94E18A2C;

    public string Encryption { get; set; } = "none";

    public void AddDirectory(string path, long modifiedMs = 0, long createdMs = 0, uint attributes = 0x10)
    {
        long meta = Position;
        WriteRaw(102, new byte[5]);
        WriteRaw(1, BitConverter.GetBytes(attributes));
        WriteRaw(2, StreamHeader(3, 2, 0));
        WriteRaw(5, [.. BitConverter.GetBytes(modifiedMs), .. BitConverter.GetBytes(createdMs)]);

        _entries.Add(new Entry(path, modifiedMs, 0, meta, 0x80, null, null));
    }

    public void AddFile(string path, byte[] content, long modifiedMs = 0, long createdMs = 0, uint attributes = 0x20)
    {
        var handles = new MemoryStream();
        int chunks = 0;

        for (int offset = 0; offset < content.Length; offset += ChunkSize)
        {
            // Like the real writer, store a chunk without its trailing zeros and leave out a chunk of zeros.
            ReadOnlySpan<byte> chunk = content.AsSpan(offset, Math.Min(ChunkSize, content.Length - offset)).TrimEnd((byte)0);

            if (chunk.IsEmpty)
                continue;

            byte[] md5 = MD5.HashData(chunk);

            if (WrongMd5)
                md5[0] ^= 0xFF;

            handles.Write(BitConverter.GetBytes((long)offset));
            handles.Write(BitConverter.GetBytes(Position));
            handles.Write(md5);

            WriteZlib(109, chunk);
            chunks++;
        }

        if (chunks > 0)
            WriteZlib(110, []);

        long meta = Position;
        WriteRaw(102, new byte[5]);
        WriteRaw(1, BitConverter.GetBytes(attributes));

        if (content.Length > 0)
        {
            WriteZlib(108,
            [
                0x01, 0x02, (byte)(chunks > 0 ? 0x00 : 0x07), (byte)(chunks > 0 ? 0x10 : 0x00), 0x01, 0x00, 0x00, 0x00,
                .. BitConverter.GetBytes((long)content.Length),
                .. BitConverter.GetBytes(chunks),
                .. handles.ToArray(),
                .. StreamHeader(3, 2, 0),
                .. StreamHeader(1, 0, content.Length),
            ]);
        }
        else
        {
            WriteRaw(2, StreamHeader(3, 2, 0));
        }

        WriteRaw(5, [.. BitConverter.GetBytes(modifiedMs), .. BitConverter.GetBytes(createdMs)]);

        _entries.Add(new Entry(path, modifiedMs, content.Length, meta, 0, null, null));
    }

    /// <summary>Adds another name for a file added before. Both names share one metadata chain.</summary>
    public void AddHardLink(string path, string firstName)
    {
        Entry first = _entries.Single(e => e.Path == firstName);
        _entries.Add(first with { Path = path, HardLinkTarget = firstName });
    }

    public void AddDirectoryLink(string path, string target)
    {
        long meta = Position;
        WriteRaw(102, new byte[5]);
        WriteRaw(1, BitConverter.GetBytes(0x410u));
        WriteRaw(2, [.. StreamHeader(3, 2, 0), .. StreamHeader(8, 0, 4), 1, 2, 3, 4]);
        WriteRaw(5, new byte[16]);

        _entries.Add(new Entry(path, 0, 0, meta, 0x96, null, target));
    }

    /// <summary>Finishes the slice and returns the bytes of its volume file.</summary>
    /// <param name="archiveId">Shared by all volumes of a chain.</param>
    /// <param name="sliceKey">Identifies this slice.</param>
    /// <param name="sequence">One-based position in the chain.</param>
    /// <param name="olderSlices">Key and slice length of each older slice, oldest first.</param>
    /// <param name="sliceLength">Receives the length of this slice's data.</param>
    public byte[] Build(ulong archiveId, uint sliceKey, uint sequence, IReadOnlyList<(uint Key, long Length)> olderSlices, out long sliceLength)
    {
        long metadataOffset = Position;
        WriteRaw(101, Config());
        WriteRaw(103, Listing());
        WriteRaw(104, []);
        _slice.Write(BitConverter.GetBytes(metadataOffset));
        _slice.Write(BitConverter.GetBytes(TrailerMagic));

        byte[] slice = _slice.ToArray();
        sliceLength = slice.Length;

        byte[] header = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(header, 0xA2B924CE);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), 32);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(8), archiveId);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), sliceKey);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20), sequence);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24), Adler32(header));

        var volume = new MemoryStream();
        volume.Write(header);
        volume.Write(slice);

        int footerLength = ((olderSlices.Count + 1) * 12) + 32;
        long unpadded = volume.Length + footerLength;
        volume.Write(new byte[(int)((512 - (unpadded % 512)) % 512)]);

        foreach ((uint key, long length) in olderSlices)
        {
            volume.Write(BitConverter.GetBytes(key));
            volume.Write(BitConverter.GetBytes(length));
        }

        volume.Write(BitConverter.GetBytes(sliceKey));
        volume.Write(BitConverter.GetBytes(sliceLength));
        volume.Write(header.Reverse().ToArray());

        return volume.ToArray();
    }

    public byte[] Listing()
    {
        var listing = new MemoryStream();
        listing.Write(BitConverter.GetBytes(_entries.Count));

        foreach (Entry entry in _entries)
        {
            string name = entry.Path[(entry.Path.LastIndexOf('/') + 1)..];
            byte[] block = [.. Utf16(name), 0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0];
            string hardLink = entry.HardLinkTarget ?? "";
            string link = entry.LinkTarget ?? "";

            listing.Write(BitConverter.GetBytes(entry.Path.Length + 1));
            listing.Write(Utf16(entry.Path + "\0"));
            listing.Write(BitConverter.GetBytes(41 + name.Length + (block.Length / 2) + hardLink.Length + link.Length));
            listing.Write(BitConverter.GetBytes(name.Length));
            listing.Write(Utf16(name));
            listing.Write(BitConverter.GetBytes(block.Length / 2));
            listing.Write(block);
            listing.Write(BitConverter.GetBytes(entry.ModifiedMs));
            listing.Write(BitConverter.GetBytes(0x5EC0DE01u));
            listing.Write(BitConverter.GetBytes(entry.Size));
            listing.Write(BitConverter.GetBytes(entry.Size));
            listing.Write(BitConverter.GetBytes(entry.MetaOffset));
            listing.Write(BitConverter.GetBytes(entry.Flags));
            listing.Write(BitConverter.GetBytes(entry.MetaOffset));
            listing.Write(BitConverter.GetBytes(entry.Deleted ? 3u : 1u));
            listing.Write(BitConverter.GetBytes(hardLink.Length > 0 ? 0u : 0x51CE0001u));
            listing.Write(BitConverter.GetBytes(hardLink.Length));
            listing.Write(Utf16(hardLink));
            listing.Write(BitConverter.GetBytes(hardLink.Length > 0 ? 2 : 0));
            listing.Write(new byte[6]);
            listing.Write(BitConverter.GetBytes(link.Length));
            listing.Write(Utf16(link));
        }

        return listing.ToArray();
    }

    public static byte[] RawRecord(byte type, ReadOnlySpan<byte> payload)
    {
        var record = new MemoryStream();
        record.WriteByte(type);

        if (payload.IsEmpty)
        {
            // DeflateStream writes nothing for empty input; the real writer stores an empty final block.
            record.Write([0x03, 0x00]);
        }
        else
        {
            using var deflate = new DeflateStream(record, CompressionLevel.Optimal, leaveOpen: true);
            deflate.Write(payload);
        }

        record.Write(BitConverter.GetBytes(Crc32(payload)));
        return record.ToArray();
    }

    public static byte[] ZlibRecord(byte type, ReadOnlySpan<byte> payload)
    {
        var record = new MemoryStream();
        record.WriteByte(type);

        if (payload.IsEmpty)
        {
            record.Write([0x78, 0x01, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01]);
        }
        else
        {
            using var zlib = new ZLibStream(record, CompressionLevel.Fastest, leaveOpen: true);
            zlib.Write(payload);
        }

        return record.ToArray();
    }

    public static uint Adler32(ReadOnlySpan<byte> data)
    {
        uint a = 1, b = 0;

        foreach (byte value in data)
        {
            a = (a + value) % 65521;
            b = (b + a) % 65521;
        }

        return (b << 16) | a;
    }

    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;

        foreach (byte value in data)
        {
            crc ^= value;

            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ (0xEDB88320 & (uint)-(int)(crc & 1));
        }

        return ~crc;
    }

    private long Position => _sliceStart + _slice.Position;

    private void WriteRaw(byte type, ReadOnlySpan<byte> payload) => _slice.Write(RawRecord(type, payload));

    private void WriteZlib(byte type, ReadOnlySpan<byte> payload) => _slice.Write(ZlibRecord(type, payload));

    private byte[] Config()
    {
        // Attribute values start with a byte order mark.
        string xml = $"{(char)0xFEFF}<metainfo><productinfo name=\"Test Image\"><version major=\"1\" minor=\"2\" /><build number=\"3\" /></productinfo>" +
            $"<compression value=\"normal\" /><encryption value=\"{Encryption}\" /></metainfo>";

        return
        [
            .. new byte[165],
            .. BitConverter.GetBytes(1),
            .. BitConverter.GetBytes("metainfo".Length),
            .. Utf16("metainfo"),
            .. BitConverter.GetBytes(xml.Length),
            .. Utf16(xml),
            0,
        ];
    }

    private static byte[] StreamHeader(uint id, uint attributes, long size) =>
        [.. BitConverter.GetBytes(id), .. BitConverter.GetBytes(attributes), .. BitConverter.GetBytes(size), .. BitConverter.GetBytes(0)];

    private static byte[] Utf16(string text) => Encoding.Unicode.GetBytes(text);

    public sealed record Entry(string Path, long ModifiedMs, long Size, long MetaOffset, uint Flags, string? HardLinkTarget, string? LinkTarget, bool Deleted = false);
}
