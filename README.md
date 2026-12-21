# TibExtract

A fast reader for file-level Acronis True Image `.tib` backups: it lists a backup version and extracts it to disk without Acronis installed.

- Reads the Windows `.tib` container of True Image 2015-2021 (verified with True Image 2021 files), full and incremental.
- Does not read `.tibx`, disk-level images, or encrypted backups. It says so and stops.
- The format is described in [FORMAT.md](FORMAT.md).

## Build

Needs the .NET 10 SDK.

```console
dotnet build -c Release
dotnet test -c Release
```

The executable is `src/TibExtract/bin/Release/net10.0/tibextract.exe`.

## Usage

```console
tibextract info    <backup.tib>
tibextract list    <backup.tib> [--filter <text>] [--exclude <name>]... [--include-deleted]
tibextract extract <backup.tib> --output <dir> [--filter <text>] [--exclude <name>]...
                   [--include-deleted] [--threads <n>] [--no-verify] [--copy-hardlinks]
                   [--reserve-gb <n>]
```

`<backup.tib>` selects a backup version. For an incremental backup, keep the older files of the chain in the same directory. They are found by the keys in their headers, so their names do not matter.

| Option | Effect |
| --- | --- |
| `--filter <text>` | Only entries whose stored path contains the text, ignoring case. Stored paths look like `E:/Projects/App/a.txt`; backslashes in the filter work too. |
| `--exclude <name>` | Leave out every file or folder of that name, with everything below it. The name is compared with each component of the stored path, ignoring case; `*` and `?` are wildcards. Repeat the option for several names. |
| `--include-deleted` | Also entries that older versions had and this version dropped. Acronis hides them. |
| `--output <dir>` | Target directory. Each source drive becomes a folder: `E:/Projects` goes to `<dir>\E\Projects`. |
| `--threads <n>` | Worker threads. Default: number of logical processors. |
| `--no-verify` | Skip the MD5 check of the data chunks. Record checksums are always checked. |
| `--copy-hardlinks` | Write hard-linked files as independent copies instead of hard links. |
| `--reserve-gb <n>` | Free space to keep on the output drive. Default 10. The run refuses to start, or stops, when it would go below. |

Examples:

```console
tibextract info D:\Backups\Work_inc_b1_s2_v1.tib
tibextract list D:\Backups\Work_inc_b1_s2_v1.tib --filter "App/Src" > listing.tsv
tibextract extract D:\Backups\Work_inc_b1_s2_v1.tib --output D:\Restore\v2
tibextract extract D:\Backups\Work_inc_b1_s2_v1.tib --output D:\Restore\v2 --exclude node_modules --exclude .vs
```

`list` prints one line per entry: kind, size, last write time (UTC), path. Kinds: `f` file, `d` directory, `h` hard link, `l` link; upper case marks a dropped entry.

Exit codes: 0 success, 1 some entries failed, 2 usage error, fatal error, or stopped.

### What extraction does

- **Never replaces a file.** An existing file is left alone and reported as `EXISTS`. Running the same extraction twice is therefore safe and completes what is missing. The one exception is the tool's own `*.tibextract-partial` files, see below.
- Restores last write time, creation time and the read-only, hidden, system, archive and not-content-indexed attributes of files and directories. The format stores no access time.
- Recreates hard links as hard links. A link whose first name is outside the selection, or that the file system refuses, becomes a regular file.
- Does not create junctions and symbolic links, because their targets are absolute paths on the original machine. It writes them to `<dir>\_tibextract-links.tsv` as `path TAB target`.
- Lists what `--exclude` left out in `<dir>\_tibextract-excluded.tsv`: one line per topmost excluded folder with the number of files below it and their bytes. A hard link whose first name is excluded is written as a regular file.
- Does not restore security descriptors, alternate data streams (such as the `Zone.Identifier` mark of downloaded files), object ids or 8.3 short names. The summary counts the files whose alternate streams were left out.
- Writes a file larger than 4 MiB under the name `<name>.tibextract-partial` and renames it when complete, so an interrupted run never leaves a truncated file under its final name. A leftover partial file is overwritten by the next run.
- A failed entry (damaged record, MD5 mismatch, I/O error) is reported as `FAILED` and removed; the run continues.
- Ctrl+C stops after the files in progress.

## Design

Reading a `.tib` file is cheap; writing a quarter of a million small files is not. The design keeps the reader out of the way of the file system.

1. **Open.** The last 12 bytes of the slice point to the metadata. The listing (up to a few hundred MB uncompressed) is inflated once and parsed in place: an entry is a struct of offsets into that buffer, and a path is a `ReadOnlySpan<char>` over its UTF-16 bytes. No string is allocated per entry.
2. **Directories** are created first, on all worker threads. Creating a directory also creates its missing parents, so the order does not matter.
3. **Files** are spread over worker threads with `Parallel.For`. A worker reads the entry's metadata chain, creates the file with its final size preallocated, writes it, sets times and attributes with one `SetFileInformationByHandle` call, and closes it. Per file it allocates the path string and the file handle; all buffers belong to the worker and are reused.
4. **Chunks.** A file is cut into independent zlib streams of 256 KiB. For a large file the worker fetches up to 16 compressed chunks with one positional read, inflates them on several threads, and writes the 4 MiB result with one call, in file order. Writing in order matters: NTFS zero-fills everything before an out-of-order write, which would write the file twice.
5. **Input** is read with positional reads (`RandomAccess.Read`), not a memory map. On a cold cache a memory map read this file at 229 MB/s against 908 MB/s for plain reads; with 16 threads faulting pages the gap was larger. Records carry no length, so the reader keeps a 128 KiB read-ahead window per worker and lets libdeflate report how much a record used. Neighbouring records (metadata chains, chunks of small files) come from the same window.
6. **Hard links** and **directory times** follow in two more parallel passes, after all files exist.

### Dependencies

| Package | Why |
| --- | --- |
| [LibDeflate.NET](https://github.com/jzebedee/LibDeflate.NET) 1.19.0 (MIT, wraps [libdeflate](https://github.com/ebiggers/libdeflate)) | Inflating is the hot loop. libdeflate inflates a whole buffer from a span into a span without allocating, reports how many input bytes the stream used (the format stores no record lengths), and measured about 1.4 times the speed of `ZLibStream` on this data. It also supplies CRC-32 and Adler-32. Native binaries ship for Windows and Linux, x64 and ARM64. |

Tests use NUnit. Nothing else.

## Tests

`tests/TibExtract.Tests` builds small `.tib` volumes in memory with its own writer (`TibBuilder`, which uses `System.IO.Compression` and its own checksums) and checks:

- header checksum, footer and slice table parsing, including a volume without padding and a truncated one;
- listing entries: files, directories, hard links, links, dropped entries, damaged input;
- chunk index variants and stream headers;
- extraction end to end: content, times and attributes, trimmed and omitted zero chunks, multi-batch files, an incremental chain, existing files kept, MD5 and CRC failures confined to one file, hard links, link and exclusion listings, free-space refusal, unsafe paths.

Test volumes use the extension `.tibtest`. Acronis Active Protection, where installed, forbids changing or deleting `*.tib` files, so test files with the real extension could not be cleaned up.

## Limits

- One volume per slice. A slice split into several `.tib` files is refused.
- Windows is the tested platform. The code runs on Linux, where creation times and Windows attributes are not applied.
- See [FORMAT.md, open points](FORMAT.md#open-points) for what the format notes leave unknown.
