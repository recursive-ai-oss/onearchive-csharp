# Archives: the shared layer, tar, zip and single compressed files

How OneArchive models an archive, what extraction refuses by default, and what the tar reader and writer do. This
is normative: a port must reproduce the writer's bytes and the defaults below from this text.

## The model

A container is read through an `ArchiveReader` and written through an `ArchiveWriter`. Both are small abstract classes;
each format supplies one pair (`TarReader`/`TarWriter`), and everything above them (`Archive`, extraction, limits,
the builder) is written once against the base classes. A new container (zip, 7z, cpio, ar, ISO, cab, RAR5) adds its
pair and one case in `Archive`'s format switch; it does not change these interfaces.

Why this shape:

- **One entry type for every format.** `ArchiveEntry` carries what the formats have in common: name, kind, size,
  times, mode, owner ids and names, link target, device numbers. Format-specific data lives in a derived class
  (`TarEntry` has every header field, the pax records and the sparse map) and in `Extras`, a string map for attributes
  with no property (tar pax records, later zip extra fields). Extraction and the builder only know `ArchiveEntry`.
- **Sequential first.** `GetNextEntry()` plus `OpenEntryStream()` works on any stream, including a pipe. Random access
  (`SupportsRandomAccess`, `OpenEntryStream(entry)`) is optional and only offered when the source can seek and the format
  can address entries; zip and 7z will offer it from their central directories, tar from offsets it recorded while
  scanning.
- **Limits live in the base reader.** Entry count, name length, name depth and total declared size are checked in
  `ArchiveReader` as each entry is admitted, so no container has to remember them, and they apply before any content is
  read. Format-specific limits (tar's pax header size, sparse region count) live in the format's own options.
- **Sync and async share one body.** Every operation that does I/O is written once as an `async` method with a flag;
  with the flag off every `await` is on an already-completed operation, so the synchronous methods do not block a
  thread pool thread and do not duplicate code.
- **Safety is in the extractor, not in the readers.** A reader reports the archive as stored (a name `../x` is returned
  as `../x`); the extractor (`ArchiveExtractor`, shared by all formats) decides what may be written.
- **Errors are one hierarchy.** Everything derives from `CompressionException`: `CompressionFormatException` (format
  name, byte offset, what was expected, `IsTruncated`), `CompressionLimitException` (format, option name, limit, requested),
  and for archives `ArchiveSafetyException` (format, `Rule`, entry name) and `ArchiveUnsupportedException` (format, feature).

## Happy path

```csharp
using var archive = Archive.Open("data.tar.zst");           // path or Stream; format found from the bytes
foreach (var e in archive.Entries) { ... }                    // seekable sources only
using var s = archive.OpenEntry(archive.Find("a/b.txt")!);    // random access (re-decompresses when compressed)
using var reader = archive.OpenReader();                      // sequential, works on any source, once for non-seekable

Archive.Extract("data.tar.zst", "out");                       // default checks: see "Safety defaults"
Archive.Create("backup.tar.zst").Add("assets/").Add("notes.txt", "docs/notes.txt").Save();
```

`Archive.Create(path)` chooses the format and compression from the extension (`.tar`, `.tar.zst`/`.tzst`, `.tar.lz4`/`.tlz4`,
`.tar.gz`/`.tgz`, `.tar.bz2`/`.tbz2`/`.tbz`, `.tar.xz`/`.txz`, `.tar.lz`/`.tlz`, `.zip`, `.cfb`, and `.gz`/`.bz2`/`.zst`/`.lz4`/`.xz`/`.lz` for one compressed file) unless `ArchiveCreateOptions.Format`/`Compression` say otherwise. An extension
that names no writable format and no `Format` option is an `ArgumentException`. `Archive.Create(Stream)` defaults to
uncompressed tar. `ArchiveCreateOptions.Xz` carries the xz options of `.tar.xz` and `.xz`: set `Workers`
there to compress on several threads, which splits the data into blocks and costs a little size. 7z takes `Workers` in
`ArchiveCreateOptions.SevenZip` the same way.

### Detection

1. Compression from the first bytes: Zstandard `28 B5 2F FD`, LZ4 frame `04 22 4D 18`, gzip `1F 8B`, bzip2 `BZh`, xz `FD 37 7A 58 5A 00`, lzip `LZIP`. Magic bytes win over the file name.
2. If compressed, the first 512 bytes of the decompressed stream are examined; otherwise the first 512 bytes.
3. Container from those bytes: `PK\3\4` (also `PK\5\6`, the whole of an empty zip, and the span markers `PK\7\8` and `PK00`) is
   zip; `MSCF` is a cabinet (see `cab-reader.md`; `.cab` by extension); `D0 CF 11 E0 A1 B1 1A E1` is a compound file (see `cfb.md`; `.cfb`, `.doc`, `.xls`, `.ppt`, `.msg` and `.msi` by extension); `ustar` at offset 257 is tar; a block with no magic but a valid header checksum, numeric mode and size fields and a
   non-empty name is a version 7 tar; 512 zero bytes inside a compressed stream are an empty tar, unless a name is known and
   does not say tar (a disk image starts with zeros too).
4. If nothing matched, the file name's extension decides (this is how an empty uncompressed `.tar` is recognised).
5. A compressed stream that is still unrecognised is a single compressed file (below).
6. Otherwise `CompressionFormatException` (`archive`, offset 0).

gzip (RFC 1952, all members in a row), bzip2, xz and lzip are read and written; zstd and LZ4 are written too (gzip at
`CompressionLevel`, default 6, through the Deflate encoder; MTIME is the entry's modification time or 0, OS byte 255; bzip2 at
`CompressionLevel` 1-9, default 9, through `BZip2Stream`; xz at preset `CompressionLevel`, default 6, with a CRC64 check; lzip at level
`CompressionLevel`, default 6, one member). The xz and lzip dictionary sizes are checked against `MaxWindowSize` before any allocation.
The place for a new layer is `Internal/CompressionFilters.cs` (`OpenDecompress`, `OpenCompress`, `CanCompress`).

### Is it an archive?

`Archive.CanOpen(path or stream, out format)` answers without throwing for what the data holds. It opens the archive by content
alone (no file name; `ArchiveOpenOptions.Format` and `Compression` are honoured) and reads the first entry. The stream must be
seekable; it is left open at its old position. True promises that much only: later entries and any content may still be damaged,
over a limit, encrypted or unsupported, and no check value of a compressed stream has been verified. False covers unknown data
and data that cannot be read with these options. With zip or compound-file recovery on, which accept garbage and list nothing,
true needs at least one entry. Brotli and a tar with no entries have no mark of their own and are false unless the options name
them. I/O errors of the source still throw.

### Cancellation

`ArchiveReader.GetNextEntry(token)`, `OpenEntryStream(token)` and `OpenEntryStream(entry, token)` are the synchronous
counterparts of the token that `GetNextEntryAsync` takes. The token is checked before the call and before every read of the
returned stream. In a reader that `Archive` opened it is also checked at every read from the source while such a call runs, so a
long skip or the decoding of a solid folder stops partway. A format reader constructed directly is only checked between calls,
plus wherever it checks the token itself. After a call cancelled partway the reader is at an unknown position: dispose it.
`Archive.Extract` passes its token to both.

## Formats

| Format | `ArchiveFormat` | Reader / writer | Notes |
|---|---|---|---|
| tar | `Tar` | `TarReader` / `TarWriter` | ustar, pax, GNU, sparse files |
| zip | `Zip` | `ZipReader` / `ZipWriter` | zip64, WinZip AES; ZipCrypto is read only |
| 7z | `SevenZip` | `SevenZipReader` / `SevenZipWriter` | solid folders, encoded headers, AES-256 |
| cpio, ar | `Cpio`, `Ar` | `CpioReader`, `ArReader` / `CpioWriter`, `ArWriter` | newc, crc, odc; common, GNU, BSD |
| ISO 9660 | `Iso` | `IsoReader` / `IsoWriter` | Joliet, Rock Ridge |
| Compound file (CFB) | `CompoundFile` | `CompoundFileReader` / `CompoundFileWriter` | storages are directories, streams are files; versions 3 and 4 (`cfb.md`) |
| cab | `Cab` | `CabReader` | read only; stored, MSZIP, LZX |
| RAR 5 | `Rar` | `RarReader` | read only; stored entries |
| single stream | `SingleStream` | `SingleStreamReader` / `SingleStreamWriter` | one compressed file |

## Entry model

`ArchiveEntry`: `Name` (`/`-separated, no trailing slash), `Kind` (File, Directory, Symlink, HardLink, CharacterDevice,
BlockDevice, Fifo), `Size`, `ModifiedTime`/`AccessTime`/`ChangeTime` (`DateTimeOffset?`, 100 ns), `Mode` (`UnixFileMode?`, 12 bits),
`Uid`, `Gid`, `UserName`, `GroupName`, `LinkTarget`, `DeviceMajor`, `DeviceMinor`, `Extras`.

**Content a writer cannot store.** Only a regular file of a `Size` above 0 has content. Content passed with any other entry is
never dropped:
`WriteEntry` throws `ArgumentException` before writing anything, and the writer stays usable. Empty content is accepted, and
so is, for a symbolic link, content that is the link's target itself (UTF-8, or Latin-1 as some zip files store it); what is
written is always `LinkTarget`. One exception: data under a directory entry that `ZipReader` returned (APPNOTE 4.3.8 forbids
it) is left behind without an error, so that such a zip can still be copied. A format that cannot store the kind at all
raises `ArchiveUnsupportedException` as before.

Several sources report `Size` 0 for a length they do not know: a compressed single file, and a zip entry read forward-only
whose sizes follow its data. To copy one, read the content first and set `Size` to its length. Raw zip entry copy is not
affected. `ArchiveBuilder` takes a file from disk that reports a length of 0 (those under `/proc`, for one) as empty; for a
single compressed file, which would then hold nothing, it raises `ArgumentException` naming the file.

## Safety defaults

Everything below is on by default; each loosening is an option on `ArchiveExtractOptions`. Versions before 1.3.0 had gaps in the link and path checks, so use 1.3.0 or later for archives you don't trust
(see the [changelog](../CHANGELOG.md)).

| Rule | Default | Loosened by |
|---|---|---|
| Name leaves the target (`..`, including after `\` is read as `/`) | `ArchiveSafetyException`, rule `path-traversal` | `UnsafePaths = Sanitize` removes `.`/`..` components |
| Absolute name: leading `/` or `\` (UNC included) or a drive letter | rule `absolute-path` | `UnsafePaths = Sanitize` drops the root |
| NUL in a name | rule `invalid-name` (always) | |
| On Windows, a component of a name or of a link's target that is only dots and spaces (`...`, `.. `), other than `.` and `..` | rule `invalid-name`; in a hard link target, rule `hardlink-target` with this reason in the message | Nothing, but a link left out by `Symlinks = Skip` or `HardLinks = Skip` is not looked at, so nothing is thrown for it |
| Symbolic link whose target is absolute, or has a `..` after a name, or climbs above the folder it is really created in, or leads outside through a link already in the target | rule `link-escape` | `Symlinks = Unsafe` (create anyway) or `Skip` |
| Entry written under a path component that is a symbolic link (from the archive or already on disk) | rule `link-write-through` | `AllowWriteThroughSymlinks = true` follows a link only if it leads to a folder inside the target; links that lead out also need `Symlinks = Unsafe` |
| Hard link whose target is not a safe relative name of a file extracted earlier from this archive | rule `hardlink-target` | `HardLinks = Skip` |
| Device, FIFO | rule `special-file` | `SpecialFiles = Skip` (they are never created) |
| Destination exists (including a second entry with the same name) | rule `existing-file` | `Existing = Overwrite` or `Skip` |
| setuid, setgid, sticky bits | dropped | `KeepSpecialModeBits` |

Other behaviour, fixed:

- `\` and `/` both separate components on every platform; `.` and empty components are dropped; an entry named `.` or
  `./` that is a directory is the target itself, a file with that name is `invalid-name`. A first component of the form
  `X:` (a letter and a colon) is a drive.
- On Windows, trailing dots and spaces are dropped from every component before anything is checked or created: from
  entry names, their parent folders, hard link targets and symbolic link targets (`.` and `..` stay as they are). So
  `a./b .txt.` is `a/b .txt`, and a link entry `a.` with the target `dir./f ` is the link `a` to `dir/f`. Windows itself
  drops them in most file calls but not when it makes a link, so without this one name could mean two different things.
  Entry names are still reported as the archive stores them. On Linux and macOS such names are ordinary and are kept.
- Symbolic-link targets must be relative, with no `..` after a name, and a leading `..` count at most the depth of the folder
  the link is really created in (after following links on disk). A target that leads outside through a link already in the
  target is refused. After the last entry, every `Safe` link the run created is checked again; one that now leads outside is
  removed and the run fails with `link-escape`. Links are created with `File.CreateSymbolicLink`.
- Parent folders are resolved on disk one component at a time; entries are created only at paths inside the target that pass
  through no link. Following links is bounded for the whole extraction (`CompressionLimitException`, `LinkResolutionSteps`:
  2^18 steps plus 16 per entry). A step is one component of a name or of a link's target; looking a component up on disk
  below a directory `d` components deep costs `d / 32` steps more (rounded down), as does creating or checking a parent
  reached through a link. A link that resolves to a path longer than the target plus the longest allowed name is refused.
- On Windows a `:` in any name component is `invalid-name`, and junctions count as links.
- A link replaced under `Existing = Overwrite` is deleted, never written through; files are created with
  `CreateNew`, which does not follow a link that appeared after the check.
- Hard links are extracted as **copies** of the file already written (managed code cannot create hard links). The
  target must be a regular file this run extracted. A hard link onto its own target keeps the file. A copy counts
  against `MaxTotalSize` like any other bytes written (`BytesWritten` does not include it), and one that would pass the
  limit is not started: the destination is left as it was.
- Parent directories that the archive does not list are created. Directory modes and times are applied after all
  entries (so a read-only directory does not block its contents), and also when the extraction stops early. A directory
  that was there before the extraction keeps its mode and time unless `Existing = Overwrite`.
- `Existing = Skip` skips an entry whose destination holds something of another kind: a directory where a file is, or a
  file or link where a directory is. Entries below a skipped directory entry are still refused (`existing-file`).
- Ownership is not restored (no `chown` from managed code). Permissions are applied where the platform has them
  (`RestorePermissions`, default true); modification times for files and directories (`RestoreTimes`, default true).
- A file that fails midway (limit hit, truncation, cancellation) is deleted; earlier entries stay. `Extract` and
  `ExtractAsync` check the token after every read.
- The error that stops an extraction is the one thrown: a failure while links, directories or streams are finished after it
  is dropped. A modification time the file system cannot hold (before 1601 on Windows) is not applied.
- On Windows the `/` in a link target is stored as `\`, which Windows needs to open the link. A link whose target is a
  directory when the extraction ends, early or not, is made a directory link, whether the target came before or after it.
  A link to something that is not there stays a file link, even if a directory appears there later, and so does a
  link whose target leads off the volume of the target directory (another drive, or a network share, possible only with
  `Symlinks = Unsafe` or through a link already there): it is not looked up, so no other machine is contacted. A link is made a
  directory link with the target it has on disk at that moment, so it leads where it led when it was checked.
- Races with other processes changing the target while it is extracted are not defended against.

### Limits (`ArchiveLimits`)

A limit hit raises `CompressionLimitException` whose `LimitName` is the property name; never a truncated result. One exception:
`MaxWindowSize` is reported as `MaxDictionarySize` for xz and lzip data and for zip entries that use LZMA or xz. For a running total
(`MaxTotalSize` on bytes written, buffered or declared so far) `Requested` is the total at the moment it passed the limit and the
message says so ("the total reached N when it passed the limit of L"); it is not the archive's size, which may be larger.

| Property | Default | Checked |
|---|---|---|
| `MaxTotalSize` | 1 GiB | sum of declared entry sizes (sparse files at full size), as each header is read, before data; when extracting, the bytes written including the copies made for hard links, before each copy; and, in sums of their own, decoding that no entry accounts for: cab passes (`cab-reader.md`), the middle streams of 7z coder chains (`7z-reader.md`) and long tar headers (below) |
| `MaxEntryCount` | 100,000 | per entry. 7z also holds its folder count to it and its packed streams to four times it (`7z-reader.md`). When extracting, also, apart from the entries, the directories created only because an entry's path needs them (not those already there or listed as entries of their own before they are needed), before each is created; one that an entry names afterwards stays counted |
| `MaxPathLength` | 4096 chars | entry name and link target |
| `MaxPathDepth` | 64 components | entry name |
| `MaxExpansionRatio` | 1000 | bytes produced (tar stream bytes plus sparse holes) per byte read from the file, only once more than 32 MiB were produced; `Archive` only; 0 disables |
| `MaxWindowSize` | 128 MiB | Largest Zstandard window, xz or lzip dictionary, or brotli window a compressed archive may declare; every zstd level, xz preset and lzip level fits. A decoder's window grows with the data it produces, up to the declared size (about twice that for Zstandard), and is not reserved from the header. 7z LZMA and LZMA2 folders are bounded by `SevenZipReaderOptions.MaxDictionarySize` (64 MiB) instead |

Tar adds (`TarReaderOptions`): `MaxExtendedHeaderSize` 1 MiB (one pax or long-name record block, checked before it is
buffered) and `MaxSparseRegions` 100,000. `MaxExtendedHeaderSize` also bounds, together, the pax headers that precede one
entry, and the global records in force (for each record, the characters of its key and value plus four; a repeated key
counts each time until an empty value removes it). A global `path` longer than `MaxPathLength` is a limit error, and a global
`mtime`, `atime` or `ctime` longer than that is a format error.

Extended headers and sparse maps are read and parsed although no entry's size declares them, so tar counts them in a sum of
their own, one for the whole archive and apart from the content's:

- For each entry, add up the bytes of its extended headers (types `x`, `X`, `L`, `K` and `g`, each with its header block,
  data and padding) and of its sparse map blocks: the extension blocks of the old GNU format and the blocks of a pax 1.0 map at
  the start of the content. A pax 0.0 or 0.1 map is pax records and counts once, as header bytes.
- The first 2,048 bytes of each entry are free; there is one such allowance for all of them together. Every byte beyond adds 4
  to the sum.
- A global header counts once, towards the entry that follows it. Headers that no entry follows count the same way.
- When the sum exceeds `MaxTotalSize`, `CompressionLimitException` (`Requested` is the sum) is raised before the data of that
  header or map block is read.

For a compressed archive the whole decompressed stream is metered. When a reader that `Archive` opened reaches the end of
the entries (the next entry is null), it reads the rest of the compressed stream, so that the compression format verifies its
check values and reports a truncated stream; a failure throws a `CompressionException` naming the format. This applies to
`OpenReader`, `Entries` and `EnumerateEntries`, sync and async. Content returned before the end has not been verified yet, and
stopping early skips the check. `Archive.Extract` always reads to the end. A `TarReader` constructed directly over your own
decompression stream stops at the tar end marker; read that stream to its end to run its checks.

Some archivers pad piped output with zero bytes to a whole record (`bsdtar -czf - ... > a.tar.gz` pads to 10240 bytes).
A compressed archive opened by `Archive` may therefore be followed by any number of zero bytes after its last gzip member,
Zstandard or LZ4 frame, bzip2 stream or lzip member; any non-zero byte after the data is an error. xz keeps the rule of its
format: stream padding is zero bytes in multiples of four. The check values of every member are verified. The codecs' own
one-shot methods and streams do not skip padding.

### Large archives

The defaults suit archives of up to about 100,000 entries and 1 GiB of content. A mail or backup export can hold a million entries
and tens of gigabytes; opening one with the defaults raises `CompressionLimitException` (`MaxEntryCount`, or `MaxTotalSize` when
the declared sizes pass 1 GiB first). To read one, set three things:

```csharp
var zip = new ZipReaderOptions { LazyDirectory = true };
var limits = ArchiveLimits.LargeArchive;
using Archive archive = Archive.Open(path, new ArchiveOpenOptions { Limits = limits, Zip = zip });
foreach (ArchiveEntry entry in archive.EnumerateEntries()) { /* one entry at a time, nothing kept */ }
Archive.Extract(path, target, new ArchiveExtractOptions { Limits = limits, Zip = zip });
```

`Archive.Entries` builds a list of every entry (about 700 bytes each for a zip), so it grows with the entry count even with
`LazyDirectory`; use `EnumerateEntries()`, `OpenReader()` or `Extract` on large archives. `EnumerateEntries()` holds nothing per
entry for most formats, but a seekable zip is read through its central directory, which the default reader keeps whole while the
enumeration runs: for flat memory on a zip it needs `LazyDirectory`, as in the example above.

- **`ArchiveLimits.LargeArchive`** changes two values: `MaxEntryCount` 4,000,000 (four times a million-entry export) and
  `MaxTotalSize` 256 GiB (the sum of declared sizes, which also bounds the disk an extraction can fill). Everything else keeps its
  default: `MaxExpansionRatio` 1000, `MaxPathLength`, `MaxPathDepth`, `MaxWindowSize` and `MaxPpmdMemorySize`, so a decompression
  bomb, a deep or very long path, or a huge decoder window is still refused. Set the two numbers yourself for a different size.
- **`ZipReaderOptions.LazyDirectory`** keeps zip memory flat: the default reader holds about 600 bytes per entry (630 MiB at a
  million), the lazy one under 1 MiB, and the directory is still checked as a whole before the first entry. Without it, raise
  `ZipReaderOptions.MaxCentralDirectorySize` too (default 128 MiB, passed by a million entries with long names) and expect the
  memory above; the entry count then costs RAM, so do not raise `MaxEntryCount` far past what you expect. Lazy mode needs a seekable
  stream; the other formats keep whatever per-entry state their readers need, which was not changed.
- **Extraction** keeps no state that grows with the number of files. It does remember the directories it created (a cache of
  checked directories, capped at 65,536 and emptied when full, and the directories whose permissions and times are applied at
  the end, about 150 bytes each) and, for tar and RAR only, the path of every extracted file so that a hard link can name it
  (about 200 bytes per file). Extracting a million-entry zip into a thousand folders holds under 1 MiB; peak working set stays
  at the runtime's baseline.
- **Still on** with the preset: `..`, absolute-path, drive-letter, link and device checks, overwrite rules, the expansion ratio
  and the nesting and window limits. A hit is still a typed `CompressionLimitException` or `ArchiveSafetyException`.

## Damaged entries

A compound file opened with `CompoundFileReaderOptions.Recovery` (through `ArchiveOpenOptions.CompoundFile`) can hand out streams that
are shorter than declared (`CfbEntry.IsDamaged`). `ArchiveExtractOptions.DamagedEntries` says what extraction does with each such
file: `Extract` (the default, as in 1.1.0) writes the shortened content, `Skip` writes nothing for it, `Fail` throws
`CompressionFormatException` naming the entry. In every mode `ArchiveExtractResult.EntriesDamaged` and `DamagedEntryNames` (the first
1,000) report them, and `ArchiveExtractOptions.OnDamagedEntry` is called once per damaged file. The default stays `Extract` so that
1.x callers who opted into recovery get the same files; check `EntriesDamaged`, or choose `Skip`. Zip recovery reports its damage
through `ZipReader.Damage`; a zip entry that cannot be decoded still raises its error.

## Tar

### Reading

Dialects: V7, ustar, pax and GNU; `TarEntry.Format` says which a header was. Offsets in errors and in `TarEntry` count
bytes of the tar stream from where the reader started.

- **Header**: 512 bytes; the checksum (octal, unsigned or signed byte sum with the field read as spaces) must match, else
  `tar: invalid data at byte offset N: expected a valid header checksum`. Numeric fields are octal with space/NUL padding or
  GNU base-256 (bit 7 of the first byte; `0xFF` is negative). Names are NUL-terminated, decoded as UTF-8 when valid and
  as Latin-1 otherwise. The ustar `prefix` joins as `prefix/name` for ustar headers only.
- **Types**: `0`/NUL file, `1` hard link, `2` symlink, `3`/`4` devices, `5` directory, `6` FIFO, `7` file, `D` directory
  with a listing (skipped), `S` old GNU sparse, `x`/`X` pax extended header, `g` global pax header, `L`/`K` GNU long name and
  link name, `V` volume label (skipped), `M` multi-volume (`ArchiveUnsupportedException`). Any other type is a regular file
  (POSIX). A regular file whose name ends in `/` is a directory. Types 1-6 have no content whatever their size field says.
- **pax**: records `length key=value\n` (the length counts itself). Global records apply to all later entries until
  replaced; an empty value removes a key. `GNU.sparse.*` records take effect only in an entry's own header. Used: `path`, `linkpath`, `size`, `uid`, `gid`, `uname`, `gname`, `mtime`,
  `atime`, `ctime` (decimal seconds with optional fraction, digits beyond 100 ns dropped). Other keys become `Extras`.
- **GNU**: `L`/`K` records, atime/ctime in the old header, and sparse files in every form: old GNU (`S`, map in the header
  and extension blocks), pax 0.0 (repeated `GNU.sparse.offset`/`numbytes`), 0.1 (`GNU.sparse.map`) and 1.0 (map in the
  first blocks of the data, `GNU.sparse.major=1`, `minor=0`). A sparse entry's `Size` is its real size,
  `StoredSize` the bytes in the archive; its stream reads zeros for holes and, over a seekable source, seeks. Regions must be
  in order, inside the real size, and add up to the stored size. Extraction leaves holes as holes.
- **End**: a zero block ends the archive (one is enough; the rest is ignored). End of input exactly between entries with
  no zero block is `IsTruncated` unless `RequireEndOfArchive = false`; `IgnoreZeroBlocks` reads concatenated archives.
- Every length is validated before it is used: sizes against the stream length (seekable) or while skipping,
  pax and long-name sizes against `MaxExtendedHeaderSize`, region counts against `MaxSparseRegions`, times against years 1-9999,
  all arithmetic overflow-checked.

### Writing (byte-exact)

`TarWriter` writes `Pax` (default) or `Ustar`. For every entry, in this order: an optional pax extended header, the header, the
content padded with zeros to a multiple of 512. At the end: two zero blocks, then zeros to a multiple of `RecordSize`
(default 10240; 512 for none).

Header fields, all fixed width:

| Field | Written |
|---|---|
| name | UTF-8; directories get a trailing `/`. At most 100 bytes of ASCII; otherwise see below |
| mode | 7 octal digits + NUL of `Mode & 0xFFF`; default 0644 (directory 0755, symlink 0777) |
| uid, gid | 7 octal digits + NUL; above 2,097,151: field 0 and a pax record (ustar: error) |
| size | 11 octal digits + NUL, files only (0 for everything else); above 8,589,934,591: field 0 and pax `size` |
| mtime | 11 octal digits + NUL of whole seconds (floor); missing: 0. A fraction, a negative time or one beyond the field adds pax `mtime` (ustar: fraction dropped, out of range is an error) |
| chksum | 6 octal digits, NUL, space, computed with the field as 8 spaces |
| typeflag | `0` `5` `2` `1` `3` `4` `6` |
| linkname | link target, at most 100 ASCII bytes, else pax `linkpath` (ustar: error) |
| magic, version | `ustar\0`, `00` |
| uname, gname | at most 31 ASCII bytes, else pax `uname`/`gname` (ustar: error); empty when unset |
| devmajor, devminor | 7 octal digits + NUL; 0 for non-devices |
| prefix | ustar only: a name over 100 bytes is split at the leftmost `/` that leaves at most 100 bytes in `name`; the prefix must be at most 155 bytes, else error |

With `Pax`, a name over 100 bytes or with non-ASCII characters goes to pax `path` and the name field holds its first
100 bytes (cut at a character boundary). `atime`/`ctime` are written as pax records when the entry has them.
`Extras` are written as pax records (keys that the writer models itself, `charset` and `hdrcharset` are skipped; empty values are skipped).
Records are sorted by key in ordinal order and each is `length key=value\n`. The extended header is an entry named
`././@PaxHeader`, type `x`, mode 0000644, uid, gid and mtime 0, empty owner names, magic `ustar\0` `00`, zero device numbers.

Nothing host-dependent is written: no process id, clock, user database or locale. Output depends only on the entries and
the options; the hash matrix entries `tar-write/*`, `tar-zst/*`, `tar-lz4/*` and `tar-read/*` check it across platforms.

### The builder

`Archive.Create(...).Add(path)` records entries in call order; a directory is its own entry followed by its children
sorted by name (ordinal, UTF-16 code units), depth first. Times come from the file system (100 ns), modes from the file
(`0644`/`0755` where the platform has none), uid and gid are 0 with no names (not readable from managed code), symbolic links are
stored as links (`FollowSymlinks` stores what they lead to, with its size, times and mode; a link that leads nowhere is
`FileNotFoundException`; a followed link that leads to a directory containing one the walk is inside, itself included, is
`InvalidOperationException`, as is nesting deeper than 128 levels; a directory reached by two links is added under each). A FIFO or block device is refused (`ArchiveUnsupportedException`) without being opened, and so is a
character device found inside a directory, and a socket (`IOException`); one named to `Add` itself is stored as an empty file. Windows and
browser-wasm have no such files to detect. `Normalize = true` sorts all entries by
name (stable, ordinal), sets the time to `NormalizedTime` (default the epoch), owners to 0 with no names, drops access and
change times, and sets modes to 0755 (directories, and files with any execute bit) or 0644 (symbolic links 0777), so equal
trees give equal bytes. Compression: Zstandard level 3 with a content checksum, LZ4 level 1; `CompressionLevel` overrides.
Single-threaded, so the bytes do not depend on the machine.

## Single compressed files

A `.gz`, `.bz2`, `.zst` or `.lz4` file (any compressed stream the detector finds no container in) is an archive of one regular file,
`ArchiveFormat.SingleStream`, with `Archive.Compression` saying which codec. The entry's name is the gzip header's FNAME when it
has one (ISO 8859-1, as RFC 1952 2.3.1 says), otherwise the archive's file name without its `.gz`/`.bz2`/`.zst`/`.zstd`/`.lz4`/`.xz`/`.lz`
extension, otherwise `data`. The gzip MTIME, when not zero, is the entry's modification time. `Size` is 0: the content's length
is not known before it has been read (it is limited and metered like every compressed archive). Writing takes exactly one file
entry (`ArchiveUnsupportedException` for a second entry or for anything but a regular file); gzip stores the entry's base name as FNAME (ISO 8859-1; left out when it has characters above U+00FF) and its modification time
as MTIME, the other formats store no name. `Archive.Create("a.txt.zst")` and `ArchiveCreateOptions { Format = SingleStream, Compression = ... }`
produce them. `.tar.gz`/`.tgz` is a tar inside gzip, like `.tar.zst`.

## Zip

`ZipReader`/`ZipWriter` (namespace `RecursiveAI.OneArchive.Zip`), with `ZipEntry` carrying every header field. Section numbers
are those of PKWARE's APPNOTE 6.3.10; its text is not reproduced here.

### Reading

- **Two modes.** A stream that can seek is read through the central directory (4.3.12), which is authoritative; any other stream
  (or `ZipReaderOptions.ForceStreaming`) is read forward through the local headers (4.3.7), and the central directory is never
  read. Entries read forward have no comment, no Unix mode and no link kind (those live in the central directory), so a symbolic
  link arrives as a regular file holding its target and permissions are the extractor's defaults. `ArchiveComment` is only
  known in directory mode.
- **Finding the directory.** The end record (4.3.16) is searched in the last 22 + 65535 bytes, from the end; a candidate whose
  comment length ends exactly at the end of the data wins, else the nearest candidate whose comment fits. The zip64 locator
  (4.3.15) right before it and the zip64 end record (4.3.14) it points to (or the one just before the locator) replace the
  end record's values; a `0xFFFF` disk number or `0xFFFFFFFF` size or offset without them is an error. Disk numbers other than 0 are
  `ArchiveUnsupportedException` (spanned archives). Data before the archive (a self-extractor stub) is allowed: when the
  directory is not at the stored offset but is at the offset shifted by the difference to the end record, every offset is shifted.
  The data in front must not hold a local header whose entry reaches over the end record found (and, with bit 3 and no size in
  the header, has no later signature before the archive): that end record is then the content of a zip stored inside an archive
  that lost its own directory, and it is refused as truncated.
- **Entry count.** Every record of the directory is read, whatever the end record counts. A record beyond the count is an error
  when there is a zip64 end record or the record lies outside the stated directory size. Without zip64 the count has 16 bits, so
  the number of records may exceed it by a multiple of 65536 (writers that wrap it); any other difference is an error. A count of
  0xFFFF with no zip64 record is read as a count.
- **Checks before any entry is handed out** (all `CompressionFormatException` unless noted): the entry count is at most
  `ArchiveLimits.MaxEntryCount` (`CompressionLimitException`) and at most directory size / 46; the directory is at most
  `ZipReaderOptions.MaxCentralDirectorySize` (default 128 MiB, `CompressionLimitException`); every entry's local header lies
  before the directory; no two entries share a local header offset; the entry's compressed size fits between its local header
  and the next entry (or the directory). Together these make overlapping entries - one stored blob claimed by many names,
  data running into the next entry - impossible, so the total compressed bytes read never exceed the file's size.
- **Lazy directory** (`ZipReaderOptions.LazyDirectory`, default off; also reachable through `ArchiveOpenOptions.Zip`): the same
  checks, the same entries in the same order, but the directory is read from the stream as entries are asked for and never
  held. See `zip.md`.
- **Opening an entry** reads its local header and requires it to agree with the directory: same method, same name bytes, same
  encryption flag, and (when bit 3 is clear) the same sizes and CRC-32 where the local header states them. The data must end
  before the entry's boundary. A stored entry's compressed size must equal its size.
- **Content** is delivered through a stream that decodes on the fly and checks, at the last byte: the decoder consumed exactly the
  compressed size (deflate: the stream ends there; zstd: one or more frames fill it), the output is exactly the declared size
  (more output is detected one byte past it, never buffered), and the CRC-32 matches (`ZipReaderOptions.VerifyChecksum`, default on).
  Every byte is metered against `MaxExpansionRatio` (compressed bytes read versus bytes produced, whole archive, checked after
  32 MiB) and `MaxTotalSize`. Entry streams are forward-only.
- **Forward-only and data descriptors.** With bit 3 set, deflate and zstd entries are self-terminating, so the decoder finds the
  end and the descriptor (4.3.9) follows; the reader tries the four layouts (with or without the signature, 4- or 8-byte sizes, the
  one implied by a zip64 field in the local header first) and accepts the one whose CRC-32 and sizes equal what it decoded.
  `ZipEntry.IsSizeKnown` is false for such entries and `Size` is 0; the declared total limit cannot see them, so produced bytes are
  counted against `MaxTotalSize` as they are read. A stored entry with bit 3 is read only if its local header carries the size
  (our writer does this); otherwise it is `ArchiveUnsupportedException` (open a seekable stream instead). An entry the reader
  cannot decode but whose compressed size is known is skipped.
- **Names.** Bit 11 set: UTF-8. Otherwise the Info-ZIP Unicode Path field (0x7075, version 1) when its CRC-32 equals the CRC-32 of the
  stored name, otherwise IBM code page 437 (4.4.17), or `ZipReaderOptions.LegacyNameEncoding`. Entry
  comments likewise take the Info-ZIP Unicode Comment field (0x6375, 4.6.8) when its CRC-32 matches the stored comment.
  Names are returned as stored apart from a trailing `/` or `\`, which makes the entry a directory and is removed; `\` separates components for the extractor's safety
  rules (zip written on Windows). The archive comment takes UTF-8 when valid, else the legacy encoding.
- **Kind and mode.** Host system 3 (Unix) or 19: the high 16 bits of the external attributes are `st_mode`; the type bits give symlink,
  directory, device or FIFO (a socket is reported as FIFO), the low 12 bits the mode. Other hosts: DOS directory bit 0x10, no mode.
  A symbolic link's target is its data (UTF-8 when valid, else Latin-1), read when the directory is loaded, at most `4 * MaxPathLength` bytes.
- **Times.** NTFS field 0x000a (100 ns) wins over the extended timestamp 0x5455 (Unix seconds; modification, access, creation), which wins
  over the DOS date and time, read as UTC (the fields carry no zone); an impossible DOS value is no time.
- **Methods.** 0 store, 8 deflate, 9 deflate64 (raw stream, `Deflate64Decoder`, see `deflate64-decoder.md`), 12 bzip2 (read and written), 93 zstd (4.4.5). Anything else, and PKWARE strong encryption (bit 6), are listed and raise
  `ArchiveUnsupportedException` naming the method when opened. Encrypted entries (bit 0 or method 99) are described in `zip-encryption.md`. Zip64 extra fields (0x0001) hold exactly the values whose header field is
  saturated, in the order size, compressed size, offset, disk; a short field is an error.
- **Compressed layer.** For a zip inside a compressed stream (`Archive` over `.zip.gz` and the like), the reader reads the rest
  of the stream when it reaches the end of the entries, so the compression format's check values are verified.

### Writing (byte-exact)

Everything not listed is as APPNOTE says. The same entries and options give the same bytes on every platform; the clock is never read.

- **Layout**: for each entry a local header, the data, and for descriptor entries the descriptor; then the central directory, the zip64
  end record and locator if needed, and the end record. "Version made by" is `0x033F` (Unix, 6.3); "version needed" is 10 (store), 20
  (deflate, directories and descriptor entries), 21 (deflate64; at least 20 for directories and descriptor entries, as for deflate), 46 (bzip2), 63 (zstd and PPMd), at least 45 with zip64. An encrypted entry has the value of the method inside the encryption (WinZip AES document). Compression method per entry: `ZipWriterOptions.Method`
  (default deflate); directories, symbolic links and empty files are stored. Hard links, devices and FIFOs are
  `ArchiveUnsupportedException`. Deflate entries are raw Deflate at `Level` (default 6, 0-12, through `DeflateEncoderStream`); deflate64 entries are a raw Deflate64 stream at `Level` (default 6, 0-9; higher values mean 9; `Deflate64Stream`); bzip2 entries are one bzip2 stream at `Level` (default 9, values outside 1-9 are clamped; `BZip2Stream`); zstd entries are one frame at `Level` (default 3) with the content size and no frame checksum (the zip CRC-32
  covers the data).
- **Names**: UTF-8, bit 11 set when any byte is not ASCII (name or comment); directories get a trailing `/`. An empty name or NUL is an
  `ArgumentException`; names and comments are at most 65535 bytes.
- **Attributes**: external attributes = `(file type | mode) << 16 | (0x10 for directories)`; type is `0x8000` file, `0x4000` directory,
  `0xA000` symbolic link (whose data is its target, UTF-8); mode is the entry's, else 0644 (0755 directories, 0777 links).
- **Times**: DOS date and time are the entry's UTC time, `1980-01-01 00:00` when there is none or it is earlier, clamped to 2107-12-31 23:59:58.
  The extended timestamp field (0x5455) is written when the modification time fits 32 bits: flags then modification, access, change times
  (those that exist and fit) in the local header, modification time alone in the central directory. The NTFS field (0x000a, tag 1: modified,
  accessed, changed, missing ones taking the modification time) is written in both places when any time has a fractional second or does not fit 32 bits.
- **Extra field order**: zip64 (local header only when needed, see below), 0x5455, 0x000a, then the `ZipEntry.ExtraFields` the caller passed
  (except 0x0001, 0x5455, 0x000a, 0x6375, 0x7075 and 0x9901, which the writer owns). The central directory repeats them, with its own zip64 field first.
- **Local headers and descriptors**: `DataDescriptors.Auto` patches the local header with CRC-32 and sizes when the output can seek and uses
  descriptors (bit 3, signature, 4-byte sizes, or 8-byte with a zip64 field) when it cannot; `Always` and `Never` force it. Entries whose data is
  known up front (directories, links, empty files) never have descriptors. A stored entry with a descriptor still states its sizes in the local
  header so that forward-only readers can find its end; other methods write zero there. The output of `Always` is the same on every stream.
- **Zip64**: an entry with a declared size of 3.75 GiB (`0xF0000000`) or more, or any entry with `Zip64 = Always`, gets a 16-byte zip64 field in
  its local header (`0xFFFFFFFF` in the 32-bit size fields; the values in the field). The central directory gets a zip64 field only for the values that
  reach `0xFFFFFFFF` (size, compressed size, offset, in that order). The zip64 end record and locator are written when the count reaches 65535, the
  directory's size or offset reaches `0xFFFFFFFF`, or `Always`; the end record then holds `0xFFFF`/`0xFFFFFFFF` for values that do not fit and the real
  values otherwise. `Never` turns each of these into an `ArgumentException`. An entry that compresses to 4 GiB or more without a zip64 local field fails the same way.
- **Checks**: content must be exactly `Size` bytes (`ArgumentException`); a failed write marks the writer failed and `Dispose` does not finish it.

## Platforms

Everything except the file-system parts (`Archive.Extract`, `Archive.Create(path)`, `Add(path)`, opening a path) works with streams only,
including under browser-WASM. Symbolic links and permissions need a platform that has them; on others the extractor raises
`ArchiveUnsupportedException` for links and skips permissions.
