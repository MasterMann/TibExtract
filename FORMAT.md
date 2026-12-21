# The Acronis `.tib` file-level format

This describes the Windows `.tib` container as written by Acronis True Image 2021 (product version 23.2, build 13660) for a **file-level** backup. It is the format `tibextract` reads.

Everything under [Verified layout](#verified-layout) was checked against two real files from one chain: a full backup of about 3 GB and an incremental backup of about 27 GB, together about 300,000 entries. Statements taken from public notes without a check of my own are marked *(public, unverified)*.

All integers are little-endian. Offsets and sizes are in bytes unless a field says characters. Strings are UTF-16LE.

## Sources

| Source | What it covers |
| --- | --- |
| [dennisss/acronis-tib](https://github.com/dennisss/acronis-tib) (TypeScript, MIT) | The only public notes on this variant: volume header and footer, slice trailer, record types, config, a partial listing layout, the chunk index. Incomplete and unfinished; no extraction. |
| [elsbrock/tib-recover](https://github.com/elsbrock/tib-recover) (Go, MIT) | Reader for an older container with the signature `B4 6E 68 44 50 14 F8 A9`. A different layout; it does not open these files. |
| [Acronis: backup file naming](https://kb.acronis.com/content/1772), [Acronis: .tib compatibility](https://kb.acronis.com/tib) | Naming scheme `name_full_b1_s1_v1.tib` and which product versions read which files. |
| [Acronis True Image 2021: backups created in 2020 or later](https://www.acronis.com/en/support/documentation/ATI2021/44168.html) | Disk-level backups moved to `.tibx` in True Image 2020; file-level backups to a local drive still use `.tib`. |
| [WIN32_STREAM_ID](https://learn.microsoft.com/windows/win32/api/winbase/ns-winbase-win32_stream_id) | The BackupRead stream header that the format stores per entry. |

No C# or .NET library for `.tib` exists publicly. Commercial extractors (for example BitRecover) are closed source.

## Terms

- **Chain** (Acronis: archive): all backups of one backup task. Here: one full and one incremental.
- **Slice**: one backup version, the result of one run. `s1`, `s2` in the file name.
- **Volume**: one `.tib` file. A slice can be split into several volumes (`v1`, `v2`); the files examined have one volume per slice.

File names follow `<name>_<full|inc|diff>_b<chain>_s<slice>_v<volume>.tib`. Nothing in the format depends on the name: a volume identifies itself in its header.

## Verified layout

### Volume

```text
+--------------------+ 0
| header, 32 bytes   |
+--------------------+ 32
| slice data         |   records, then the slice trailer
+--------------------+ 32 + slice length
| zero padding       |   so that the file length is a multiple of 512
+--------------------+
| slice table        |   12 bytes per slice of the chain up to this one, oldest first
+--------------------+ file length - 32
| header, reversed   |   the 32 header bytes in reverse order
+--------------------+ file length
```

Header:

| Offset | Size | Value | Meaning |
| --- | --- | --- | --- |
| 0 | 4 | `CE 24 B9 A2` | Magic, `0xA2B924CE`. |
| 4 | 2 | 32 | Header length. |
| 6 | 2 | 0 | Variant. 0 = Windows. 1 = macOS with a 36-byte header *(public, unverified)*. |
| 8 | 8 | random | Chain id. Identical in both files. |
| 16 | 4 | random | Slice key. Differs per slice; the slice table refers to it. |
| 20 | 4 | 1, 2 | Sequence number of the volume in the chain, starting at 1. |
| 24 | 4 | | Adler-32 of the header with this field set to zero. |
| 28 | 4 | 32 | Unknown; constant. |

The public notes split bytes 8-19 into three 4-byte keys (archive, slice, volume). With one volume per slice, bytes 12-15 cannot be told apart from the chain id, and bytes 16-19 could equally be a volume key.

Slice table entry:

| Offset | Size | Meaning |
| --- | --- | --- |
| 0 | 4 | Slice key of the slice. |
| 4 | 8 | Length of that slice's data. |

The last entry describes the volume's own slice. The incremental file holds two entries: the full slice, then its own. That table is how a reader finds and orders the older volumes: by slice key, not by file name. A volume whose reversed header is missing was not finished.

### Archive offsets

Records refer to each other by **archive offset**. The archive is the slice data of all slices laid end to end in chain order, without headers, padding and footers:

```text
archive offset 0                      3,000,000,000                    30,000,000,000
               | slice 1 (full)      | slice 2 (incremental)          |
```

So an offset stored in slice 2 can point into slice 1. No record crosses a slice boundary.

### Records

Slice data is a sequence of records. A record is one type byte followed by a compressed stream. There is no length field: the end of the stream is the end of the record.

| Type | Name here | Compression | Payload |
| --- | --- | --- | --- |
| 1 | Attributes | raw deflate + CRC-32 | UInt32 Win32 file attributes. |
| 2 | StreamHeaders | raw deflate + CRC-32 | BackupRead stream headers of an entry without data. |
| 5 | Timestamps | raw deflate + CRC-32 | UInt64 last write time, UInt64 creation time, both in milliseconds since 1970-01-01 UTC. |
| 101 | Config | raw deflate + CRC-32 | Slice configuration, see below. |
| 102 | EntryStart | raw deflate + CRC-32 | Five zero bytes. Starts the metadata chain of one entry. |
| 103 | Listing | raw deflate + CRC-32 | All entries of the slice, see below. |
| 104 | End | raw deflate + CRC-32 | Empty. Ends the slice metadata. |
| 108 | ChunkIndex | zlib | Where the data of one file is, see below. |
| 109 | Chunk | zlib | Up to 256 KiB of file data. |
| 110 | ChunkEnd | zlib | Empty. Follows the last chunk of each file. |

- A **raw deflate** record is followed by the CRC-32 of its uncompressed payload (4 bytes).
- A **zlib** record is a complete zlib stream (`78 01 ...`), which ends with its own Adler-32.

The public notes say "4 byte checksum of something" for the raw records; it is the standard CRC-32 (polynomial `0xEDB88320`) of the payload.

### Slice data order

```text
chunks of file A (109 ... 109, 110)
chunks of file B
...
metadata chain of entry 1 (102, 1, 108 or 2, 5)
metadata chain of entry 2
...                          more groups of chunks followed by their metadata chains
config (101)                 one per slice of the chain, the slice's own first
listing (103)
end (104)
slice trailer, 12 bytes
```

Slice trailer, the last 12 bytes of the slice data:

| Offset | Size | Meaning |
| --- | --- | --- |
| 0 | 8 | Archive offset of the slice's first config record. |
| 8 | 4 | `2C 8A E1 94`: file-level slice. `2B 8A E1 94`: disk-level slice with a longer trailer *(public, unverified)*. |

A reader starts here: trailer, then config, listing and end record.

### Config record

| Offset | Size | Meaning |
| --- | --- | --- |
| 0 | 165 | Binary prefix. It holds, among other values, the metadata offset and a creation time. Not decoded. |
| 165 | 4 | Number of attributes. |
| | | Per attribute: UInt32 character count and name, UInt32 character count and value. The value starts with the byte order mark `U+FEFF`. |
| end | 1 | Zero. |

Attributes seen: `metainfo`, `product_info`, `task_id`, each an XML document. `metainfo` carries what a reader needs:

```xml
<metainfo>
  <productinfo name="Acronis True Image"><version major="23" minor="2" /><build number="13660" /></productinfo>
  <task_id id="..." /> <computer_id id="..." />
  <compression value="normal" />
  <encryption value="none" />
</metainfo>
```

### Listing record

UInt32 entry count, then the entries. A directory always comes before its children.

| Size | Field | Notes |
| --- | --- | --- |
| 4 + 2n | Path | Character count including the terminating NUL, then the path: `E:/Projects/App/a.txt`. Forward slashes, drive letter with colon. |
| 4 | | Equals 41 + name characters + name block characters + hard link characters + link characters. Purpose unknown. |
| 4 + 2n | Name | Character count, then the last path component without NUL. |
| 4 + 2n | Name block | Character count, then: name, NUL, UInt32 `2`, UInt32 short name characters, 8.3 short name (may be empty), NUL. |
| 8 | Last write time | Milliseconds since 1970-01-01 UTC. 0 for drive roots. |
| 4 | | Hash that entries with the same security descriptor share. Not decoded. |
| 8 | Size | Length of the unnamed data stream. 0 for directories. |
| 8 | | The size again. |
| 8 | Metadata offset | Archive offset of the entry's EntryStart record. |
| 4 | Flags | `0x00` file, `0x80` directory, `0x83` drive root, `0x96` directory link (junction or symbolic link). |
| 8 | | The metadata offset again. |
| 4 | State | `1`: entry of this version. `3`: entry of an older version that this version no longer has. |
| 4 | | Constant within a slice and different between the two slices; 0 on hard link entries. Not decoded. |
| 4 + 2n | Hard link target | Character count (no NUL), then the stored path of the first name of the same file. Empty unless the entry is a further hard link. |
| 4 | | Non-zero on files that belong to a hard link group. Not decoded. |
| 6 | | Zero. |
| 4 + 2n | Link target | Character count (no NUL), then the target path of a directory link. Empty otherwise. |

The public notes describe the entry only up to the metadata offset and "38 more bytes". Those 38 bytes are the fields from Flags on, and they are not fixed: the two target strings make the entry variable in length.

**State 3** is the main finding beyond the public notes. In the examined chain the backup source was changed between the two runs: the full backup covers a folder on `C:`, the incremental a folder on `E:`. The incremental listing holds the entries of both. Those with state 3 are exactly the entries of the full backup, which the backup task no longer covered when the incremental ran. The Acronis Explorer view of the incremental version shows only `E:` and hides these entries. Their metadata offsets still point into slice 1, so they remain readable.

### Entry metadata chain

At an entry's metadata offset:

```text
102 EntryStart   5 zero bytes
1   Attributes   0x20 archive, 0x10 directory, 0x410 directory + reparse point, ...
108 ChunkIndex   for a file with data          | exactly one
2   StreamHeaders for everything else          | of these two
5   Timestamps   last write, creation
```

Access time is not stored. Hard link entries share one chain: they have the same metadata offset as their first name.

### Chunk index and chunks

```text
prefix, 8 bytes
block of the unnamed data stream:        UInt64 length, UInt32 handle count, handles
block per alternate data stream, if any: UInt16 name size in bytes, name, UInt64 length, UInt32 handle count, handles
BackupRead stream headers of the file
```

Prefix:

| Offset | Size | Meaning |
| --- | --- | --- |
| 0 | 2 | `01 02`. |
| 2 | 2 | `00 10` for a file with chunks, `07 00` for a file that holds only zeros. Not decoded. |
| 4 | 4 | Number of data streams: 1, or more when the file has alternate data streams. |

The name of an alternate stream is UTF-16LE in the NTFS form, for example `:Zone.Identifier:$DATA` (44 bytes). That stream marks a downloaded file; it is the only alternate stream in the two backups, on a few dozen files.

Handle, 32 bytes:

| Offset | Size | Meaning |
| --- | --- | --- |
| 0 | 8 | Offset of the chunk in its stream. |
| 8 | 8 | Archive offset of the Chunk record. |
| 16 | 16 | MD5 of the chunk as stored. |

Rules for rebuilding a stream, all confirmed by comparing with files that Acronis itself restored:

1. A chunk holds at most 256 KiB (262,144 bytes) and belongs at its offset.
2. **Trailing zeros of a chunk are not stored.** A chunk can inflate to fewer bytes than its range; the rest of the range is zeros. The MD5 covers the stored bytes only.
3. **Chunks of zeros are left out.** Any range of the stream without a handle is zeros. A file of zeros has no handles.
4. Each chunk is an independent zlib stream, so chunks can be inflated in any order and in parallel.
5. The chunks of one file are stored back to back in file order, followed by a ChunkEnd record. (Observed; a reader need not rely on it.)

The public notes list the handle layout for a single stream, treat the prefix as a fixed magic, and guess at rule 2. The stream count and the blocks of alternate streams, rules 1 and 3, the prefix variant and the stream headers after the handles are new.

### BackupRead stream headers

The StreamHeaders record and the tail of the ChunkIndex record hold what the Win32 BackupRead function returns, as a sequence of `WIN32_STREAM_ID` structures:

| Size | Field |
| --- | --- |
| 4 | Stream id: 1 data, 2 extended attributes, 3 security, 4 alternate data, 7 object id, 8 reparse data, 9 sparse block. |
| 4 | Stream attributes. |
| 8 | Stream size. |
| 4 | Stream name size in bytes, then the name. |
| | Stream content, inline. **Not for stream ids 1 and 4:** the content of data streams is in the chunks. |

Seen in the files: security (a self-relative security descriptor) on every entry, data on files, alternate data on a few dozen files, object id on a few files, reparse data on directory links.

## Incremental backups

- The incremental volume is self-describing: its slice table names every older slice it needs. Without the full volume it cannot be read, because its listing and chunk handles may point into slice 1.
- Its listing is complete for its version. Entries are not expressed as differences to the older listing.
- Entries dropped since older versions stay in the listing with state 3.
- **Not observed:** a file that is unchanged between two versions. In this chain every entry of version 2 is new, because the backup source changed. Such an entry would presumably have state 1 and a metadata offset in the older slice, which the reader handles, but no sample confirms it.

## File-level and disk-level

Both examined files are file-level: trailer magic `2C 8A E1 94`, a listing of paths, BackupRead streams per file. Disk-level `.tib` images (older product versions, or sector-by-sector mode) use the trailer magic `2B 8A E1 94` and store partition data instead of a listing *(public, unverified; no sample)*. True Image 2020 and later write disk-level backups as `.tibx`, a different container.

## Encryption

Both files have `<encryption value="none" />`. Nothing is known publicly about the encrypted layout: the TypeScript project lists it as open work. Wikipedia states that `.tib` protected passwords with an MD5 hash *(public, unverified)*. `tibextract` refuses a backup whose `metainfo` names any encryption other than `none`.

## Open points

- The 165-byte config prefix.
- The per-entry security hash, the hard link group value and the slice constant in the listing.
- Bytes 2-3 of the chunk index prefix.
- Slices split into several volumes: the public notes say the volumes' data concatenates and only the last volume has a footer. No sample.
- Extended attribute and sparse block streams. No sample.
- Compression levels other than `normal`, and `none`.
- Unchanged files in a real incremental (see above).

## How the layout was verified

| Check | Result |
| --- | --- |
| Header Adler-32, both files | Matches. |
| CRC-32 of every raw record read (config, listing, the metadata chain of every entry) | Matches; the extractor fails an entry otherwise. |
| MD5 of every chunk against its handle | Matches for all chunks of both backups (about 59 GB of file data); the extractor checks each one. |
| Listing against the Acronis Explorer view | Names, kinds, sizes and times equal in 14 sampled folders of both versions; root folders of both versions equal. |
| Extracted files against files copied out through Acronis | More than 1,300 files in 6 folders, SHA-256 identical. They include files of zeros and a file with omitted zero chunks. |
| Extracted full backup against a second implementation | A Python script with its own record reader and Python's zlib rebuilt all files of the full backup (about 27,000); every one is byte-identical to the tibextract output. |
| Extracted trees against the listings | Every entry of both versions existed with the listed kind, size and last write time (about 228,000 files). |
