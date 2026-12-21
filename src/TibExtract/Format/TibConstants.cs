namespace TibExtract.Format;

/// <summary>Fixed values of the Windows `.tib` container written by True Image 2015 and later.</summary>
public static class TibConstants
{
    /// <summary>First four bytes of every volume, read as a little-endian UInt32 (`CE 24 B9 A2` on disk).</summary>
    public const uint VolumeMagic = 0xA2B924CE;

    /// <summary>Length of the volume header of the Windows variant.</summary>
    public const int HeaderLength = 32;

    /// <summary>Length of one slice table entry in the volume footer: UInt32 slice key and UInt64 slice length.</summary>
    public const int SliceTableEntryLength = 12;

    /// <summary>Length of the slice trailer: UInt64 metadata offset and UInt32 magic.</summary>
    public const int SliceTrailerLength = 12;

    /// <summary>Trailer magic of a file-level slice (`2C 8A E1 94` on disk).</summary>
    public const uint FileSliceMagic = 0x94E18A2C;

    /// <summary>Trailer magic of a disk-level (sector) slice (`2B 8A E1 94` on disk).</summary>
    public const uint SectorSliceMagic = 0x94E18A2B;

    /// <summary>Uncompressed size of a full data chunk; no chunk holds more.</summary>
    public const int ChunkSize = 256 * 1024;

    /// <summary>Length of the binary prefix of a config record, before the attribute count.</summary>
    public const int ConfigPrefixLength = 165;

    /// <summary>Milliseconds between 1601-01-01 and 1970-01-01, for converting stored Unix times to FILETIME.</summary>
    public const long UnixEpochInFileTimeMs = 11_644_473_600_000;
}

/// <summary>Record type byte that precedes every compressed record.</summary>
public enum RecordType : byte
{
    /// <summary>UInt32 Win32 file attributes of the entry. Raw deflate.</summary>
    Attributes = 1,

    /// <summary>BackupRead stream headers of an entry without data (directory, empty file, reparse point). Raw deflate.</summary>
    StreamHeaders = 2,

    /// <summary>Two UInt64 Unix-millisecond times: last write, then creation. Raw deflate.</summary>
    Timestamps = 5,

    /// <summary>Slice configuration: binary prefix and XML attributes. Raw deflate.</summary>
    Config = 101,

    /// <summary>Start of the metadata chain of one entry; five zero bytes. Raw deflate.</summary>
    EntryStart = 102,

    /// <summary>List of every entry visible in the slice. Raw deflate.</summary>
    Listing = 103,

    /// <summary>End of the slice metadata; empty payload. Raw deflate.</summary>
    End = 104,

    /// <summary>Chunk index of the data streams of one file plus its BackupRead stream headers. Zlib.</summary>
    ChunkIndex = 108,

    /// <summary>Up to 256 KiB of file data. Zlib.</summary>
    Chunk = 109,

    /// <summary>Marks the end of the chunks of one file; empty payload. Zlib.</summary>
    ChunkEnd = 110,
}

/// <summary>BackupRead stream identifiers found in <see cref="RecordType.StreamHeaders"/> and <see cref="RecordType.ChunkIndex"/>.</summary>
public enum BackupStreamId : uint
{
    Data = 1,
    ExtendedAttributes = 2,
    Security = 3,
    AlternateData = 4,
    Link = 5,
    PropertyData = 6,
    ObjectId = 7,
    ReparseData = 8,
    SparseBlock = 9,
}
