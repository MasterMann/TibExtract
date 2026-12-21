using TibExtract.Extraction;
using TibExtract.Format;
using TibExtract.IO;

namespace TibExtract.Tests;

[TestFixture]
public class ExtractionTests
{
    private const ulong ArchiveId = 0x0102030405060708;

    private string _directory = null!;

    [SetUp]
    public void CreateDirectory()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"tibextract-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void DeleteDirectory()
    {
        foreach (string file in Directory.EnumerateFiles(_directory, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);

        Directory.Delete(_directory, recursive: true);
    }

    // Test volumes do not use the .tib extension: Acronis Active Protection, where installed, forbids
    // changing or deleting .tib files, which would leave every test file behind.
    private string Output => Path.Combine(_directory, "out");

    private string WriteVolume(string name, TibBuilder builder, uint sliceKey, uint sequence, (uint Key, long Length)[] older, out long sliceLength)
    {
        string path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, builder.Build(ArchiveId, sliceKey, sequence, older, out sliceLength));
        return path;
    }

    private ExtractResult Extract(string volume, EntrySelector? selector = null, bool copyHardLinks = false)
    {
        using TibArchive archive = TibArchive.Open(volume);
        (_, TibListing listing) = archive.ReadMetadata();

        var options = new ExtractOptions
        {
            OutputDirectory = Output,
            Selector = selector ?? new EntrySelector(),
            CopyHardLinks = copyHardLinks,
            ReserveBytes = 0,
        };

        return new Extractor(archive, listing, options).Run();
    }

    private static byte[] Pattern(int length, int seed)
    {
        byte[] data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    [Test]
    public void Extract_RestoresContentTimesAndAttributes()
    {
        const long modified = 1_520_171_020_000;   // 2018-03-04 13:43:40 UTC
        const long created = 1_615_798_850_123;    // 2021-03-15 09:00:50.123 UTC

        // Three chunks. The second ends in zeros that the writer trims, the third is all zeros.
        byte[] large = Pattern(3 * TibBuilder.ChunkSize, 1);
        large.AsSpan((2 * TibBuilder.ChunkSize) - 5000).Clear();

        var builder = new TibBuilder();
        builder.AddDirectory("C:/data", modified, created);
        builder.AddFile("C:/data/large.bin", large, modified, created);
        builder.AddFile("C:/data/small.txt", "hello"u8.ToArray(), modified, created, attributes: 0x23);
        builder.AddFile("C:/data/empty", [], modified, created);
        string volume = WriteVolume("a_full_b1_s1_v1.tibtest", builder, 0x11, 1, [], out _);

        ExtractResult result = Extract(volume);

        string data = Path.Combine(Output, "C", "data");
        var small = new FileInfo(Path.Combine(data, "small.txt"));

        Assert.Multiple(() =>
        {
            Assert.That(result.Errors, Is.Empty);
            Assert.That(result.Files, Is.EqualTo(3));
            Assert.That(result.BytesWritten, Is.EqualTo(large.Length + 5));
            Assert.That(File.ReadAllBytes(Path.Combine(data, "large.bin")), Is.EqualTo(large));
            Assert.That(File.ReadAllBytes(small.FullName), Is.EqualTo("hello"u8.ToArray()));
            Assert.That(new FileInfo(Path.Combine(data, "empty")).Length, Is.Zero);
            Assert.That(small.LastWriteTimeUtc, Is.EqualTo(DateTime.UnixEpoch.AddMilliseconds(modified)));
            Assert.That(Directory.GetLastWriteTimeUtc(data), Is.EqualTo(DateTime.UnixEpoch.AddMilliseconds(modified)));
        });

        if (OperatingSystem.IsWindows())
        {
            Assert.Multiple(() =>
            {
                Assert.That(small.CreationTimeUtc, Is.EqualTo(DateTime.UnixEpoch.AddMilliseconds(created)));
                Assert.That(small.Attributes, Is.EqualTo(FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.Archive));
            });
        }
    }

    [Test]
    public void Extract_FileWithZeroRanges_FillsThemWithZeros()
    {
        // Chunks 1, 2 and 4 hold only zeros, so the index has handles for chunks 0 and 3 alone.
        byte[] gaps = new byte[(4 * TibBuilder.ChunkSize) + 9000];
        Pattern(TibBuilder.ChunkSize, 6).CopyTo(gaps, 0);
        Pattern(TibBuilder.ChunkSize, 7).CopyTo(gaps, 3 * TibBuilder.ChunkSize);

        var builder = new TibBuilder();
        builder.AddFile("C:/gaps.bin", gaps);
        builder.AddFile("C:/zeros.bin", new byte[4096]);
        string volume = WriteVolume("a_full_b1_s1_v1.tibtest", builder, 0x11, 1, [], out _);

        ExtractResult result = Extract(volume);

        Assert.Multiple(() =>
        {
            Assert.That(result.Errors, Is.Empty);
            Assert.That(File.ReadAllBytes(Path.Combine(Output, "C", "gaps.bin")), Is.EqualTo(gaps));
            Assert.That(File.ReadAllBytes(Path.Combine(Output, "C", "zeros.bin")), Is.EqualTo(new byte[4096]));
        });
    }

    [Test]
    public void Extract_FileOfSeveralBatches_MatchesAndLeavesNoTemporaryFile()
    {
        // 37 chunks: two full batches of 16 inflated in parallel, then a short one with a partial last chunk.
        byte[] content = Pattern((36 * TibBuilder.ChunkSize) + 777, 2);

        var builder = new TibBuilder();
        builder.AddFile("C:/big.bin", content);
        string volume = WriteVolume("a_full_b1_s1_v1.tibtest", builder, 0x11, 1, [], out _);

        ExtractResult result = Extract(volume);

        Assert.Multiple(() =>
        {
            Assert.That(result.Errors, Is.Empty);
            Assert.That(File.ReadAllBytes(Path.Combine(Output, "C", "big.bin")), Is.EqualTo(content));
            Assert.That(Directory.GetFiles(Path.Combine(Output, "C")), Has.Length.EqualTo(1));
        });
    }

    [Test]
    public void Extract_Incremental_ReadsOlderSliceAndSkipsDroppedEntries()
    {
        byte[] kept = Pattern(1000, 3);
        byte[] added = Pattern(2000, 4);

        var full = new TibBuilder();
        full.AddFile("C:/kept.bin", kept);
        full.AddFile("C:/dropped.bin", Pattern(500, 5));
        WriteVolume("a_full_b1_s1_v1.tibtest", full, 0x11, 1, [], out long fullLength);

        var incremental = new TibBuilder(fullLength, [full.Entries[0], full.Entries[1] with { Deleted = true }]);
        incremental.AddFile("E:/added.bin", added);
        string volume = WriteVolume("a_inc_b1_s2_v1.tibtest", incremental, 0x22, 2, [(0x11, fullLength)], out _);

        ExtractResult result = Extract(volume);

        Assert.Multiple(() =>
        {
            Assert.That(result.Errors, Is.Empty);
            Assert.That(File.ReadAllBytes(Path.Combine(Output, "C", "kept.bin")), Is.EqualTo(kept), "data stored in the full slice");
            Assert.That(File.ReadAllBytes(Path.Combine(Output, "E", "added.bin")), Is.EqualTo(added), "data stored in the incremental slice");
            Assert.That(File.Exists(Path.Combine(Output, "C", "dropped.bin")), Is.False);
        });
    }

    [Test]
    public void Extract_IncludeDeleted_RestoresDroppedEntry()
    {
        byte[] dropped = Pattern(500, 5);

        var full = new TibBuilder();
        full.AddFile("C:/dropped.bin", dropped);
        WriteVolume("a_full_b1_s1_v1.tibtest", full, 0x11, 1, [], out long fullLength);

        var incremental = new TibBuilder(fullLength, [full.Entries[0] with { Deleted = true }]);
        incremental.AddFile("E:/added.bin", [1]);
        string volume = WriteVolume("a_inc_b1_s2_v1.tibtest", incremental, 0x22, 2, [(0x11, fullLength)], out _);

        Extract(volume, new EntrySelector { IncludeDeleted = true });

        Assert.That(File.ReadAllBytes(Path.Combine(Output, "C", "dropped.bin")), Is.EqualTo(dropped));
    }

    [Test]
    public void Open_Incremental_WithoutOlderSlice_Fails()
    {
        var full = new TibBuilder();
        full.AddFile("C:/a.bin", [1]);
        full.Build(ArchiveId, 0x11, 1, [], out long fullLength);

        var incremental = new TibBuilder(fullLength, full.Entries);
        string volume = WriteVolume("a_inc_b1_s2_v1.tibtest", incremental, 0x22, 2, [(0x11, fullLength)], out _);

        Assert.That(() => TibArchive.Open(volume), Throws.TypeOf<FileNotFoundException>().With.Message.Contains("00000011"));
    }

    [Test]
    public void ReadMetadata_ReturnsEncryptionCompressionAndProduct()
    {
        var builder = new TibBuilder { Encryption = "aes256" };
        builder.AddFile("C:/a.txt", [1]);
        string volume = WriteVolume("a_full_b1_s1_v1.tibtest", builder, 0x11, 1, [], out _);

        using TibArchive archive = TibArchive.Open(volume);
        (SliceConfig config, _) = archive.ReadMetadata();

        Assert.Multiple(() =>
        {
            Assert.That(config.Encryption, Is.EqualTo("aes256"));
            Assert.That(config.Compression, Is.EqualTo("normal"));
            Assert.That(config.Product, Is.EqualTo("Test Image 1.2 build 3"));
        });
    }

    [Test]
    public void Open_SectorLevelBackup_IsRejected()
    {
        var builder = new TibBuilder { TrailerMagic = 0x94E18A2B };
        builder.AddFile("C:/a.bin", [1]);
        string volume = WriteVolume("disk_full_b1_s1_v1.tibtest", builder, 0x11, 1, [], out _);

        Assert.That(() => TibArchive.Open(volume), Throws.TypeOf<NotSupportedException>().With.Message.Contains("disk-level"));
    }

    [Test]
    public void Extract_KeepsExistingFile()
    {
        var builder = new TibBuilder();
        builder.AddFile("C:/a.txt", "from backup"u8.ToArray());
        builder.AddFile("C:/b.txt", "second"u8.ToArray());
        string volume = WriteVolume("a_full_b1_s1_v1.tibtest", builder, 0x11, 1, [], out _);

        Directory.CreateDirectory(Path.Combine(Output, "C"));
        File.WriteAllText(Path.Combine(Output, "C", "a.txt"), "mine");

        ExtractResult result = Extract(volume);

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(Path.Combine(Output, "C", "a.txt")), Is.EqualTo("mine"));
            Assert.That(File.ReadAllText(Path.Combine(Output, "C", "b.txt")), Is.EqualTo("second"));
            Assert.That(result.SkippedExisting, Is.EqualTo(1));
            Assert.That(result.Existing, Is.EqualTo(new[] { "C:/a.txt" }));
            Assert.That(result.Files, Is.EqualTo(1));
        });
    }

    [Test]
    public void Extract_ChunkWithWrongMd5_FailsThatFileOnly()
    {
        var builder = new TibBuilder();
        builder.AddFile("C:/good.txt", "good"u8.ToArray());
        builder.WrongMd5 = true;
        builder.AddFile("C:/bad.txt", "bad"u8.ToArray());
        string volume = WriteVolume("a_full_b1_s1_v1.tibtest", builder, 0x11, 1, [], out _);

        ExtractResult result = Extract(volume);

        Assert.Multiple(() =>
        {
            Assert.That(result.Errors, Has.Count.EqualTo(1));
            Assert.That(result.Errors.Single(), Does.StartWith("C:/bad.txt").And.Contain("MD5"));
            Assert.That(File.Exists(Path.Combine(Output, "C", "bad.txt")), Is.False, "a file that fails verification is removed");
            Assert.That(File.ReadAllText(Path.Combine(Output, "C", "good.txt")), Is.EqualTo("good"));
        });
    }

    [Test]
    public void Extract_DamagedRecordChecksum_FailsThatFileOnly()
    {
        var builder = new TibBuilder();
        builder.AddFile("C:/good.txt", "good"u8.ToArray());
        builder.AddFile("C:/bad.txt", "bad"u8.ToArray());
        byte[] bytes = builder.Build(ArchiveId, 0x11, 1, [], out _);

        // Flip a bit in the CRC-32 that follows the attributes record of the second file.
        int entryStart = 32 + (int)builder.Entries[1].MetaOffset;
        int attributes = entryStart + TibBuilder.RawRecord(102, new byte[5]).Length;
        int crc = attributes + TibBuilder.RawRecord(1, BitConverter.GetBytes(0x20u)).Length - 4;
        bytes[crc] ^= 0x01;

        string volume = Path.Combine(_directory, "a_full_b1_s1_v1.tibtest");
        File.WriteAllBytes(volume, bytes);

        ExtractResult result = Extract(volume);

        Assert.Multiple(() =>
        {
            Assert.That(result.Errors.Single(), Does.StartWith("C:/bad.txt").And.Contain("CRC-32"));
            Assert.That(File.Exists(Path.Combine(Output, "C", "bad.txt")), Is.False);
            Assert.That(File.Exists(Path.Combine(Output, "C", "good.txt")), Is.True);
        });
    }

    [Test]
    public void Extract_HardLink_SharesContentWithFirstName()
    {
        var builder = new TibBuilder();
        builder.AddFile("C:/first.txt", "shared"u8.ToArray());
        builder.AddHardLink("C:/second.txt", "C:/first.txt");
        string volume = WriteVolume("a_full_b1_s1_v1.tibtest", builder, 0x11, 1, [], out _);

        ExtractResult result = Extract(volume);
        string first = Path.Combine(Output, "C", "first.txt");
        string second = Path.Combine(Output, "C", "second.txt");

        Assert.That(result.HardLinks, Is.EqualTo(1));
        Assert.That(result.Files, Is.EqualTo(1));

        // Writing through one name must show under the other: that distinguishes a link from a copy.
        File.AppendAllText(first, "!");
        Assert.That(File.ReadAllText(second), Is.EqualTo("shared!"));
    }

    [Test]
    public void Extract_CopyHardLinks_WritesIndependentFiles()
    {
        var builder = new TibBuilder();
        builder.AddFile("C:/first.txt", "shared"u8.ToArray());
        builder.AddHardLink("C:/second.txt", "C:/first.txt");
        string volume = WriteVolume("a_full_b1_s1_v1.tibtest", builder, 0x11, 1, [], out _);

        ExtractResult result = Extract(volume, copyHardLinks: true);
        File.AppendAllText(Path.Combine(Output, "C", "first.txt"), "!");

        Assert.That(result.Files, Is.EqualTo(2));
        Assert.That(File.ReadAllText(Path.Combine(Output, "C", "second.txt")), Is.EqualTo("shared"));
    }

    [Test]
    public void Extract_HardLinkWhoseFirstNameIsFilteredOut_IsWrittenAsFile()
    {
        var builder = new TibBuilder();
        builder.AddFile("C:/a/first.txt", "shared"u8.ToArray());
        builder.AddHardLink("C:/b/second.txt", "C:/a/first.txt");
        string volume = WriteVolume("a_full_b1_s1_v1.tibtest", builder, 0x11, 1, [], out _);

        ExtractResult result = Extract(volume, new EntrySelector { Filter = @"C:\b\" });

        Assert.Multiple(() =>
        {
            Assert.That(result.Errors, Is.Empty);
            Assert.That(File.ReadAllText(Path.Combine(Output, "C", "b", "second.txt")), Is.EqualTo("shared"));
            Assert.That(Directory.Exists(Path.Combine(Output, "C", "a")), Is.False);
        });
    }

    [Test]
    public void Extract_Exclude_SkipsFoldersOfThatNameAtAnyDepthAndListsThem()
    {
        var builder = new TibBuilder();
        builder.AddDirectory("E:/app");
        builder.AddDirectory("E:/app/node_modules");
        builder.AddDirectory("E:/app/node_modules/pkg");
        builder.AddFile("E:/app/node_modules/pkg/index.js", new byte[100]);
        builder.AddFile("E:/app/node_modules/pkg/readme.md", new byte[20]);
        builder.AddFile("E:/app/main.ts", "kept"u8.ToArray());
        builder.AddDirectory("E:/app/sub");
        builder.AddDirectory("E:/app/sub/Node_Modules");
        builder.AddFile("E:/app/sub/Node_Modules/x.js", new byte[7]);
        builder.AddDirectory("E:/app/node_modules_extra");
        builder.AddFile("E:/app/node_modules_extra/y.js", "kept too"u8.ToArray());
        string volume = WriteVolume("a_full_b1_s1_v1.tibtest", builder, 0x11, 1, [], out _);

        ExtractResult result = Extract(volume, new EntrySelector { Exclude = ["node_modules"] });
        string app = Path.Combine(Output, "E", "app");

        Assert.Multiple(() =>
        {
            Assert.That(result.Errors, Is.Empty);
            Assert.That(Directory.Exists(Path.Combine(app, "node_modules")), Is.False);
            Assert.That(Directory.Exists(Path.Combine(app, "sub", "Node_Modules")), Is.False, "the name matches without regard to case");
            Assert.That(File.ReadAllText(Path.Combine(app, "main.ts")), Is.EqualTo("kept"));
            Assert.That(File.ReadAllText(Path.Combine(app, "node_modules_extra", "y.js")), Is.EqualTo("kept too"), "a longer name is another folder");
            Assert.That(result.Files, Is.EqualTo(2));
            Assert.That(result.ExcludedRoots, Is.EqualTo(2));
            Assert.That(result.ExcludedFiles, Is.EqualTo(3));
            Assert.That(result.ExcludedBytes, Is.EqualTo(127));
            Assert.That(File.ReadAllLines(result.ExcludedManifest!).Skip(1), Is.EqualTo(new[]
            {
                "E:/app/node_modules\t2\t120",
                "E:/app/sub/Node_Modules\t1\t7",
            }));
        });
    }

    [Test]
    public void Extract_HardLinkWhoseFirstNameIsExcluded_IsWrittenAsFile()
    {
        var builder = new TibBuilder();
        builder.AddFile("E:/node_modules/.store/lib.js", "shared"u8.ToArray());
        builder.AddHardLink("E:/src/lib.js", "E:/node_modules/.store/lib.js");
        string volume = WriteVolume("a_full_b1_s1_v1.tibtest", builder, 0x11, 1, [], out _);

        ExtractResult result = Extract(volume, new EntrySelector { Exclude = ["node_modules"] });

        Assert.Multiple(() =>
        {
            Assert.That(result.Errors, Is.Empty);
            Assert.That(File.ReadAllText(Path.Combine(Output, "E", "src", "lib.js")), Is.EqualTo("shared"));
            Assert.That(Directory.Exists(Path.Combine(Output, "E", "node_modules")), Is.False);
        });
    }

    [Test]
    public void Extract_RunTwice_ReusesTheListingFilesOfTheFirstRun()
    {
        var builder = new TibBuilder();
        builder.AddDirectory("E:/app");
        builder.AddDirectoryLink("E:/app/link", "E:/store/pkg");
        builder.AddFile("E:/app/obj/a.o", new byte[5]);
        string volume = WriteVolume("a_full_b1_s1_v1.tibtest", builder, 0x11, 1, [], out _);
        var selector = new EntrySelector { Exclude = ["obj"] };

        Extract(volume, selector);
        ExtractResult second = Extract(volume, selector);

        Assert.That(Directory.GetFiles(Output, "_tibextract-*").Select(Path.GetFileName), Is.EquivalentTo(new[] { "_tibextract-links.tsv", "_tibextract-excluded.tsv" }));
        Assert.That(second.ExcludedManifest, Does.EndWith("_tibextract-excluded.tsv"));
    }

    [Test]
    public void Extract_DirectoryLink_IsRecordedNotCreated()
    {
        var builder = new TibBuilder();
        builder.AddDirectory("E:/app");
        builder.AddDirectoryLink("E:/app/link", "E:/store/pkg");
        string volume = WriteVolume("a_full_b1_s1_v1.tibtest", builder, 0x11, 1, [], out _);

        ExtractResult result = Extract(volume);

        Assert.Multiple(() =>
        {
            Assert.That(result.LinksSkipped, Is.EqualTo(1));
            Assert.That(Directory.Exists(Path.Combine(Output, "E", "app", "link")), Is.False);
            Assert.That(File.ReadAllLines(result.LinkManifest!), Is.EqualTo(new[] { "E:/app/link\tE:/store/pkg" }));
        });
    }

    [Test]
    public void Extract_WithoutSpaceForReserve_RefusesBeforeWriting()
    {
        var builder = new TibBuilder();
        builder.AddFile("C:/a.txt", [1]);
        string volume = WriteVolume("a_full_b1_s1_v1.tibtest", builder, 0x11, 1, [], out _);

        using TibArchive archive = TibArchive.Open(volume);
        (_, TibListing listing) = archive.ReadMetadata();
        var options = new ExtractOptions { OutputDirectory = Output, ReserveBytes = long.MaxValue / 2 };

        Assert.That(() => new Extractor(archive, listing, options).Run(), Throws.TypeOf<IOException>().With.Message.Contains("space"));
        Assert.That(Directory.Exists(Path.Combine(Output, "C")), Is.False);
    }

    [TestCase("C:/../escape.txt")]
    [TestCase("C:/a/./b.txt")]
    public void PathMapper_Map_RejectsRelativeComponents(string stored)
    {
        var mapper = new PathMapper(Output);
        char[] buffer = new char[8];

        Assert.That(() => mapper.Map(stored, ref buffer), Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public void PathMapper_Map_TurnsDriveIntoFolder()
    {
        var mapper = new PathMapper(Output);
        char[] buffer = new char[8];

        string mapped = mapper.Map("E:/Projects/App/a b.txt", ref buffer);

        Assert.That(mapped, Does.EndWith(Path.Combine("out", "E", "Projects", "App", "a b.txt")));
    }
}
