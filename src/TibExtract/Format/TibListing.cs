using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace TibExtract.Format;

/// <summary>Kind bits of a listing entry.</summary>
[Flags]
public enum EntryFlags : uint
{
    None = 0,

    /// <summary>Set on every directory, including drive roots and directory links.</summary>
    Directory = 0x80,
}

/// <summary>
/// One file, directory or link of a slice listing. Strings stay in the decoded listing buffer;
/// read them through <see cref="TibListing"/>.
/// </summary>
public readonly struct TibEntry
{
    internal int PathOffset { get; init; }

    internal int PathChars { get; init; }

    internal int HardLinkOffset { get; init; }

    internal int HardLinkChars { get; init; }

    internal int LinkOffset { get; init; }

    internal int LinkChars { get; init; }

    /// <summary>Last write time in milliseconds since 1970-01-01 UTC; 0 for drive roots.</summary>
    public long ModifiedUnixMs { get; init; }

    /// <summary>Size of the unnamed data stream in bytes; 0 for directories.</summary>
    public long Size { get; init; }

    /// <summary>Archive offset of the <see cref="RecordType.EntryStart"/> record of the entry.</summary>
    public long MetaOffset { get; init; }

    /// <summary>Kind bits. 0 for files, 0x80 for directories, 0x83 for drive roots, 0x96 for directory links.</summary>
    public EntryFlags Flags { get; init; }

    /// <summary>1 for an entry of this backup version, 3 for an entry of an older version that this version no longer has.</summary>
    public uint State { get; init; }

    /// <summary>
    /// The entry belonged to an older backup version and is gone in this one. Acronis hides such entries;
    /// their data is still in the older slice.
    /// </summary>
    public bool IsDeleted => (State & 2) != 0;

    public bool IsDirectory => (Flags & EntryFlags.Directory) != 0;

    /// <summary>The entry is another name of a file that the listing also holds under <see cref="TibListing.HardLinkTarget"/>.</summary>
    public bool IsHardLink => HardLinkChars > 0;

    /// <summary>The entry is a symbolic link or junction; <see cref="TibListing.LinkTarget"/> holds its target.</summary>
    public bool IsLink => LinkChars > 0;
}

/// <summary>
/// The decoded <see cref="RecordType.Listing"/> record of a slice: every entry of that backup version, plus the
/// entries older versions had and this one dropped (<see cref="TibEntry.IsDeleted"/>).
/// </summary>
public sealed class TibListing
{
    private const int FixedTailLength = 8 + 4 + 8 + 8 + 8 + 4 + 8 + 4 + 4;

    private readonly byte[] _data;

    private TibListing(byte[] data, TibEntry[] entries)
    {
        _data = data;
        Entries = entries;
    }

    /// <summary>Entries in archive order. A directory always precedes its children.</summary>
    public TibEntry[] Entries { get; }

    /// <summary>Path as stored: drive, colon and forward slashes, for example `E:/Projects/App`.</summary>
    public ReadOnlySpan<char> Path(in TibEntry entry) => Chars(entry.PathOffset, entry.PathChars);

    /// <summary>Stored path of the first name of the file, or empty when the entry is not a hard link.</summary>
    public ReadOnlySpan<char> HardLinkTarget(in TibEntry entry) => Chars(entry.HardLinkOffset, entry.HardLinkChars);

    /// <summary>Stored target path of a symbolic link or junction, or empty.</summary>
    public ReadOnlySpan<char> LinkTarget(in TibEntry entry) => Chars(entry.LinkOffset, entry.LinkChars);

    /// <summary>Parses the payload of a listing record.</summary>
    /// <param name="data">Decoded payload. The listing keeps the array, so the caller must not change it afterwards.</param>
    /// <exception cref="InvalidDataException">An entry runs past the end of the payload or the payload has trailing bytes.</exception>
    public static TibListing Parse(byte[] data)
    {
        if (!BitConverter.IsLittleEndian)
            throw new PlatformNotSupportedException("The listing is read in place as UTF-16LE and needs a little-endian machine.");

        var reader = new SpanReader(data);
        uint count = reader.ReadUInt32();

        if (count > data.Length / 64)
            throw new InvalidDataException($"Listing claims {count} entries, more than its {data.Length} bytes can hold.");

        var entries = new TibEntry[count];

        for (int i = 0; i < entries.Length; i++)
        {
            int pathChars = reader.ReadCharCount();
            int pathOffset = reader.Position;
            ReadOnlySpan<byte> path = reader.ReadBytes(pathChars * 2);

            // The stored path ends with a NUL character.
            if (pathChars > 0 && path[^2] == 0 && path[^1] == 0)
                pathChars--;

            reader.Skip(4);                                 // 41 + character counts of the strings below
            reader.Skip(reader.ReadCharCount() * 2);        // name, repeated in the name block
            reader.Skip(reader.ReadCharCount() * 2);        // name block: name, NUL, UInt32 2, UInt32 n, 8.3 name of n chars, NUL

            ReadOnlySpan<byte> tail = reader.ReadBytes(FixedTailLength);
            long modified = BinaryPrimitives.ReadInt64LittleEndian(tail);
            // tail[8..12]: hash shared by entries with the same security descriptor
            long size = BinaryPrimitives.ReadInt64LittleEndian(tail[12..]);
            // tail[20..28]: the size again
            long metaOffset = BinaryPrimitives.ReadInt64LittleEndian(tail[28..]);
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(tail[36..]);
            // tail[40..48]: the metadata offset again
            uint state = BinaryPrimitives.ReadUInt32LittleEndian(tail[48..]);
            // tail[52..56]: constant per slice, 0 on hard link entries

            int hardLinkChars = reader.ReadCharCount();
            int hardLinkOffset = reader.Position;
            reader.Skip(hardLinkChars * 2);

            reader.Skip(4 + 6);                             // hard link group value, then zeros

            int linkChars = reader.ReadCharCount();
            int linkOffset = reader.Position;
            reader.Skip(linkChars * 2);

            if (size < 0 || metaOffset < 0)
                throw new InvalidDataException($"Listing entry {i} holds a negative size or offset.");

            entries[i] = new TibEntry
            {
                PathOffset = pathOffset,
                PathChars = pathChars,
                HardLinkOffset = hardLinkOffset,
                HardLinkChars = hardLinkChars,
                LinkOffset = linkOffset,
                LinkChars = linkChars,
                ModifiedUnixMs = modified,
                Size = size,
                MetaOffset = metaOffset,
                Flags = (EntryFlags)flags,
                State = state,
            };
        }

        if (reader.Position != data.Length)
            throw new InvalidDataException($"Listing has {data.Length - reader.Position} unread bytes after its last entry.");

        return new TibListing(data, entries);
    }

    private ReadOnlySpan<char> Chars(int offset, int chars) =>
        MemoryMarshal.Cast<byte, char>(_data.AsSpan(offset, chars * 2));

    private ref struct SpanReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;

        public int Position { get; private set; }

        public uint ReadUInt32() => BinaryPrimitives.ReadUInt32LittleEndian(ReadBytes(4));

        public int ReadCharCount()
        {
            uint chars = ReadUInt32();

            if (chars > (uint)(_data.Length - Position) / 2)
                throw new InvalidDataException($"Listing string at offset {Position - 4} runs past the end of the record.");

            return (int)chars;
        }

        public ReadOnlySpan<byte> ReadBytes(int count)
        {
            if (count > _data.Length - Position)
                throw new InvalidDataException($"Listing is truncated at offset {Position}.");

            ReadOnlySpan<byte> result = _data.Slice(Position, count);
            Position += count;
            return result;
        }

        public void Skip(int count) => ReadBytes(count);
    }
}
