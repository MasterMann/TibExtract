using System.Diagnostics;
using System.Globalization;
using System.Text;
using TibExtract.Extraction;
using TibExtract.Format;
using TibExtract.IO;

namespace TibExtract;

internal static class Program
{
    private const string Usage = """
        tibextract - reader for file-level Acronis True Image .tib backups (Windows, True Image 2015-2021)

        Usage:
          tibextract info    <backup.tib>
          tibextract list    <backup.tib> [--filter <text>] [--exclude <name>]... [--include-deleted]
          tibextract extract <backup.tib> --output <dir> [--filter <text>] [--exclude <name>]...
                             [--include-deleted] [--threads <n>] [--no-verify] [--copy-hardlinks]
                             [--reserve-gb <n>]

        <backup.tib> selects a backup version. For an incremental backup the older .tib files of the
        chain must lie in the same directory; they are found by their header, not by name.

          --filter <text>     only entries whose stored path contains <text> (case-insensitive)
          --exclude <name>    leave out every file or folder of that name, with all below it; compared with
                              each path component, ignoring case, * and ? allowed; repeatable.
                              Example: --exclude node_modules
          --include-deleted   also entries that older versions had and this version dropped
          --output <dir>      target directory; gets one folder per source drive (C, E, ...)
          --threads <n>       worker threads (default: number of logical processors)
          --no-verify         skip the MD5 check of the data chunks
          --copy-hardlinks    write hard-linked files as independent copies
          --reserve-gb <n>    free space to keep on the output drive (default 10)

        Existing files are never replaced. Exit code: 0 success, 1 entries failed, 2 usage or fatal error.
        """;

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        if (args.Length < 2 || args[0] is "-h" or "--help")
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        try
        {
            var options = new Arguments(args.AsSpan(2));

            return args[0] switch
            {
                "info" => Info(args[1]),
                "list" => List(args[1], options),
                "extract" => Extract(args[1], options),
                _ => throw new ArgumentException($"Unknown command '{args[0]}'."),
            };
        }
        catch (ArgumentException e)
        {
            Console.Error.WriteLine(e.Message);
            Console.Error.WriteLine();
            Console.Error.WriteLine(Usage);
            return 2;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Error: {e.Message}");
            return 2;
        }
    }

    private static int Info(string path)
    {
        using TibArchive archive = TibArchive.Open(path);
        (SliceConfig config, TibListing listing) = archive.ReadMetadata();

        Console.WriteLine("Chain:");

        foreach (TibVolume volume in archive.Volumes)
        {
            Console.WriteLine(
                $"  #{volume.Header.Sequence} {volume.Path}  file {volume.FileLength:N0} B, slice {volume.SliceLength:N0} B, " +
                $"archive id {volume.Header.ArchiveId:X16}, slice key {volume.Header.SliceKey:X8}");
        }

        Console.WriteLine("Type:        file-level backup");
        Console.WriteLine($"Product:     {config.Product ?? "unknown"}");
        Console.WriteLine($"Compression: {config.Compression ?? "unknown"}");
        Console.WriteLine($"Encryption:  {config.Encryption ?? "unknown"}");

        long files = 0, directories = 0, links = 0, hardLinks = 0, bytes = 0, deleted = 0, ownBytes = 0;

        foreach (ref readonly TibEntry entry in listing.Entries.AsSpan())
        {
            if (entry.IsDeleted)
            {
                deleted++;
                continue;
            }

            if (entry.IsLink)
                links++;
            else if (entry.IsDirectory)
                directories++;
            else if (entry.IsHardLink)
                hardLinks++;
            else
            {
                files++;
                bytes += entry.Size;

                if (entry.MetaOffset >= archive.SliceStart)
                    ownBytes += entry.Size;
            }
        }

        Console.WriteLine($"Entries:     {listing.Entries.Length - deleted:N0} in this version, {deleted:N0} dropped since older versions");
        Console.WriteLine($"  files:       {files:N0}, {bytes:N0} B ({ownBytes:N0} B stored in this slice)");
        Console.WriteLine($"  directories: {directories:N0}");
        Console.WriteLine($"  hard links:  {hardLinks:N0}");
        Console.WriteLine($"  links:       {links:N0}");
        return 0;
    }

    private static int List(string path, Arguments options)
    {
        using TibArchive archive = TibArchive.Open(path);
        (_, TibListing listing) = archive.ReadMetadata();

        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false), 1 << 16);
        long count = 0, bytes = 0;

        foreach (ref readonly TibEntry entry in listing.Entries.AsSpan())
        {
            if (!options.Selector.Matches(listing, entry))
                continue;

            char kind = entry.IsLink ? 'l' : entry.IsDirectory ? 'd' : entry.IsHardLink ? 'h' : 'f';

            if (entry.IsDeleted)
                kind = char.ToUpperInvariant(kind);
            DateTime modified = DateTime.UnixEpoch.AddMilliseconds(entry.ModifiedUnixMs);

            output.Write(kind);
            output.Write('\t');
            output.Write(entry.Size);
            output.Write('\t');
            output.Write(modified.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            output.Write('\t');
            output.Write(listing.Path(entry));

            if (entry.IsLink || entry.IsHardLink)
            {
                output.Write(" -> ");
                output.Write(entry.IsLink ? listing.LinkTarget(entry) : listing.HardLinkTarget(entry));
            }

            output.WriteLine();
            count++;

            if (kind is 'f' or 'F')
                bytes += entry.Size;
        }

        output.Flush();
        Console.Error.WriteLine($"{count:N0} entries, {bytes:N0} B in files. Columns: kind (upper case: dropped entry), size, last write (UTC), path.");
        return 0;
    }

    private static int Extract(string path, Arguments options)
    {
        if (options.Output is null)
            throw new ArgumentException("extract needs --output <dir>.");

        var watch = Stopwatch.StartNew();

        using TibArchive archive = TibArchive.Open(path);
        (SliceConfig config, TibListing listing) = archive.ReadMetadata();

        if (config.Encryption is not (null or "none"))
        {
            Console.Error.WriteLine($"Error: the backup is encrypted ({config.Encryption}). Encrypted backups are not supported.");
            return 2;
        }

        Console.Error.WriteLine($"Opened {archive.Volumes.Count} volume(s), {listing.Entries.Length:N0} entries, in {watch.Elapsed.TotalSeconds:F1} s.");

        using var cancellation = new CancellationTokenSource();

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };

        var extractor = new Extractor(
            archive,
            listing,
            new ExtractOptions
            {
                OutputDirectory = options.Output,
                Selector = options.Selector,
                Verify = options.Verify,
                CopyHardLinks = options.CopyHardLinks,
                Threads = options.Threads,
                ReserveBytes = options.ReserveBytes,
                Progress = Console.Error,
            },
            cancellation.Token);

        ExtractResult result = extractor.Run();
        double seconds = result.Elapsed.TotalSeconds;
        double mib = result.BytesWritten / 1048576.0;

        foreach (string error in result.Errors)
            Console.Error.WriteLine($"FAILED  {error}");

        foreach (string existing in result.Existing)
            Console.Error.WriteLine($"EXISTS  {existing}");

        Console.WriteLine($"Files written:      {result.Files:N0} ({result.BytesWritten:N0} B)");
        Console.WriteLine($"Directories:        {result.Directories:N0}");
        Console.WriteLine($"Hard links created: {result.HardLinks:N0}");
        Console.WriteLine($"Links recorded:     {result.LinksSkipped:N0}{(result.LinkManifest is null ? "" : $" in {result.LinkManifest}")}");
        Console.WriteLine($"Existing, kept:     {result.SkippedExisting:N0}");

        if (result.ExcludedManifest is not null)
        {
            Console.WriteLine(
                $"Excluded:           {result.ExcludedRoots:N0} folders or files ({result.ExcludedFiles:N0} files, {result.ExcludedBytes:N0} B), listed in {result.ExcludedManifest}");
        }

        Console.WriteLine($"Failed:             {result.Errors.Count:N0}");

        if (result.AlternateStreamFiles > 0)
            Console.WriteLine($"Files whose alternate data streams were left out: {result.AlternateStreamFiles:N0}");

        Console.WriteLine($"Elapsed:            {seconds:F1} s, {mib / seconds:F0} MiB/s written, {result.Files / seconds:F0} files/s");
        Console.WriteLine($"Phases:             {string.Join(", ", result.Phases.Select(p => $"{p.Phase} {p.Elapsed.TotalSeconds:F1} s"))}");

        if (result.Cancelled)
        {
            Console.WriteLine(result.StopReason ?? "Cancelled.");
            return 2;
        }

        return result.Errors.IsEmpty ? 0 : 1;
    }

    private sealed class Arguments
    {
        public Arguments(ReadOnlySpan<string> args)
        {
            string? filter = null;
            bool includeDeleted = false;
            var exclude = new List<string>();

            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--filter":
                        filter = Value(args, ref i);
                        break;
                    case "--exclude":
                        exclude.Add(Value(args, ref i));
                        break;
                    case "--include-deleted":
                        includeDeleted = true;
                        break;
                    case "--output" or "-o":
                        Output = Value(args, ref i);
                        break;
                    case "--threads":
                        Threads = Number(args, ref i, 1, 1024);
                        break;
                    case "--no-verify":
                        Verify = false;
                        break;
                    case "--copy-hardlinks":
                        CopyHardLinks = true;
                        break;
                    case "--reserve-gb":
                        ReserveBytes = (long)Number(args, ref i, 0, 1 << 20) << 30;
                        break;
                    default:
                        throw new ArgumentException($"Unknown option '{args[i]}'.");
                }
            }

            Selector = new EntrySelector { Filter = filter, IncludeDeleted = includeDeleted, Exclude = exclude };
        }

        public EntrySelector Selector { get; }

        public string? Output { get; }

        public int Threads { get; } = Environment.ProcessorCount;

        public bool Verify { get; } = true;

        public bool CopyHardLinks { get; }

        public long ReserveBytes { get; } = 10L << 30;

        private static string Value(ReadOnlySpan<string> args, ref int i) =>
            ++i < args.Length ? args[i] : throw new ArgumentException($"Option '{args[i - 1]}' needs a value.");

        private static int Number(ReadOnlySpan<string> args, ref int i, int min, int max)
        {
            string name = args[i];

            return int.TryParse(Value(args, ref i), NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value >= min && value <= max
                ? value
                : throw new ArgumentException($"Option '{name}' needs a number from {min} to {max}.");
        }
    }
}
