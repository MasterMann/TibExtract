using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using TibExtract.Format;
using TibExtract.IO;

namespace TibExtract.Extraction;

/// <summary>Settings of one extraction run.</summary>
public sealed class ExtractOptions
{
    /// <summary>Directory that receives one folder per source drive.</summary>
    public required string OutputDirectory { get; init; }

    /// <summary>Entries to extract; see <see cref="EntrySelector"/>.</summary>
    public EntrySelector Selector { get; init; } = new();

    /// <summary>Compare every chunk with the MD5 in its index.</summary>
    public bool Verify { get; init; } = true;

    /// <summary>Write hard link entries as independent files instead of linking them to their first name.</summary>
    public bool CopyHardLinks { get; init; }

    /// <summary>Number of worker threads.</summary>
    public int Threads { get; init; } = Environment.ProcessorCount;

    /// <summary>Free space the output drive must keep. The run refuses to start, or stops, when it would go below.</summary>
    public long ReserveBytes { get; init; } = 10L << 30;

    /// <summary>Receives a progress line every two seconds; null for no progress output.</summary>
    public TextWriter? Progress { get; init; }
}

/// <summary>Outcome of an extraction run.</summary>
public sealed class ExtractResult
{
    public long Files;
    public long Directories;
    public long HardLinks;
    public long LinksSkipped;
    public long SkippedExisting;
    public long BytesWritten;
    public long AlternateStreamFiles;
    public bool Cancelled;
    public string? StopReason;
    public TimeSpan Elapsed;
    public string? LinkManifest;

    /// <summary>Number of files and folders left out by an exclude pattern, counting each only at its top.</summary>
    public long ExcludedRoots;

    /// <summary>Files below the excluded roots, hard links included.</summary>
    public long ExcludedFiles;

    /// <summary>Bytes of the files below the excluded roots; a hard-linked file counts once.</summary>
    public long ExcludedBytes;

    public string? ExcludedManifest;

    /// <summary>Duration of each phase, in run order.</summary>
    public List<(string Phase, TimeSpan Elapsed)> Phases { get; } = [];

    /// <summary>One message per entry that could not be extracted.</summary>
    public ConcurrentQueue<string> Errors { get; } = new();

    /// <summary>Stored paths of files that were left alone because the output file already existed.</summary>
    public ConcurrentQueue<string> Existing { get; } = new();
}

/// <summary>Chooses the entries of a listing that a command works on.</summary>
public sealed class EntrySelector
{
    private readonly string? _filter;

    /// <summary>Case-insensitive text that the stored path must contain. Backslashes match the stored forward slashes.</summary>
    public string? Filter
    {
        get => _filter;
        init => _filter = value?.Replace('\\', '/');
    }

    /// <summary>Also select entries that older backup versions had and the selected version dropped.</summary>
    public bool IncludeDeleted { get; init; }

    /// <summary>
    /// Names of files and folders to leave out, with everything below them. A pattern is compared with each
    /// component of the stored path, ignoring case; <c>*</c> and <c>?</c> are wildcards. Example: <c>node_modules</c>.
    /// </summary>
    public IReadOnlyList<string> Exclude { get; init; } = [];

    /// <summary>True when the entry passes the filter and is not excluded.</summary>
    public bool Matches(TibListing listing, in TibEntry entry) =>
        IsCandidate(listing, entry) && ExcludedRootLength(listing.Path(entry)) < 0;

    /// <summary>True when the entry passes the filter, whether or not an exclude pattern removes it afterwards.</summary>
    public bool IsCandidate(TibListing listing, in TibEntry entry)
    {
        if (entry.IsDeleted && !IncludeDeleted)
            return false;

        return _filter is null || listing.Path(entry).Contains(_filter, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Finds the first path component that an exclude pattern matches.
    /// </summary>
    /// <returns>Length of the path up to and including that component, or -1 when no pattern matches.</returns>
    public int ExcludedRootLength(ReadOnlySpan<char> path)
    {
        if (Exclude.Count == 0)
            return -1;

        foreach (Range range in path.Split('/'))
        {
            ReadOnlySpan<char> component = path[range];

            foreach (string pattern in Exclude)
            {
                if (FileSystemName.MatchesSimpleExpression(pattern, component, ignoreCase: true))
                    return range.End.GetOffset(path.Length);
            }
        }

        return -1;
    }
}

/// <summary>
/// Writes the selected entries of a listing to disk. Files are spread over worker threads; the chunks of a large
/// file are inflated in parallel and written in order, one batch per write call.
/// </summary>
public sealed class Extractor
{
    private const int BatchChunks = 16;
    private const int BatchBytes = BatchChunks * TibConstants.ChunkSize;
    private const int ParallelBatchThreshold = 4;
    private const string PartialSuffix = ".tibextract-partial";

    private readonly TibArchive _archive;
    private readonly TibListing _listing;
    private readonly ExtractOptions _options;
    private readonly PathMapper _mapper;
    private readonly ExtractResult _result = new();
    private readonly ConcurrentBag<Worker> _workers = [];
    private readonly CancellationTokenSource _stop;
    private readonly ParallelOptions _parallel;

    private long _plannedBytes;
    private long _plannedFiles;
    private string _phase = "preparation";
    private TimeSpan _phaseStart;

    public Extractor(TibArchive archive, TibListing listing, ExtractOptions options, CancellationToken cancellation = default)
    {
        _archive = archive;
        _listing = listing;
        _options = options;
        _mapper = new PathMapper(options.OutputDirectory);
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        _parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.Threads), CancellationToken = _stop.Token };
    }

    /// <summary>Extracts the selection. Existing files are never replaced; they are reported in <see cref="ExtractResult.Existing"/>.</summary>
    /// <exception cref="IOException">The output drive lacks the space for the selection plus the reserve.</exception>
    public ExtractResult Run()
    {
        var watch = Stopwatch.StartNew();
        TibEntry[] entries = _listing.Entries;
        bool[] selected = new bool[entries.Length];

        var excluded = new Dictionary<string, (long Files, long Bytes)>();
        var excludedLookup = excluded.GetAlternateLookup<ReadOnlySpan<char>>();

        for (int i = 0; i < entries.Length; i++)
        {
            ref readonly TibEntry entry = ref entries[i];

            if (!_options.Selector.IsCandidate(_listing, entry))
                continue;

            ReadOnlySpan<char> path = _listing.Path(entry);
            int excludedRoot = _options.Selector.ExcludedRootLength(path);

            if (excludedRoot >= 0)
            {
                // Sum what is skipped per topmost excluded folder, for the listing written at the end.
                bool isFile = !entry.IsDirectory && !entry.IsLink;
                excludedLookup.TryGetValue(path[..excludedRoot], out (long Files, long Bytes) sum);
                excludedLookup[path[..excludedRoot]] = (sum.Files + (isFile ? 1 : 0), sum.Bytes + (isFile && !entry.IsHardLink ? entry.Size : 0));
                continue;
            }

            selected[i] = true;

            if (!entry.IsDirectory && !entry.IsLink && (!entry.IsHardLink || _options.CopyHardLinks))
            {
                _plannedBytes += entry.Size;
                _plannedFiles++;
            }
        }

        Directory.CreateDirectory(_mapper.DisplayRoot);
        EnsureFreeSpace();

        using var timer = new Timer(_ => ReportProgress(watch), null, 2000, 2000);

        try
        {
            StartPhase("directories", watch);
            var links = new List<int>();

            for (int i = 0; i < entries.Length; i++)
            {
                if (selected[i] && entries[i].IsLink)
                    links.Add(i);
            }

            _result.LinksSkipped = links.Count;

            RunParallel(entries.Length, (worker, i) =>
            {
                ref readonly TibEntry entry = ref entries[i];

                if (selected[i] && entry.IsDirectory && !entry.IsLink)
                    CreateDirectory(worker, entry);
            });

            StartPhase("files", watch);
            RunParallel(entries.Length, (worker, i) =>
            {
                ref readonly TibEntry entry = ref entries[i];

                if (selected[i] && !entry.IsDirectory && !entry.IsLink && (!entry.IsHardLink || _options.CopyHardLinks))
                    ExtractFile(worker, entry);
            });

            if (!_options.CopyHardLinks)
            {
                StartPhase("hard links", watch);
                RunParallel(entries.Length, (worker, i) =>
                {
                    ref readonly TibEntry entry = ref entries[i];

                    if (selected[i] && !entry.IsDirectory && !entry.IsLink && entry.IsHardLink)
                        CreateHardLink(worker, entry);
                });
            }

            StartPhase("directory times", watch);
            RunParallel(entries.Length, (worker, i) =>
            {
                ref readonly TibEntry entry = ref entries[i];

                if (selected[i] && entry.IsDirectory && !entry.IsLink)
                    ApplyDirectoryMetadata(worker, entry);
            });

            _result.LinkManifest = WriteLinkManifest(entries, links);
            _result.ExcludedManifest = WriteExcludedManifest(excluded);
        }
        catch (OperationCanceledException)
        {
            _result.Cancelled = true;
        }
        finally
        {
            foreach (Worker worker in _workers)
                worker.Inflater.Dispose();
        }

        StartPhase("done", watch);
        _result.Elapsed = watch.Elapsed;
        return _result;
    }

    private void StartPhase(string phase, Stopwatch watch)
    {
        if (_result.Phases.Count > 0 || phase != "directories")
            _result.Phases.Add((_phase, watch.Elapsed - _phaseStart));

        _phase = phase;
        _phaseStart = watch.Elapsed;
    }

    private void EnsureFreeSpace()
    {
        long free = FreeSpace();

        if (free >= 0 && free - _plannedBytes < _options.ReserveBytes)
        {
            throw new IOException(
                $"Not enough space on the output drive: {free >> 20} MiB free, {_plannedBytes >> 20} MiB to write, {_options.ReserveBytes >> 20} MiB reserve.");
        }
    }

    /// <summary>Free bytes on the output drive, or -1 when the drive cannot be queried (for example a network share).</summary>
    private long FreeSpace()
    {
        try
        {
            return new DriveInfo(Path.GetPathRoot(_mapper.DisplayRoot)!).AvailableFreeSpace;
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return -1;
        }
    }

    private void ReportProgress(Stopwatch watch)
    {
        long free = FreeSpace();

        if (free >= 0 && free < _options.ReserveBytes && !_stop.IsCancellationRequested)
        {
            _result.StopReason = $"Stopped: free space on the output drive fell below the reserve of {_options.ReserveBytes >> 20} MiB.";
            _stop.Cancel();
        }

        long bytes = Interlocked.Read(ref _result.BytesWritten);
        double seconds = watch.Elapsed.TotalSeconds;

        _options.Progress?.WriteLine(
            $"[{watch.Elapsed:hh\\:mm\\:ss}] {_phase}: {Interlocked.Read(ref _result.Files)}/{_plannedFiles} files, " +
            $"{bytes / 1048576.0:F0}/{_plannedBytes / 1048576.0:F0} MiB, {bytes / 1048576.0 / seconds:F0} MiB/s, " +
            $"{_result.Errors.Count} errors");
    }

    /// <summary>Creates one selected directory. Missing parents are created with it, so workers need no order.</summary>
    private void CreateDirectory(Worker worker, in TibEntry entry)
    {
        try
        {
            Directory.CreateDirectory(_mapper.Map(_listing.Path(entry), ref worker.PathBuffer));
            Interlocked.Increment(ref _result.Directories);
        }
        catch (Exception e) when (IsEntryFailure(e))
        {
            ReportFailure(entry, e);
        }
    }

    private void RunParallel(int count, Action<Worker, int> body)
    {
        Parallel.For(
            0,
            count,
            _parallel,
            RentWorker,
            (i, _, worker) =>
            {
                body(worker, i);
                return worker;
            },
            _workers.Add);
    }

    /// <summary>
    /// Workers are pooled because Parallel.For retires and restarts its tasks while a loop runs; a fresh worker
    /// per task would allocate its buffers again each time.
    /// </summary>
    private Worker RentWorker() => _workers.TryTake(out Worker? worker) ? worker : new Worker();

    private static bool IsEntryFailure(Exception e) =>
        e is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or AggregateException;

    /// <summary>Records the failure of one entry so the run continues with the next. A cancellation is passed on.</summary>
    private void ReportFailure(in TibEntry entry, Exception e)
    {
        Exception cause = e is AggregateException aggregate ? aggregate.Flatten().InnerExceptions[0] : e;

        if (cause is OperationCanceledException)
            throw cause;

        _result.Errors.Enqueue($"{_listing.Path(entry)}: {cause.Message}");
    }

    private void ExtractFile(Worker worker, in TibEntry entry)
    {
        string? writePath = null;
        bool complete = false;

        try
        {
            string path = _mapper.Map(_listing.Path(entry), ref worker.PathBuffer);
            EntryMetadata metadata = worker.Inflater.ReadEntry(_archive, entry.MetaOffset, ref worker.Handles);
            ValidateLayout(metadata, worker.Handles);

            // A file that needs several write calls gets a temporary name, so an interrupted run never leaves
            // a truncated file under the final name.
            bool large = metadata.DataLength > BatchBytes;

            if (large && File.Exists(path))
            {
                MarkExisting(entry);
                return;
            }

            string target = large ? path + PartialSuffix : path;
            SafeFileHandle handle;

            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    handle = File.OpenHandle(
                        target,
                        large ? FileMode.Create : FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None,
                        FileOptions.None,
                        metadata.DataLength);

                    break;
                }
                catch (DirectoryNotFoundException) when (attempt == 0)
                {
                    // A filter can select a file without its directory.
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                }
                catch (IOException) when (!large && File.Exists(path))
                {
                    MarkExisting(entry);
                    return;
                }
            }

            writePath = target;

            using (handle)
            {
                WriteData(worker, metadata, handle);
                FileSystemNative.SetFileMetadata(handle, metadata.Attributes, metadata.ModifiedUnixMs, metadata.CreatedUnixMs);
            }

            if (large)
                File.Move(writePath, path, overwrite: false);

            complete = true;
            Interlocked.Increment(ref _result.Files);

            if (StreamHeaders.Has(metadata.Streams, BackupStreamId.AlternateData))
                Interlocked.Increment(ref _result.AlternateStreamFiles);
        }
        catch (Exception e) when (IsEntryFailure(e))
        {
            ReportFailure(entry, e);
        }
        finally
        {
            if (!complete && writePath is not null)
                DeleteIncomplete(writePath);
        }
    }

    private void MarkExisting(in TibEntry entry)
    {
        Interlocked.Increment(ref _result.SkippedExisting);
        _result.Existing.Enqueue(_listing.Path(entry).ToString());
    }

    private static void DeleteIncomplete(string path)
    {
        try
        {
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The entry is already reported as failed; the leftover keeps its temporary or partial content.
        }
    }

    private static void ValidateLayout(in EntryMetadata metadata, byte[] handles)
    {
        ReadOnlySpan<byte> table = handles.AsSpan(0, metadata.ChunkCount * ChunkIndex.HandleLength);
        long previous = -1;

        for (int i = 0; i < metadata.ChunkCount; i++)
        {
            long offset = ChunkIndex.FileOffset(table, i);

            if (offset <= previous || offset >= metadata.DataLength)
                throw new InvalidDataException("Chunk index offsets are out of order.");

            previous = offset;
        }
    }

    private void WriteData(Worker worker, in EntryMetadata metadata, SafeFileHandle handle)
    {
        ReadOnlySpan<byte> table = worker.Handles.AsSpan(0, metadata.ChunkCount * ChunkIndex.HandleLength);
        long length = metadata.DataLength;
        long written = 0;
        long counted = 0;
        int next = 0;

        while (next < metadata.ChunkCount)
        {
            _stop.Token.ThrowIfCancellationRequested();

            // A batch is a run of chunks without a gap between them that fits the buffer. A gap (chunks of zeros
            // that the writer left out) ends the batch; the file system zero-fills it when the next batch is written.
            long batchStart = ChunkIndex.FileOffset(table, next);
            long batchEnd = batchStart;
            int end = next;

            while (end < metadata.ChunkCount && ChunkIndex.FileOffset(table, end) == batchEnd)
            {
                long chunkEnd = ChunkIndex.FileEnd(table, end, length);

                if (chunkEnd - batchStart > worker.Batch.Length)
                    break;

                batchEnd = chunkEnd;
                end++;
            }

            InflateBatch(worker, metadata.ChunkCount, length, next, end - next, batchStart);

            RandomAccess.Write(handle, worker.Batch.AsSpan(0, (int)(batchEnd - batchStart)), batchStart);
            Interlocked.Add(ref _result.BytesWritten, batchEnd - batchStart);

            counted += batchEnd - batchStart;
            written = batchEnd;
            next = end;
        }

        // A file of zeros has no chunks, and one that ends in zeros has none for its end; both still get their full length.
        if (written < length)
            RandomAccess.SetLength(handle, length);

        // Zero ranges are part of the file although no chunk carried them.
        Interlocked.Add(ref _result.BytesWritten, length - counted);
    }

    /// <summary>Inflates <paramref name="count"/> chunks, starting at chunk <paramref name="first"/>, into the worker's batch buffer.</summary>
    private void InflateBatch(Worker worker, int chunkCount, long length, int first, int count, long batchStart)
    {
        ReadOnlySpan<byte> table = worker.Handles.AsSpan(0, chunkCount * ChunkIndex.HandleLength);

        // The chunks of a file normally follow each other in the archive. Then one read fetches the compressed
        // batch, and the chunks are inflated from that buffer on several threads.
        long firstRecord = ChunkIndex.RecordOffset(table, first);
        long lastRecord = ChunkIndex.RecordOffset(table, first + count - 1);
        int lastLength = (int)(ChunkIndex.FileEnd(table, first + count - 1, length) - ChunkIndex.FileOffset(table, first + count - 1));
        long span = lastRecord + 1 + RecordInflater.CompressedBound(lastLength) - firstRecord;
        bool ascending = true;

        for (int i = first + 1; i < first + count && ascending; i++)
            ascending = ChunkIndex.RecordOffset(table, i) > ChunkIndex.RecordOffset(table, i - 1);

        if (count == 1 || !ascending || span > worker.Compressed.Length)
        {
            for (int i = first; i < first + count; i++)
                InflateChunk(worker.Inflater, worker.Handles, chunkCount, length, i, worker.Batch, batchStart, default, 0);

            return;
        }

        int read = _archive.Read(firstRecord, worker.Compressed.AsSpan(0, (int)span));

        if (count < ParallelBatchThreshold)
        {
            for (int i = first; i < first + count; i++)
                InflateChunk(worker.Inflater, worker.Handles, chunkCount, length, i, worker.Batch, batchStart, worker.Compressed.AsSpan(0, read), firstRecord);
        }
        else
        {
            InflateBatchParallel(worker.Handles, chunkCount, length, first, count, worker.Batch, batchStart, worker.Compressed, read, firstRecord);
        }
    }

    private void InflateBatchParallel(
        byte[] handles, int chunkCount, long length, int first, int count, byte[] batch, long batchStart, byte[] compressed, int compressedLength, long compressedOffset)
    {
        Parallel.For(
            0,
            count,
            _parallel,
            RentWorker,
            (i, _, worker) =>
            {
                InflateChunk(
                    worker.Inflater, handles, chunkCount, length, first + i, batch, batchStart, compressed.AsSpan(0, compressedLength), compressedOffset);

                return worker;
            },
            _workers.Add);
    }

    /// <summary>Inflates one chunk into its place in the batch buffer, checks its MD5 and restores trimmed zeros.</summary>
    /// <param name="compressed">Archive bytes that hold the chunk record, or empty to let the inflater read them.</param>
    /// <param name="compressedOffset">Archive offset of the first byte of <paramref name="compressed"/>.</param>
    private void InflateChunk(
        RecordInflater inflater, byte[] handles, int chunkCount, long length, int index, byte[] batch, long batchStart, ReadOnlySpan<byte> compressed, long compressedOffset)
    {
        ReadOnlySpan<byte> table = handles.AsSpan(0, chunkCount * ChunkIndex.HandleLength);
        long start = ChunkIndex.FileOffset(table, index);
        long end = ChunkIndex.FileEnd(table, index, length);
        long recordOffset = ChunkIndex.RecordOffset(table, index);

        Span<byte> destination = batch.AsSpan((int)(start - batchStart), (int)(end - start));
        long local = recordOffset - compressedOffset;

        // When the prepared bytes do not yield the chunk (a record longer than the bound assumed), read it directly.
        if (compressed.IsEmpty || local >= compressed.Length || !inflater.TryInflateChunk(compressed[(int)local..], destination, out int written))
            written = inflater.ReadChunk(_archive, recordOffset, destination);

        if (_options.Verify)
        {
            Span<byte> hash = stackalloc byte[ChunkIndex.Md5Length];
            MD5.HashData(destination[..written], hash);

            if (!hash.SequenceEqual(ChunkIndex.Md5(table, index)))
                throw new InvalidDataException($"Chunk {index} fails its MD5 check.");
        }

        // The writer trims trailing zeros of a chunk; restore them.
        destination[written..].Clear();
    }

    private void CreateHardLink(Worker worker, in TibEntry entry)
    {
        try
        {
            string path = _mapper.Map(_listing.Path(entry), ref worker.PathBuffer);
            string target = _mapper.Map(_listing.HardLinkTarget(entry), ref worker.PathBuffer);

            if (File.Exists(path))
            {
                MarkExisting(entry);
                return;
            }

            if (File.Exists(target) && FileSystemNative.TryCreateHardLink(path, target))
            {
                Interlocked.Increment(ref _result.HardLinks);
                return;
            }
        }
        catch (Exception e) when (IsEntryFailure(e))
        {
            ReportFailure(entry, e);
            return;
        }

        // The first name is outside the selection or the file system refused another link: write a copy.
        ExtractFile(worker, entry);
    }

    private void ApplyDirectoryMetadata(Worker worker, in TibEntry entry)
    {
        try
        {
            EntryMetadata metadata = worker.Inflater.ReadEntry(_archive, entry.MetaOffset, ref worker.Handles);
            string path = _mapper.Map(_listing.Path(entry), ref worker.PathBuffer);

            FileSystemNative.SetDirectoryMetadata(path, metadata.Attributes, metadata.ModifiedUnixMs, metadata.CreatedUnixMs);
        }
        catch (Exception e) when (IsEntryFailure(e))
        {
            ReportFailure(entry, e);
        }
    }

    /// <summary>Writes the skipped links as `stored path TAB target` lines and returns the file path, or null without links.</summary>
    private string? WriteLinkManifest(TibEntry[] entries, List<int> links)
    {
        if (links.Count == 0)
            return null;

        var text = new StringBuilder();

        foreach (int index in links)
            text.Append(_listing.Path(entries[index])).Append('\t').Append(_listing.LinkTarget(entries[index])).Append('\n');

        return WriteManifest("_tibextract-links", text.ToString());
    }

    /// <summary>
    /// Writes the excluded folders as `stored path TAB files TAB bytes` lines, in listing order,
    /// and returns the file path, or null when nothing was excluded.
    /// </summary>
    private string? WriteExcludedManifest(Dictionary<string, (long Files, long Bytes)> excluded)
    {
        if (excluded.Count == 0)
            return null;

        var text = new StringBuilder("# Left out by --exclude: stored path, files below it, bytes of those files\n");

        foreach ((string root, (long files, long bytes)) in excluded)
        {
            text.Append(root).Append('\t').Append(files).Append('\t').Append(bytes).Append('\n');

            _result.ExcludedRoots++;
            _result.ExcludedFiles += files;
            _result.ExcludedBytes += bytes;
        }

        return WriteManifest("_tibextract-excluded", text.ToString());
    }

    /// <summary>
    /// Writes a listing into the output directory without replacing a file. A listing with the same content
    /// from an earlier run is reused; one with other content is kept and the new one gets a numbered name.
    /// </summary>
    private string WriteManifest(string name, string text)
    {
        for (int attempt = 0; ; attempt++)
        {
            string path = Path.Combine(_mapper.DisplayRoot, attempt == 0 ? $"{name}.tsv" : $"{name}-{attempt}.tsv");

            try
            {
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                using var writer = new StreamWriter(stream);
                writer.Write(text);
                return path;
            }
            catch (IOException) when (File.Exists(path) && attempt < 1000)
            {
                if (File.ReadAllText(path) == text)
                    return path;
            }
        }
    }

    private sealed class Worker
    {
        private byte[]? _batch;
        private byte[]? _compressed;

        public readonly RecordInflater Inflater = new();
        public byte[] Handles = new byte[64 * ChunkIndex.HandleLength];
        public char[] PathBuffer = new char[1024];

        /// <summary>Holds the inflated chunks of one write call. Allocated on first use, because helpers that only inflate never need it.</summary>
        public byte[] Batch => _batch ??= new byte[BatchBytes];

        /// <summary>Holds the compressed records of one batch, read with a single call. Allocated on first use.</summary>
        public byte[] Compressed => _compressed ??= new byte[BatchChunks * (1 + RecordInflater.CompressedBound(TibConstants.ChunkSize))];
    }
}
