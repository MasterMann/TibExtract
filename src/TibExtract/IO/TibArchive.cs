using System.Buffers.Binary;
using TibExtract.Format;

namespace TibExtract.IO;

/// <summary>
/// A backup chain opened up to one version: the selected slice and every older slice it refers to.
/// Record offsets address the slices laid end to end, without volume headers and footers.
/// </summary>
public sealed class TibArchive : IDisposable
{
    private readonly TibVolume[] _volumes;
    private readonly long[] _starts;

    private TibArchive(TibVolume[] volumes)
    {
        _volumes = volumes;
        _starts = new long[volumes.Length];

        long offset = 0;

        for (int i = 0; i < volumes.Length; i++)
        {
            _starts[i] = offset;
            offset += volumes[i].SliceLength;
        }

        Length = offset;

        Span<byte> trailer = stackalloc byte[TibConstants.SliceTrailerLength];
        Read(Length - trailer.Length, trailer);
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(trailer[8..]);

        if (magic == TibConstants.SectorSliceMagic)
            throw new NotSupportedException("This is a disk-level (sector) backup. Only file-level backups are supported.");

        if (magic != TibConstants.FileSliceMagic)
            throw new InvalidDataException($"Slice trailer has an unknown magic {magic:X8}.");

        MetadataOffset = BinaryPrimitives.ReadInt64LittleEndian(trailer);

        if (MetadataOffset < SliceStart || MetadataOffset >= Length)
            throw new InvalidDataException("Slice trailer points outside the slice.");
    }

    /// <summary>Volumes of the chain, oldest slice first. The last one is the selected version.</summary>
    public IReadOnlyList<TibVolume> Volumes => _volumes;

    /// <summary>Total length of the addressable slice data.</summary>
    public long Length { get; }

    /// <summary>Archive offset at which the selected slice starts. Records below it belong to older slices.</summary>
    public long SliceStart => _starts[^1];

    /// <summary>Archive offset of the first metadata record (config) of the selected slice.</summary>
    public long MetadataOffset { get; }

    /// <summary>
    /// Opens the backup version stored in <paramref name="path"/>. Older slices of the same chain are located
    /// by their header keys among the files with the same extension in the same directory, so file names do not matter.
    /// </summary>
    /// <exception cref="FileNotFoundException">An older slice of the chain is not in the directory.</exception>
    /// <exception cref="InvalidDataException">A volume is damaged, unfinished, or inconsistent with the chain.</exception>
    /// <exception cref="NotSupportedException">The backup is disk-level, or a slice is split into several volumes.</exception>
    public static TibArchive Open(string path)
    {
        path = Path.GetFullPath(path);

        var volumes = new List<TibVolume>();

        try
        {
            TibVolume target = TibVolume.Open(path);
            volumes.Add(target);

            SliceTableEntry[] table = target.SliceTable;

            if (table[^1].SliceKey != target.Header.SliceKey)
                throw new InvalidDataException("Volume footer does not describe the volume's own slice.");

            if (table.Length > 1)
            {
                Dictionary<uint, string> siblings = FindSiblings(path, target.Header.ArchiveId);

                for (int i = table.Length - 2; i >= 0; i--)
                {
                    if (!siblings.TryGetValue(table[i].SliceKey, out string? sibling))
                    {
                        throw new FileNotFoundException(
                            $"Slice {i + 1} of the chain (key {table[i].SliceKey:X8}) is not next to '{path}'. An incremental backup needs every older slice.");
                    }

                    TibVolume volume = TibVolume.Open(sibling);
                    volumes.Add(volume);

                    if (volume.SliceLength != table[i].Length)
                        throw new InvalidDataException($"'{sibling}' has another slice length than the chain records for it.");
                }

                volumes.Reverse();
            }

            return new TibArchive([.. volumes]);
        }
        catch
        {
            foreach (TibVolume volume in volumes)
                volume.Dispose();

            throw;
        }
    }

    /// <summary>Reads the configuration and the listing of the selected slice.</summary>
    /// <returns>The slice's own configuration (the first config record) and its listing.</returns>
    /// <exception cref="InvalidDataException">The metadata is damaged or lacks a config or listing record.</exception>
    public (SliceConfig Config, TibListing Listing) ReadMetadata()
    {
        using var inflater = new RecordInflater();

        SliceConfig? config = null;
        TibListing? listing = null;
        long offset = MetadataOffset;

        while (true)
        {
            // The metadata is the last part of the slice; let the first read fetch all of it.
            int sizeHint = (int)Math.Min(Length - offset, 1 << 28);
            ReadOnlySpan<byte> payload = inflater.Read(this, offset, out RecordType type, out offset, sizeHint);

            if (type == RecordType.End)
                break;

            if (type == RecordType.Config)
                config ??= SliceConfig.Parse(payload);
            else if (type == RecordType.Listing)
                listing = TibListing.Parse(payload.ToArray());
            else
                throw new InvalidDataException($"Unexpected record of type {type} in the slice metadata.");
        }

        if (config is null || listing is null)
            throw new InvalidDataException("Slice metadata lacks its config or listing record.");

        return (config, listing);
    }

    /// <summary>
    /// Reads archive bytes starting at <paramref name="offset"/>. A read never crosses into the next slice,
    /// because no record does. The call is safe from any number of threads.
    /// </summary>
    /// <returns>Number of bytes read; less than the buffer length only at the end of the slice.</returns>
    /// <exception cref="InvalidDataException">The offset lies outside the archive.</exception>
    public int Read(long offset, Span<byte> buffer)
    {
        if ((ulong)offset >= (ulong)Length)
            throw new InvalidDataException($"Offset {offset} lies outside the archive.");

        int index = _starts.Length - 1;

        while (_starts[index] > offset)
            index--;

        return _volumes[index].Read(offset - _starts[index], buffer);
    }

    public void Dispose()
    {
        foreach (TibVolume volume in _volumes)
            volume.Dispose();
    }

    private static Dictionary<uint, string> FindSiblings(string path, ulong archiveId)
    {
        var siblings = new Dictionary<uint, string>();
        string directory = Path.GetDirectoryName(path)!;

        foreach (string candidate in Directory.EnumerateFiles(directory, "*" + Path.GetExtension(path)))
        {
            if (string.Equals(candidate, path, StringComparison.OrdinalIgnoreCase))
                continue;

            VolumeHeader header;

            try
            {
                header = TibVolume.ReadHeader(candidate);
            }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (header.ArchiveId != archiveId)
                continue;

            if (!siblings.TryAdd(header.SliceKey, candidate))
                throw new NotSupportedException($"Slice {header.SliceKey:X8} is split into several volumes, which is not supported.");
        }

        return siblings;
    }
}
