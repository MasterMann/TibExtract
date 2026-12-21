using System.Buffers.Binary;
using TibExtract.Format;

namespace TibExtract.Tests;

[TestFixture]
public class FormatTests
{
    private static byte[] BuildVolume(out long sliceLength, params (uint Key, long Length)[] olderSlices)
    {
        var builder = new TibBuilder();
        builder.AddFile("C:/a.txt", [1, 2, 3]);
        return builder.Build(0x1122334455667788, 0xAABBCCDD, (uint)olderSlices.Length + 1, olderSlices, out sliceLength);
    }

    [Test]
    public void VolumeHeader_Parse_ReadsKeysAndSequence()
    {
        byte[] volume = BuildVolume(out _, (0x01020304, 1000));

        VolumeHeader header = VolumeHeader.Parse(volume);

        Assert.Multiple(() =>
        {
            Assert.That(header.ArchiveId, Is.EqualTo(0x1122334455667788));
            Assert.That(header.SliceKey, Is.EqualTo(0xAABBCCDD));
            Assert.That(header.Sequence, Is.EqualTo(2));
            Assert.That(header.Variant, Is.Zero);
        });
    }

    [Test]
    public void VolumeHeader_Parse_RejectsHeaderWithChangedByte()
    {
        byte[] volume = BuildVolume(out _);
        volume[17] ^= 0x01;

        Assert.That(() => VolumeHeader.Parse(volume), Throws.TypeOf<InvalidDataException>().With.Message.Contains("checksum"));
    }

    [Test]
    public void VolumeHeader_Parse_RejectsOtherContainer()
    {
        byte[] tibx = new byte[32];
        "Acronis archive"u8.CopyTo(tibx);

        Assert.That(() => VolumeHeader.Parse(tibx), Throws.TypeOf<InvalidDataException>().With.Message.Contains("magic"));
    }

    [Test]
    public void VolumeFooter_Parse_ReturnsSlicesOldestFirst()
    {
        byte[] volume = BuildVolume(out long sliceLength, (0x01020304, 1000), (0x05060708, 2000));

        SliceTableEntry[] table = VolumeFooter.Parse(volume.AsSpan(0, 32), volume, volume.Length);

        Assert.That(table, Is.EqualTo(new[]
        {
            new SliceTableEntry(0x01020304, 1000),
            new SliceTableEntry(0x05060708, 2000),
            new SliceTableEntry(0xAABBCCDD, sliceLength),
        }));
    }

    [Test]
    public void VolumeFooter_Parse_DoesNotTakeSliceDataForTableEntries()
    {
        // Without padding the slice trailer directly precedes the table; its bytes must not be read as an older slice.
        byte[] padded = BuildVolume(out long sliceLength);
        byte[] volume = [.. padded.AsSpan(0, 32 + (int)sliceLength), .. padded.AsSpan(padded.Length - 44)];

        SliceTableEntry[] table = VolumeFooter.Parse(volume.AsSpan(0, 32), volume, volume.Length);

        Assert.That(table, Is.EqualTo(new[] { new SliceTableEntry(0xAABBCCDD, sliceLength) }));
    }

    [Test]
    public void VolumeFooter_Parse_RejectsTruncatedVolume()
    {
        byte[] volume = BuildVolume(out _);
        byte[] truncated = volume[..^100];

        Assert.That(
            () => VolumeFooter.Parse(truncated.AsSpan(0, 32), truncated, truncated.Length),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("truncated"));
    }

    [Test]
    public void Listing_Parse_ReadsFilesDirectoriesAndLinks()
    {
        var builder = new TibBuilder();
        builder.AddDirectory("E:/src");
        builder.AddFile("E:/src/main.cpp", new byte[700], modifiedMs: 1_616_594_775_000);
        builder.AddHardLink("E:/src/copy.cpp", "E:/src/main.cpp");
        builder.AddDirectoryLink("E:/src/link", "E:/elsewhere/target");

        TibListing listing = TibListing.Parse(builder.Listing());
        TibEntry[] entries = listing.Entries;

        Assert.Multiple(() =>
        {
            Assert.That(entries, Has.Length.EqualTo(4));

            Assert.That(listing.Path(entries[0]).ToString(), Is.EqualTo("E:/src"));
            Assert.That(entries[0].IsDirectory, Is.True);

            Assert.That(listing.Path(entries[1]).ToString(), Is.EqualTo("E:/src/main.cpp"));
            Assert.That(entries[1].IsDirectory, Is.False);
            Assert.That(entries[1].Size, Is.EqualTo(700));
            Assert.That(entries[1].ModifiedUnixMs, Is.EqualTo(1_616_594_775_000));
            Assert.That(entries[1].MetaOffset, Is.EqualTo(builder.Entries[1].MetaOffset));
            Assert.That(entries[1].IsHardLink, Is.False);

            Assert.That(entries[2].IsHardLink, Is.True);
            Assert.That(listing.HardLinkTarget(entries[2]).ToString(), Is.EqualTo("E:/src/main.cpp"));
            Assert.That(entries[2].MetaOffset, Is.EqualTo(entries[1].MetaOffset));

            Assert.That(entries[3].IsLink, Is.True);
            Assert.That(entries[3].IsDirectory, Is.True);
            Assert.That(listing.LinkTarget(entries[3]).ToString(), Is.EqualTo("E:/elsewhere/target"));
        });
    }

    [Test]
    public void Listing_Parse_MarksDroppedEntries()
    {
        var older = new TibBuilder();
        older.AddFile("C:/old.txt", [1]);

        var builder = new TibBuilder(10_000, [older.Entries[0] with { Deleted = true }]);
        builder.AddFile("E:/new.txt", [2]);

        TibListing listing = TibListing.Parse(builder.Listing());

        Assert.That(listing.Entries.Select(e => e.IsDeleted), Is.EqualTo(new[] { true, false }));
    }

    [Test]
    public void Listing_Parse_RejectsTruncatedPayload()
    {
        var builder = new TibBuilder();
        builder.AddFile("E:/a.txt", [1]);
        byte[] listing = builder.Listing();

        Assert.That(() => TibListing.Parse(listing[..^3]), Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public void Listing_Parse_RejectsStringLongerThanPayload()
    {
        var builder = new TibBuilder();
        builder.AddFile("E:/a.txt", [1]);
        byte[] listing = builder.Listing();
        BinaryPrimitives.WriteUInt32LittleEndian(listing.AsSpan(4), 0x7FFFFFFF);

        Assert.That(() => TibListing.Parse(listing), Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public void ChunkIndex_Parse_SplitsHandlesFromStreamHeaders()
    {
        byte[] payload =
        [
            0x01, 0x02, 0x00, 0x10, 0x01, 0x00, 0x00, 0x00,
            .. BitConverter.GetBytes(300_000L),
            .. BitConverter.GetBytes(2),
            .. BitConverter.GetBytes(0L), .. BitConverter.GetBytes(1111L), .. Enumerable.Repeat((byte)0xA1, 16),
            .. BitConverter.GetBytes(262_144L), .. BitConverter.GetBytes(2222L), .. Enumerable.Repeat((byte)0xB2, 16),
            .. BitConverter.GetBytes(1u), .. BitConverter.GetBytes(0u), .. BitConverter.GetBytes(300_000L), .. BitConverter.GetBytes(0),
        ];

        int alternateStreams = ChunkIndex.Parse(payload, out long dataLength, out ReadOnlySpan<byte> handles, out ReadOnlySpan<byte> streams);

        Assert.That(alternateStreams, Is.Zero);
        Assert.That(dataLength, Is.EqualTo(300_000));
        Assert.That(handles.Length, Is.EqualTo(64));
        Assert.That(ChunkIndex.FileOffset(handles, 1), Is.EqualTo(262_144));
        Assert.That(ChunkIndex.RecordOffset(handles, 1), Is.EqualTo(2222));
        Assert.That(ChunkIndex.Md5(handles, 1).ToArray(), Is.All.EqualTo(0xB2));
        Assert.That(streams.Length, Is.EqualTo(20));
    }

    [Test]
    public void ChunkIndex_FileEnd_CapsChunkAtItsSizeWhenZeroChunksAreLeftOut()
    {
        // Two chunks of a 2 MiB file, at 0 and at 1 MiB; everything else is zeros without a chunk.
        byte[] handles =
        [
            .. BitConverter.GetBytes(0L), .. new byte[24],
            .. BitConverter.GetBytes(1_048_576L), .. new byte[24],
        ];

        Assert.That(ChunkIndex.FileEnd(handles, 0, 2_097_152), Is.EqualTo(262_144), "ends after 256 KiB, not at the next chunk");
        Assert.That(ChunkIndex.FileEnd(handles, 1, 2_097_152), Is.EqualTo(1_048_576 + 262_144));
        Assert.That(ChunkIndex.FileEnd(handles, 1, 1_048_576 + 100), Is.EqualTo(1_048_576 + 100), "ends with the file");
    }

    [Test]
    public void ChunkIndex_Parse_SkipsAlternateDataStreamBlocks()
    {
        byte[] name = System.Text.Encoding.Unicode.GetBytes(":Zone.Identifier:$DATA");
        byte[] streamHeader = [.. BitConverter.GetBytes(1u), .. BitConverter.GetBytes(0u), .. BitConverter.GetBytes(2015L), .. BitConverter.GetBytes(0)];

        // Two streams: the unnamed one with one chunk, then a named one with one chunk of its own.
        byte[] payload =
        [
            0x01, 0x02, 0x00, 0x10, 0x02, 0x00, 0x00, 0x00,
            .. BitConverter.GetBytes(2015L), .. BitConverter.GetBytes(1),
            .. BitConverter.GetBytes(0L), .. BitConverter.GetBytes(7777L), .. Enumerable.Repeat((byte)0xA1, 16),
            .. BitConverter.GetBytes((ushort)name.Length), .. name,
            .. BitConverter.GetBytes(50L), .. BitConverter.GetBytes(1),
            .. BitConverter.GetBytes(0L), .. BitConverter.GetBytes(8888L), .. Enumerable.Repeat((byte)0xB2, 16),
            .. streamHeader,
        ];

        int alternateStreams = ChunkIndex.Parse(payload, out long dataLength, out ReadOnlySpan<byte> handles, out ReadOnlySpan<byte> streams);

        Assert.That(alternateStreams, Is.EqualTo(1));
        Assert.That(dataLength, Is.EqualTo(2015), "length of the unnamed stream, not of the named one");
        Assert.That(handles.Length, Is.EqualTo(32));
        Assert.That(ChunkIndex.RecordOffset(handles, 0), Is.EqualTo(7777));
        Assert.That(streams.ToArray(), Is.EqualTo(streamHeader), "stream headers start after the last stream block");
    }

    [Test]
    public void ChunkIndex_Parse_AcceptsIndexOfAFileOfZeros()
    {
        byte[] payload = [0x01, 0x02, 0x07, 0x00, 0x01, 0x00, 0x00, 0x00, .. BitConverter.GetBytes(4096L), .. BitConverter.GetBytes(0)];

        ChunkIndex.Parse(payload, out long dataLength, out ReadOnlySpan<byte> handles, out _);

        Assert.That(dataLength, Is.EqualTo(4096));
        Assert.That(handles.Length, Is.Zero);
    }

    [Test]
    public void ChunkIndex_Parse_RejectsHandleCountBeyondPayload()
    {
        byte[] payload = [0x01, 0x02, 0x00, 0x10, 0x01, 0x00, 0x00, 0x00, .. BitConverter.GetBytes(10L), .. BitConverter.GetBytes(5)];

        Assert.That(
            () => { ChunkIndex.Parse(payload, out _, out _, out _); },
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("truncated"));
    }

    [Test]
    public void StreamHeaders_Scan_SkipsInlineContentButNotFileData()
    {
        // Security stream with 4 inline bytes, the data stream and a named stream (content lives in chunks),
        // then an object id with 2 inline bytes.
        byte[] headers =
        [
            .. BitConverter.GetBytes(3u), .. BitConverter.GetBytes(2u), .. BitConverter.GetBytes(4L), .. BitConverter.GetBytes(0), 9, 9, 9, 9,
            .. BitConverter.GetBytes(1u), .. BitConverter.GetBytes(0u), .. BitConverter.GetBytes(5_000_000L), .. BitConverter.GetBytes(0),
            .. BitConverter.GetBytes(4u), .. BitConverter.GetBytes(0u), .. BitConverter.GetBytes(50L), .. BitConverter.GetBytes(4), (byte)':', 0, (byte)'x', 0,
            .. BitConverter.GetBytes(7u), .. BitConverter.GetBytes(0u), .. BitConverter.GetBytes(2L), .. BitConverter.GetBytes(0), 8, 8,
        ];

        uint mask = StreamHeaders.Scan(headers);

        Assert.That(mask, Is.EqualTo((1u << 3) | (1u << 1) | (1u << 4) | (1u << 7)));
    }
}
