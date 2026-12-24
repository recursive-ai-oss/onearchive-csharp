# Changelog

All notable changes are listed here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and versions follow [Semantic Versioning](https://semver.org/).

## [Unreleased]

## [1.3.2] - 2026-12-24

Patch over 1.3.1 with one fix. No public API change, and compressed bytes are unchanged for every codec and level.

### Fixed

- **Compound files (.xls, .doc, .ppt, .msg) opened with `Recovery`:** a stream or storage whose name has a valid length but no closing null got extra characters at the end of its name, for example `Workbook` followed by a space, so looking it up by name failed. The name now ends at its stated length, as in 1.2.x, and the missing null is still reported in `Damage`. Affected: 1.3.0 and 1.3.1. Reading without `Recovery` refuses such files, as before.

### Changed

- As a result, when a file's name length wrongly leaves out the closing null, recovery again gives the name without its last character, as in 1.2.x, and reports it. 1.3.0 and 1.3.1 gave the whole name. A name whose length is invalid (0, odd or above 64), or 2, is still read up to its null.

## [1.3.1] - 2026-12-24

Security patch over 1.3.0. No public API change, and compressed bytes are unchanged for every codec and level. **Update if your program opens archives it did not make itself, or reads an entry again after an error.**

### Security

- **A damaged PPMd entry in a zip could crash the process** when a program read from the entry's stream again after the first error. The second read went on from a half-updated model and could touch memory outside it. A decoder that has failed now raises `CompressionFormatException` on every later read. Affected: 0.4.0-preview.1 to 1.3.0. Before you update: do not read from an entry's stream again after an exception.
- **Two calls at the same time on one decoder** could corrupt memory (Zstandard, PPMd) or never return (Brotli). The second call now raises `InvalidOperationException`. A decoder or stream is still for one thread at a time.
- **Disposing a stream while one of its reads or writes was still running** gave the stream's buffer back to the shared pool too early, so the late call could write into memory that another part of the program had since rented. The buffer now stays out of the pool. In cab and 7z the next entry could also be given the decoder that the late read was still using; it now gets its own.
- **Hard links in an archive got around `MaxTotalSize`.** Where extraction writes a copy for a hard link, the copies were not counted, so a 23 KB `.tar.gz` could fill 3 GB of disk. Copies now count. Parent folders that an archive only implies count towards `MaxEntryCount`. Affected: 0.2.0-preview.1 to 1.3.0.
- **Small files that took minutes or gigabytes to read** with default limits, in zip, 7z, cab, ISO and tar. Work and memory now follow the data actually decoded, or count towards the existing limits:
  - many small PPMd, LZMA, bzip2 or cab LZX entries that each claim a large model, table or window;
  - 7z files with a new encryption key for every folder, with very many folders, or with chained coders whose hidden middle data is large;
  - cabinets whose files make the reader decode the same data over and over, and cab or 7z folders that are damaged part of the way through;
  - ISO images whose directories overlap;
  - tar files with very large extended headers or sparse maps.

  Before you update: a lower `MaxPpmdMemorySize` (for example 16 MiB) and a lower `MaxEntryCount` in `ArchiveLimits` reduce the effect of the PPMd files.

### Newly refused

Ordinary archives are not affected. These raise a limit or format error where 1.3.0 read them; the limit errors can be avoided by raising the limit they name.

- Cabinets whose files are listed out of order in a way that goes back over a large folder many times (`MaxTotalSize`).
- 7z files whose folders chain two compression methods, from about 240 MB of content (`MaxTotalSize`). Usual combinations, such as a filter before LZMA2, or encryption, are not affected.
- 7z files with more folders than `MaxEntryCount`, or whose folders together need more key derivation than 16 keys at `MaxKeyDerivationPower`.
- tar files with more than about 256 MiB of extended headers and sparse maps, beyond the 2,048 bytes that are free for each entry (`MaxTotalSize`).
- Extractions whose hard-link copies pass `MaxTotalSize`, or that create more than `MaxEntryCount` implied folders.
- ISO images in which two directories share a sector.

### Changed

- When a cab or 7z folder is damaged part of the way through, files that start beyond the damage raise the folder's error at once instead of decoding the folder again. Files before the damage read as before, and a file that reaches into it still gives its good bytes first.
- Reading from a cab or 7z entry's stream after it was closed raises `ObjectDisposedException`. It used to go on reading.
- The raw PPMd models (`PpmdHModel`, `PpmdIModel`) raise `InvalidOperationException` for calls out of order, such as encoding after the end marker without `Reset`.

## [1.3.0] - 2026-12-23

Minor release over 1.2.2. The public API only gains members. Compressed bytes are unchanged for every codec and level, apart from the fixes listed under "Output that differs from 1.2.x". Several threads can now compress 7z, xz and LZMA2, and the default window limit for archives is higher.

### Security

- On Windows, with default options, an archive could leave a symbolic link that leads outside the target folder. Windows drops dots and spaces at the end of a name in most file calls but keeps them when it creates a link, so the link that was created was not the one that had been checked. Trailing dots and spaces are now removed from every component of entry names and link targets before anything is checked or created, and a component of only dots and spaces is refused. Linux and macOS were not affected.

### Changed

- Writing with an empty password (`""` or an empty array) now throws `ArgumentException` instead of writing an archive without encryption. Pass null to write without encryption. This applies to zip, 7z and `Archive.Create`.
- `ArchiveLimits.DefaultMaxWindowSize` is 128 MiB (was 8 MiB), so archives made with zstd levels 20-22, xz presets 7-9 or large brotli windows open with default limits. Memory grows with the data decoded, not with the size a header claims. Set `MaxWindowSize` to keep the old bound.
- Zero bytes after the last gzip member are accepted as padding by `GZip`, `DeflateDecoder` and `DeflateCodecStream`, as the archive readers already did.
- Writers no longer drop content without an error. Content given with a folder, link, device, pipe or a file of `Size` 0, content longer than a compound-file stream's `Size`, and a cpio entry named `TRAILER!!!` throw `ArgumentException`. Empty content, and a symbolic link's own target, are still accepted. A zip read forward-only and a compressed single file can report `Size` 0 because the length is not known yet: to copy such an entry, read its content first and set `Size`.
- `SevenZipWriter` writes `SevenZipEntry.Attributes`, so rewriting a 7z keeps them.
- `Archive.Create` refuses pipes, sockets and devices found while adding files, and, with `FollowSymlinks`, links whose target does not exist. A pipe used to block forever.
- `SevenZipReader.Items` applies the path length and depth limits.
- Extraction leaves the mode and times of folders that already exist unchanged, unless it overwrites. `Existing = Skip` also skips when a file is in the way of a folder or the reverse.
- A zip whose end record does not match the number of entries in its directory is refused, so no entry is hidden. Archives of more than 65,535 entries without zip64 records, whose 16-bit count wrapped, are read in full.
- cpio and ar names that are not UTF-8 are read as ISO 8859-1 instead of with replacement characters.
- ar symbol and name tables count towards the entry limit, and a bare `__.SYMDEF` member is a symbol table, not a file.
- A cabinet whose file order would force a large amount of repeated decoding is held to `MaxTotalSize`.
- tar global records, and the pax headers before one entry, are together held to `MaxExtendedHeaderSize`. Sparse-file records take effect only from an entry's own header.
- `TarEntry.HeaderSize` is the size in the header itself, and `RarEntry.Blake2sp` is null when the entry has no such hash.
- Compound files are written with zero in the fields [MS-CFB] requires to be zero, so a stream no longer carries a modification time.
- Encrypted 7z content is checked even with `VerifyChecksum = false`, and a damaged link target in a 7z is an error.
- Following links into very deep folder trees counts the depth towards the limit on link steps.

### Output that differs from 1.2.x

The compressed bytes of every codec and level are the same as in 1.2.x, as the [stability promise](docs/guide.md#stability) says, except where 1.2.x broke a rule of its own or of the format. A test now compares every codec and level with hashes made by 1.2.2.

- **LZMA and lzip, only for input over 1 MiB written in several pieces, presets 1-9** (`.lzma`, `.lz`, 7z and zip entries that use LZMA; also `.lz` and `.tar.lz` files over 1 MiB made by `Archive.Create`): the bytes depended on how the input was split into writes, which must never matter. They are now the bytes a single write has always given; the difference is a few bytes to a few hundred. Single writes, xz and LZMA2 are unchanged.
- **7z with Zstandard:** entries carry the method ID `04F71101`, which other tools recognise. 1.3.0 reads both IDs, but **1.2.2 and older cannot read Zstandard 7z files written by 1.3.0.** The compressed data is unchanged.
- **7z entries with `SevenZipEntry.Attributes` or `CreationTime` set:** the values are written; they used to be ignored.
- **zip:** raw-copied entries with no `VersionNeeded` state the version APPNOTE gives for their method (63 for LZMA and xz) and at least 20 with traditional encryption.
- **cpio and ar:** cpio inode numbers when only some entries set one, which could repeat; ar names that contain `/`.
- **Compound files:** the fields [MS-CFB] requires to be zero are zero.

### Added

- 7z, xz and LZMA2 compress on several threads: set `Workers` on `SevenZipWriterOptions`, `XzCompressionOptions` or `LzmaOptions` (0 means one per processor, within half of the available memory). Any value other than 1 splits the data into jobs, so the output differs from the single-threaded default and is a little larger, and it is the same for every such value. 7z and LZMA2 use 4 MiB jobs for dictionaries up to 1 MiB and 12 MiB jobs above, and each job can match into the end of the one before: inputs of tens of MB use several threads, and 7z files in our measurements grew by less than 1%. A dictionary much larger than a job gains little with threads on. xz cuts independent blocks of three dictionaries, between 1 and 48 MiB (24 MiB at the default preset 6): files were under 1% larger at presets 6 and 9 and under 2% at preset 1, and at most as many threads work as there are blocks, so a 50 MB input at preset 6 uses two or three. `JobSize` and `BlockSize` set the split. Fixes #2.
- `ArchiveCreateOptions.Xz` sets the xz options of `.tar.xz` and `.xz`.
- `Archive.CanOpen` tells whether a file or stream is an archive the library reads, without an exception.
- `ArchiveReader.GetNextEntry` and `OpenEntryStream` take a `CancellationToken`.
- `CompoundFileReaderOptions.CutAtMaxDepth` reads a compound file nested deeper than the limit down to the limit and reports the cut (`CfbDamageKind.DepthCut`).
- `ArEntry.NameBytes`, `CpioEntry.NameBytes`, `CpioEntry.LinkTargetBytes` and `IsoEntry.NameBytes` hold names that are not UTF-8, and rewriting keeps them.

### Fixed

- **Extraction and creation**
  - A cancelled `Archive.Extract` removes the file it was writing.
  - `FollowSymlinks` failed with "changed size", and link cycles were followed down to the depth limit.
  - On Windows, links to folders are created as folder links, and link targets with `/` work. Links that lead off the target's volume stay file links.
  - After a failed write, disposing an archive writer no longer hides the first exception behind a second one.
  - `Archive.Extract` reports the error that stopped it, not a later one from finishing up, and skips modification times the file system cannot hold.
  - `Archive.Create` deletes its file when closing the compressed stream fails; it used to leave a cut-off file.
- **zip**
  - A zip cut before its directory was read as a zip stored inside it.
  - A damaged compressed layer around a zip (such as `.zip.gz`) went unnoticed.
  - Recovery returns entries whose data is whole behind a damaged data descriptor or a wrong extra-field length, and reports the damage.
  - Recovery skips a false local header that claims more than the size limit, and a damaged name length no longer takes the next entry with it.
  - Recovery no longer takes time quadratic in the file size on data with many false Deflate or Zstandard entries.
  - The Unicode comment field is read, and undefined AES settings are refused.
- **7z:** a wrong password on a stored folder could yield wrong content; `CreationTime` was not written; header properties longer than their content are refused; exceeded limits are reported as limits; the writer no longer keeps every finished folder's compressor in memory.
- **tar, cpio, ar, ISO, cab, RAR**
  - Synchronous GNU ar writes over 16 MiB failed; ar names `/12` (BSD) and `d/f` (GNU) were written wrongly.
  - tar: removing a global record, and an archive that holds only a global header.
  - cpio inode numbers could repeat.
  - cab checksums that cover the reserved data were refused.
  - ISO block sizes that disagree, and continuation areas that cross a sector, are format errors.
  - RAR reported the wrong error after a bad volume, and called foreign files truncated.
- **Compound files:** recovery reads names without a terminator whole.
- **Codecs**
  - LZMA and lzip bytes no longer depend on how the input is split into writes.
  - Raw deflate, zlib, Deflate64, gzip and bzip2 streams treat data after the end the same way however it arrives.
  - Empty input is reported as incomplete by LZMA, LZMA2, xz and lzip.
  - LZMA dictionaries near 4 GiB decode when the limit allows; `LzipEncoder.EncodeDictionarySize` never returns less than 4 KiB.
  - The brotli decoder no longer reserves memory from a length the data claims.
  - A negative `MaxOutputSize` throws `ArgumentOutOfRangeException` in every codec, and PPMd accepts output of exactly the limit.
  - `Crc` `Combine` accepts lengths up to 2^60.
  - zstd dictionary training no longer wraps an error from a worker thread in `AggregateException`.
  - `ZstdDictionaryBuilder` keeps the ID of a dictionary you pass in.
  - LZMA, xz and lzip streams report error offsets from the start of the input.
  - If a thread cannot be started, multithreaded zstd compression waits for the running ones before it fails; they could go on reading the input.
  - Padding after LZ4 legacy frames is accepted.

## [1.2.2] - 2026-12-22

Patch over 1.2.1: no public API change, and compressed bytes are unchanged for every codec and level. Extraction is stricter about symbolic links (see Security and Changed).

### Security

- Extraction with `AllowWriteThroughSymlinks = true` could write outside the target folder. A symbolic link created through another link from the same archive was checked by its name in the archive instead of where it was created, so a chain of links could send a later entry outside the target. Every parent folder and link is now resolved on disk, entries are created only at paths inside the target that pass through no link, and a `Safe` link is checked from the folder it is really created in, after following the links already there. Write-through follows only links that lead to a folder inside the target, unless `Symlinks = LinkPolicy.Unsafe`. Extraction with the default options was not affected by this.
- On Windows, extraction could create empty folders outside the target folder when a name component after the first held a drive (for example `a/C:/x/f`), with default options. A `:` in any name component is now refused on Windows (`invalid-name`), and in a symbolic link's target (`link-escape`).

### Changed

- With default options, a new symbolic link whose target leads outside the target folder through a link already in that folder is refused (`link-escape`). So is a `Safe` link that, after the last entry, leads outside through links: it is removed and the extraction fails.
- Following links on disk is bounded for the whole extraction; an archive that needs more raises `CompressionLimitException` with `LimitName` `LinkResolutionSteps`. A link that resolves to a path too long to check is refused.
- On Windows, names with a `:` (which 1.2.1 wrote as alternate data streams) are refused.

### Fixed

- A hard link entry naming its own target (for example `f`, then a hard link `f` -> `f`) with `Existing = Overwrite` deleted the extracted file and then failed. It now keeps the file.
- Reading a compressed tar or single compressed file entry by entry now verifies the compression format's check values at the end of the archive; before, a damaged .tar.gz/.tar.zst/... could read without an error.
- Zero bytes after a compressed tar or single compressed file (gzip, zstd, lz4, bzip2, lzip) are now accepted as padding, by the readers and by `Archive.Extract`, which refused them in 1.2.1. `bsdtar` pads piped output this way. Any other trailing bytes are still refused.
- `Deflate.Decompress`, `ZLib.Decompress` and `GZip.Decompress` never returned when `MaxOutputSize` was 0 and the input produced output. They now throw `CompressionLimitException`, as the streaming decoder does.

## [1.2.1] - 2026-12-21

Patch over 1.2.0: no public API change, and compressed bytes are unchanged for every codec and level.

### Fixed

- Writing deflated zip entries no longer allocates about 1.3 MB per entry (fixes #1). A `ZipWriter` now keeps one deflate encoder for all its entries and sizes its buffers from the first entry's size, so a small entry costs a few KB and a spreadsheet-sized archive of six small entries allocates about 0.5 MB instead of about 8 MB. The first entry of each writer still allocates the encoder's match tables (about 0.3 MB at the default level). A declared size that turns out too small never changes the output: the encoder's buffers grow, and the bytes are the same as without the hint.

## [1.2.0] - 2026-11-06

Additive over 1.1.1: no public API was removed or changed, and compressed bytes are unchanged for every codec and level. Zip archives change only in the local headers of zip64 entries whose sizes follow in a data descriptor, and in raw-copied entries written without a "version needed to extract" (see Fixed).

### Added

- Zip raw entry copy, for callers that carry untouched parts from one archive to another without decompressing and recompressing them: `ZipReader.OpenRawEntryStream(ZipEntry)` returns an entry's stored bytes (compressed data plus any ZipCrypto header or WinZip AES salt, verifier and authentication code) with no decoding, decryption or CRC check, in seekable, `LazyDirectory` and forward-only modes (forward-only needs the sizes in the local header and otherwise raises `ArchiveUnsupportedException`); `ZipWriter.WriteRawEntry` / `WriteRawEntryAsync` with `ZipRawEntry` (and `ZipRawEntry.FromEntry`) write an entry from a header and such a stream, rewriting zip64 fields, dropping stale alignment padding and checking that the stream holds exactly the declared compressed size. `ZipEntry` gained `RawComment`, `DosTime`, `DosDate` and `UncompressedSize`. See `docs/zip.md`.
- The `zip-raw-copy` fuzz target.

### Fixed

- A raw-copied zip entry whose `ZipRawEntry.VersionNeeded` was not set got "version needed to extract" 0, which some readers treat as damage. `VersionNeeded` is now `ushort?`: null (the default) picks the value from the method as the ordinary writer does (10 stored, 20 deflate, at least 20 for directories), and an explicit value is still written as given.
- Zip64 local headers of entries whose sizes follow in a data descriptor now carry zero sizes instead of 0xFFFFFFFF (APPNOTE 4.4.4); Excel refuses the latter. The zip64 extra field stays, with zeroed sizes, and the descriptor still holds 8-byte sizes.
- A disposed `ZipReader` no longer keeps its central directory alive, so an `Archive.EnumerateEntries()` sequence held after the loop does not pin it.
- Documentation: `Archive.EnumerateEntries()` keeps memory flat for a zip only with `LazyDirectory` (the 1.1.1 note read as if it did on its own).

### Changed

- The SDK pin in `global.json` is 10.0.403 (a runtime patch level that AOT restore needs).

## [1.1.1] - 2026-10-31

Additive over 1.1.0; compressed bytes are unchanged for every codec and level.

### Added

- `Archive.EnumerateEntries()`: lists entries one at a time without keeping them, so memory stays flat on archives with millions of entries (`Archive.Entries` builds a list and grows with the count; its documentation now says so). The large-archive example in `docs/archive.md` uses it.
- Extraction of a damaged compound file (opened with `Recovery`): `ArchiveExtractOptions.DamagedEntries` (`DamagedEntryPolicy.Extract`, `Skip`, `Fail`) and `OnDamagedEntry`, and `ArchiveExtractResult.EntriesDamaged` and `DamagedEntryNames`. The default still writes the shortened streams, as in 1.1.0, but the result now reports them.
- `CompressionLimitException(format, limitName, limit, total, runningTotal)` for limits checked against a running total.

### Fixed

- The `MaxTotalSize` message no longer reads as if the archive needs the reported number: it says the total reached that value when it passed the limit. The exception type and its properties are unchanged.
- README and docs: status line, when the speed rows were measured, and a stale "stay preview" remark on zstd levels 16 to 22.

## [1.1.0] - 2026-10-31

Additive over 1.0.0: no public API was removed or changed, and compressed bytes are unchanged for every codec and level. Every new mode is off by default.

### Added

- `ArchiveLimits.LargeArchive` (4,000,000 entries, 256 GiB declared size, every other limit at its default) and a "Large archives" section in `docs/archive.md`: with `ZipReaderOptions.LazyDirectory` a million-entry mail export opens, lists and extracts. The defaults are unchanged.
- Zip lazy central directory (`ZipReaderOptions.LazyDirectory`, also through `ArchiveOpenOptions.Zip`): a seekable zip is enumerated record by record without holding the directory, so memory no longer grows with the entry count (a million-entry archive: 630 MiB held by the default reader, under 1 MiB by the lazy one), and `OpenEntryStream(entry)` seeks to any entry the reader returned earlier. The directory is validated before the first entry, with the same overlap and shared-header checks and the same errors; `MaxCentralDirectorySize` does not apply, and a symbolic link's target is read when its entry is handed out. Off by default; the default mode is unchanged. The `zip-read-lazy` fuzz target covers it.
- Compound file recovery mode (`CompoundFileReaderOptions.Recovery`, `MaxRecoveryBytes`; `CompoundFileReader.Damage`, `IsRecovered`; `CfbDamage`, `CfbDamageKind`; `CfbEntry.IsDamaged`, `DeclaredSize`), also reachable through `ArchiveOpenOptions.CompoundFile`. A file the strict reader refuses is opened anyway when it can be: a cut-short file, FAT/DIFAT/mini FAT entries that point outside the file, chains that loop or end early, a lost directory start, bad directory entries and links (unreachable entries are attached to the root), header fields that disagree with the file. Streams that cannot be followed to their declared size are shortened and flagged; every problem is listed in `Damage`. Off by default; reading is unchanged without it, and a file that passes the strict checks reads the same either way. The `cfb-recover` fuzz target covers it.

### Changed

- Extraction no longer remembers every extracted file: only formats that can carry hard links (tar, RAR, cpio) keep file paths, the checked-directory cache is capped, and directories without permissions or times to restore are not queued. Extracting a million-entry zip went from 312 MiB held (369 MiB peak working set) to under 1 MiB held (94 MiB, the runtime's baseline). No safety check changed.

## [1.0.0] - 2026-10-31

The first stable release. Both packages leave preview: `[Experimental]` is removed from every public type, so the `ONECOMPRESS001`-`ONECOMPRESS010` and `ONEARCHIVE001` diagnostics no longer exist and the `NoWarn` entries that opted in can be deleted. From 1.0 the API follows semantic versioning and compressed bytes per codec and level are stable within 1.x (README, Stability). The README speed tables are remeasured against the fastest managed .NET libraries on an AMD Ryzen 9 7950X3D and an Apple M2; the two rows still below the 0.87 bar are marked there.

### Added

- Zip recovery mode (`ZipReaderOptions.Recovery`, `MaxRecoveryBytes`, `ZipReader.Damage`, `ZipDamage`, `ZipDamageKind`): resynchronises on the next local header after garbage or a damaged header, falls back to the local headers when the end record or central directory is missing or inconsistent, and reports skipped ranges and damaged or truncated entries. Off by default; reading is unchanged without it. The `zip-recover` fuzz target covers it.
- Documentation: a README on the family shape with compiled snippets, a docs index with one page per codec family and container, package readmes, `THIRD-PARTY-NOTICES.md`, and XML documentation on every public member. Package validation against 0.7.0-preview.1 runs on every pack.
- `bench/Managed`: size-matched comparison rows (a row is met when some level of ours is within +1% of the library's size at no less than 0.87 of its speed), small-payload dictionary rows and checksum rows.

### Fixed

- LZMA2: `Lzma2Encoder.Flush` with a binary-tree match finder could write a stream that decoded to different bytes; fixed.

### Changed

These speed-ups change compressed bytes at the levels listed (sizes stay within the bar's +1% of the managed libraries; bytes remain identical on every platform and thread count). Other levels write the same bytes as 0.7.0-preview.1.

- Zstandard: faster levels 1-4 (leaner match loops, one-read code tables, search state computed once per block); levels 3-9 (shallower search at 7 and 9, faster greedy level 5, one cut per block with long-distance matching, cheaper block cuts); levels 13-18 (insert-only tree walk, thinner insertions, prefetching in the optimal parser, shallower dense tail at 13, wider at 18); and levels 1-4 with a dictionary, which probe the dictionary at every second or fourth position since the last match and extend matches backward. Compression with a dictionary on small payloads (game snapshot data) is considerably faster. The decoder loops are compiled fully optimized on first use.
- LZMA and xz: faster hash-chain encoder with identical bytes for the same search (batched position insertion, bucket prefetch, branch-free bit coding, wider match compares). Preset 0 uses the 4-byte hash chain, presets 0 and 1 skip the look-ahead for matches of 3 and 4 bytes or more, and preset 2 searches 12 candidates, so bytes at presets 0-2 differ (preset 1 was later retuned again, see below).
- Brotli: faster decode (UTF-8 context table, wider root table, fewer refills). Quality 3 is a four-way greedy parse, quality 4 a single-block-type lazy parse, qualities 1 and 2 are retuned, and qualities 10 and 11 price literals in UTF-8 context, skip the dictionary search under a long tree match, and use finer block splitting (four refinement passes at 11), so bytes at q1-q4, q10 and q11 differ.
- xz/LZMA preset 1 searches less and takes 3-byte matches at once: faster, output differs at preset 1 only.
- LZ4: decoding with a dictionary reads the dictionary in place, keeps its history between blocks and copies short pieces exactly, which makes dictionary decode of small blocks about as fast as the fastest managed library. Compressed bytes are unchanged.
- Timestamps in ar, cpio and ISO 9660 headers that cannot be represented are reported as unknown (null) instead of throwing, found by fuzzing.
- Benchmarks time every candidate in fully optimized code from the first call.

## [0.7.0-preview.1] - 2026-10-29

Everything is still preview and carries `[Experimental]`. No codec changed since 0.5.1-preview.1, so the README measurements stand. Version 0.6 is reserved for RAR compressed entries.

### Added

- Microsoft compound file writer (`CompoundFileWriter`, `CompoundFileWriterOptions`): versions 3 and 4, FAT, DIFAT, mini stream, red-black directory trees, CLSIDs, state bits and times, reachable as `Archive.Create("x.cfb")` (`docs/cfb.md`).

## [0.5.1-preview.1] - 2026-10-29

Everything is still preview and carries `[Experimental]`. The README has the new measurements from both machines.

### Changed

- Deflate, zlib and gzip: faster one-shot and streaming compression at levels 1-9. The greedy and lazy parsers no longer store literals and the block writer emits literal runs straight from the input (identical bytes by itself); levels 1-3 and 5-9 use shallower hash-chain searches (level 1 enters fewer positions of long matches, levels 6-9 also give up on the lazy look-ahead sooner), so their compressed bytes differ from 0.5 while staying within 1% of libdeflate's size. Levels 0, 4 and 10-12 and Deflate64 are unchanged.
- Zstandard: levels 5-9 (and 6-8 for sources of 128-256 KiB) enter only every fourth position that a long match skips over into the match table, which saves writes to a table far larger than the cache. Compressed bytes change, within 0.2% in size, and stay identical on every platform.
- LZ4: faster high-compression levels (3-12) through a tighter search, and a lazy level 2 that is within 0.2% of the `lz4` tool's size (it was +2.2%). Levels 3-9 search deeper where no match is known yet and only briefly for a longer match one or two bytes later, and take a match of 64 bytes or more without looking further; this makes them 8-19% faster at about the same size. Levels 2-9 are retuned, so their compressed bytes differ from 0.5 while staying within 1% of the tool's size; levels 1 and 10-12 are unchanged.
- Zstandard: levels 1-2 compress 3-11% faster (most on text), with identical output.
- Zstandard dictionary training: COVER and fast-COVER training is 3-9 times faster and uses 4-12 times less memory (a 1024 x 8 KiB sample set trains in under a second in under 100 MiB, from 6.6 s and 1.2 GiB). D-mers are counted once per size and the parameter search is guided; sets up to 256 KiB are searched exhaustively. The new `SearchMode` option selects the search. Trained dictionaries differ from 0.5 (still identical on every platform and thread count) and compress held-out game data within about 1% of the previous ones and of `zstd --train` (the worst case is +1.2% against the tool, at a 4 KiB dictionary).
- Zstandard: levels 10-15 compress 25-45% faster. Levels 10-12 search one step less deep than the `zstd` tool, so their bytes change (within 0.6% in size); levels 13-15 are unchanged.

### Added

- Microsoft compound file reader (`CompoundFileReader`, `ArchiveFormat.CompoundFile`): .doc, .xls, .ppt and .msg containers, versions 3 and 4, with strict validation and `Archive` support (`docs/cfb.md`).
- `bench/Managed`: compares each codec with the fastest managed .NET implementations (ZstdSharp, K4os, SharpCompress and others), reporting speed and size per row.
- `THIRD-PARTY-NOTICES.md`: an entry for the RFC 8878 code tables used by the Zstandard codec.

## [0.5.0-preview.1] - 2026-10-29

Everything is still preview and carries `[Experimental]`. The README has the new measurements from both machines.

### Changed

- Deflate64: a fast decode loop; decompression now runs at 2.0-2.6 times the speed of 7-Zip's on both machines.
- PPMd: encoding and decoding are 1.4-1.6 times faster, with identical output. Decoding now runs at 0.89-0.95 of 7-Zip's speed and encoding at 0.85-0.91.
- LZMA, LZMA2, xz and lzip: faster decoding (fewer unpredictable branches per symbol), with identical output.
- Brotli: faster encoding at qualities 0-5 (quality 0 is about 1.5 times as fast as in 0.4). Qualities 0-2 now find matches and emit symbols in one pass, so their compressed bytes differ from 0.4 while staying within 1% of the `brotli` tool's size; qualities 3-11 are unchanged.
- Zstandard: levels 1-4 compress 2-10% faster, with identical output.

### Fixed

- Zstandard: negative compression levels could write invalid frames on large inputs. A sequence whose state and extra bits filled the encoder's 64-bit bit container exactly was written twice, so the `zstd` tool and this library's decoder rejected the frame or decoded garbage. The same defect could in principle affect any level; it showed first at negative levels on the Silesia corpus. Frames that were valid are unchanged byte for byte.

## [0.4.0-preview.1] - 2026-10-29

Everything new here is preview and carries `[Experimental]`. The README has the measurements against the reference tools on both machines, misses included.

### Added

- PPMd (`ONECOMPRESS010`): variants H and I as `PpmdH`/`PpmdI`, encoders, decoders and `PpmdStream`, byte-identical to 7-Zip's output; zip method 98 and the 7z PPMD coder, read and write. The codec is ported from the public-domain reference sources (see `THIRD-PARTY-NOTICES.md`). Levels 8 and 9 use 128 and 256 MiB of model memory, as 7-Zip does on large inputs. New limit `ArchiveLimits.MaxPpmdMemorySize` (256 MiB). See `docs/ppmd.md`.
- ISO 9660 read and write, with Joliet and Rock Ridge (`docs/iso.md`).
- RAR 5 (read only): list and metadata, stored entries, multi-volume sets; compressed entries raise a typed error. RAR 4 archives and header-encrypted archives are also refused with a typed error.
- Codec registration for the archive layer: by default every codec is available, and an app that wants a smaller trimmed or NativeAOT binary sets the `RecursiveAI.OneArchive.AllCodecs` feature switch to false and registers only the codecs it uses with `ArchiveCodecs`. A missing codec raises `ArchiveUnsupportedException` naming the format, the method and the call to add. A `.tar.zst`-only NativeAOT app shrank from 3.82 to 3.07 MB, without the brotli dictionary (`docs/archive-codecs.md`).
- Benchmarks against the reference tools for brotli, bzip2 compress, Deflate64, LZX and PPMd.

### Changed

- Brotli: faster decoder (a fast command loop) and a much faster encoder at every quality: a bucketed match finder, a fused meta-block writer for qualities 0-5, smaller tables. Qualities 0-9 are still below the tool's speed (see the README). Compressed bytes at qualities 0-9 differ from 0.3, still identical on every platform.
- bzip2 encoder: about twice as fast (two-phase block sort, vector move-to-front, incremental table choice); on x64 it now runs at 1.11-1.14 of `bzip2`. Compressed bytes are unchanged.
- Deflate64 encoder: levels 5-9 use an optimal parse with block splitting, and levels 1-4 share one fast class; output is smaller at levels 4-9.
- Deflate64, bzip2, PPMd, AES and ZipCrypto entries in zip, and the 7z Deflate64, PPMd and AES-256 coders (including encrypted headers), are covered by interop tests with 7-Zip and Info-ZIP. AES needs `System.Security.Cryptography.Aes`, which the browser does not provide; there only ZipCrypto reading works.

### Not supported

- BCJ2 in 7z is listed but refused with a typed "unsupported method" error. Quantum cabinets and cabinets that span files are refused with a typed error.

## [0.3.0-preview.1] - 2026-10-28

Everything new here is preview and carries `[Experimental]`. The LZMA family meets the size target and is below the reference speed in some rows; the README has the measurements from both machines.

### Added

- Brotli (RFC 7932, `ONECOMPRESS008`): decoder with the built-in dictionary and transforms, and encoder at qualities 0-11 (windows 10-24), in three layers. Single streams `.br` and `.tar.br` in the archive layer, detected by file name (brotli streams have no magic number).
- bzip2 encoder at levels 1-9 (`ONECOMPRESS004`), zip method 12 writing, and `.bz2`/`.tar.bz2` writing.
- Deflate64 decoder and encoder (`ONECOMPRESS003`), `Deflate64Stream`, zip method 9 read and write, and the 7z Deflate64 coder.
- LZX decoder (`ONECOMPRESS009`) with verbatim, aligned and uncompressed blocks and call translation.
- 7z writing: solid and non-solid folders, LZMA2, LZMA, Copy, Deflate and Zstandard coders, the branch and delta filters, and encoded headers.
- cpio (newc, crc and odc) and ar (common, GNU and BSD) read and write.
- cab read: stored, MSZIP and LZX folders, every header field, checksums, and a typed error for spanned cabinets and Quantum.
- xz and lzip single streams: `.xz`, `.lz`, `.tar.xz` and `.tar.lz`, read and write.
- Encryption (`ONEARCHIVE001`): zip WinZip AES-128/192/256 (AE-1 and AE-2) read and write, traditional zip encryption read; 7z AES-256 read and write, with encrypted headers. `ZipReaderOptions.Password`, `ZipWriterOptions.Password`, `SevenZipReaderOptions.Password`, `SevenZipWriterOptions.Password`, and `Password` on `ArchiveOpenOptions` and `ArchiveCreateOptions`. A missing or wrong password is an `ArchivePasswordException`. AES needs `System.Security.Cryptography.Aes`, which the browser does not provide.

### Changed

- LZMA-family speed: decoder fast paths and match-finder prefetching. Deflate speed: a faster decoder loop and table build, and faster encoder levels 1-7. Deflate levels 2-4 now hash four bytes, so their output differs from 0.2 (still identical on every platform); other compressed bytes are unchanged.
- 7z reading: empty-stream vectors in the order the format defines, and coders without streams.

### Not supported

- PPMd (zip method 98, 7z PPMD) and BCJ2 are listed but refused with a typed "unsupported method" error.

## [0.2.0-preview.1] - 2026-10-28

Everything new here is preview and carries `[Experimental]`. Deflate, zlib and gzip meet the size target and are below the reference speed; the bzip2 decoder meets both. The README has the measurements.

### Added

- Deflate (RFC 1951), zlib (RFC 1950) and gzip (RFC 1952): decoder and encoder at levels 0-12 with strategies, preset dictionaries and flushes, in three layers (`ONECOMPRESS003`).
- bzip2 decoder: multi-stream and randomized blocks, with limits for hostile input (`ONECOMPRESS004`).
- LZMA and LZMA2 (`ONECOMPRESS005`), xz with CRC32, CRC64 and SHA-256 checks, the branch filters (x86, ARM, ARM-Thumb, ARM64, PowerPC, SPARC, IA-64, RISC-V) and Delta (`ONECOMPRESS006`), and lzip (`ONECOMPRESS007`): decoders and encoders at every preset.
- OneArchive (`ONEARCHIVE001`): `Archive.Open`, `Archive.Extract` and `Archive.Create`, with detection by content, extraction that never writes outside the target, and limits on size, ratio, entry count, path length and nesting.
  - tar: v7, ustar, pax and GNU (long names, sparse files), read and write.
  - zip: read and write with store, Deflate and Zstandard, zip64 and data descriptors; LZMA, xz and bzip2 entries read.
  - 7z: read, with Copy, Deflate, BZip2, LZMA, LZMA2, Delta, the branch filters and Zstandard, solid folders and encoded headers.
  - Single streams: gz, zst and lz4 (read and write) and bz2 (read), and tar inside them.
- `Lz4BlockEncoder`, a reusable block compressor, and a length-prefixed block form read back by `Lz4PrefixedBlock` (not an LZ4 frame). `Lz4Dictionary.Train`.
- `ZstdCompressionDictionary.ForDecompression` and `ToArray`, so one trained dictionary serves both directions.
- `ZstdCompressionOptions.SizeHint`: an estimate of a stream's length that sizes the window and tables without being written to the frame.

### Changed

- Zstandard encoder memory: a stream of unknown length no longer reserves its whole window and binary-tree tables up front (level 22 took 384 MiB for a 1 KiB frame, 640 MiB with a small dictionary; now 129 MiB), and a dictionary's search index is sized by the dictionary, not the source (4 KiB at level 22: 256 MiB, now under 1 MiB). Compressed bytes are unchanged.
- Zstandard and Deflate speed work; compressed bytes of Zstandard are unchanged.

### Not supported

- PPMd (zip method 98, 7z PPMD), BCJ2, Deflate64 and encryption are listed but refused with a typed "unsupported method" error.

## [0.1.0-preview.1] - 2026-10-28

First preview. Both codecs are preview and their public types carry `[Experimental]` (`ONECOMPRESS001` for Zstandard, `ONECOMPRESS002` for LZ4): compressed sizes are at or near the reference tools', and speed is still below them. The README has the measurements.

### Added

- Zstandard (RFC 8878): every level from -7 to 22, frames and skippable frames, dictionaries (raw and formatted), dictionary training, long-distance matching, multithreaded compression in fixed-size jobs (the same bytes at any thread count), and the seekable format. One-liners on `Zstd`; `ZstdEncoder`/`ZstdDecoder` over spans with `OperationStatus`, and `ZstdStream`; the parts beneath (FSE and Huffman tables, match finders, block writer) are public.
- LZ4 block and frame formats, fast and high-compression levels, with dictionaries and linked blocks, in the same three layers.
- Checksums: CRC32, CRC32C, CRC64, Adler-32 and xxHash64, with vector paths.
- Input is treated as untrusted: the Zstandard decoder caps the window it will allocate (8 MiB by default), malformed input is a typed error, and every decoder has a fuzz target.
- NativeAOT, trimming and browser WebAssembly are supported; output is byte-identical on every platform.

[Unreleased]: https://github.com/recursive-ai-oss/onearchive-csharp/compare/v1.3.2...HEAD
[1.3.2]: https://github.com/recursive-ai-oss/onearchive-csharp/releases/tag/v1.3.2
[1.3.1]: https://github.com/recursive-ai-oss/onearchive-csharp/releases/tag/v1.3.1
[1.3.0]: https://github.com/recursive-ai-oss/onearchive-csharp/releases/tag/v1.3.0
[1.2.2]: https://github.com/recursive-ai-oss/onearchive-csharp/releases/tag/v1.2.2
[1.2.1]: https://github.com/recursive-ai-oss/onearchive-csharp/releases/tag/v1.2.1
[1.2.0]: https://github.com/recursive-ai-oss/onearchive-csharp/releases/tag/v1.2.0
[1.1.1]: https://github.com/recursive-ai-oss/onearchive-csharp/releases/tag/v1.1.1
[1.1.0]: https://github.com/recursive-ai-oss/onearchive-csharp/releases/tag/v1.1.0
[1.0.0]: https://github.com/recursive-ai-oss/onearchive-csharp/releases/tag/v1.0.0
[0.7.0-preview.1]: https://github.com/recursive-ai-oss/onearchive-csharp/releases/tag/v0.7.0-preview.1
[0.5.1-preview.1]: https://github.com/recursive-ai-oss/onearchive-csharp/releases/tag/v0.5.1-preview.1
[0.5.0-preview.1]: https://github.com/recursive-ai-oss/onearchive-csharp/releases/tag/v0.5.0-preview.1
[0.4.0-preview.1]: https://github.com/recursive-ai-oss/onearchive-csharp/releases/tag/v0.4.0-preview.1
[0.3.0-preview.1]: https://github.com/recursive-ai-oss/onearchive-csharp/releases/tag/v0.3.0-preview.1
[0.2.0-preview.1]: https://github.com/recursive-ai-oss/onearchive-csharp/releases/tag/v0.2.0-preview.1
[0.1.0-preview.1]: https://github.com/recursive-ai-oss/onearchive-csharp/releases/tag/v0.1.0-preview.1
