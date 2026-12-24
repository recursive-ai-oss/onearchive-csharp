# 7z reader

How `SevenZipReader` (`src/OneArchive/SevenZip/`) reads 7z archives and the choices the format document leaves open.
Sources: `7zFormat.txt` (header structures) and `Methods.txt` (method IDs) from the 7-Zip documentation; every point the
documents do not settle was fixed by a black-box run of 7-Zip 26.00 (`testdata/7z/generate.py` writes the vectors).

## What is read

- **Signature header** (32 bytes): signature `37 7A BC AF 27 1C`, version (major must be 0), the start-header CRC over
  bytes 12–31, then the next header's offset, size and CRC. A next-header size of 0 is an empty archive (7-Zip writes
  one for an empty input).
- **Header**: plain (`0x01`) or encoded (`0x17`: a streams info whose single folder decodes to the real header; up to four
  levels). Archive properties are skipped. Additional-streams info is parsed and ignored; names, times or attributes that
  point into it (`External != 0`) raise `ArchiveUnsupportedException`.
- **Streams info**: pack info, folders (coders, bond pairs, packed stream indices, unpack sizes, folder CRC), substreams
  (counts, sizes, CRCs).
- **Files info**: empty-stream, empty-file and anti bit vectors, names (UTF-16LE), creation, access and modification
  times (100 ns ticks since 1601-01-01 UTC), Windows attributes. Dummy padding, start positions, comments and unknown
  properties are skipped by their size.

## Choices where the document is silent (all checked against 7-Zip output)

| Point | What the reader does |
|---|---|
| Substream sizes | A folder with n files stores n−1 sizes; the last is the folder's unpack size minus the others. With no `kSize`, only folders with one file are allowed. |
| Substream CRCs | A folder with exactly one file and a folder CRC takes that CRC; digests are stored only for the other files, in folder order. |
| Directory | An empty-stream entry that is not marked empty-file, or any entry whose attributes carry `0x10`. Its size is 0 and any data stream is ignored. |
| Unix mode | Attribute bit `0x8000` says the high 16 bits are `st_mode`. The permission bits (`& 0xFFF`) become `Mode`; the type bits choose symlink (`0xA000`), directory, device or FIFO. Without the bit, `Mode` is null. |
| Symbolic link | A file of type symlink whose content is the target; `LinkTarget` is read when the header is read (at most 4 × `MaxPathLength` bytes) and checked against the file's CRC-32. |
| Anti-items | Listed in `Items` with `IsAnti`; `GetNextEntry` skips them, so extraction never sees a deletion marker. |
| Names | Kept exactly as stored, without a trailing `/`. Extraction applies the shared path rules. |
| Coder order | Coders are kept in header order. BCJ2 (four inputs) is parsed and its graph checked, but not decoded. |
| Stream directions | `NumInStreams` are the coder's packed-side inputs when decoding, `NumOutStreams` its outputs; a bond feeds a coder input from another coder's output; unbound inputs are the folder's packed streams, in the listed order; the one unbound output is the result. |

## Coders

Decoded: Copy (`00`), Deflate (`04 01 08`), Deflate64 (`04 01 09`, raw blocks, no properties, same as Deflate), BZip2 (`04 02 02`), LZMA (`03 01 01`, 5 property bytes: lc/lp/pb and the
dictionary size; the unpack size comes from the header, an end marker is optional), LZMA2 (`21`, one property byte, the
dictionary size code, at most 40), Delta (`03`, one property byte: distance minus one), the branch filters x86, PowerPC,
IA-64, ARM, ARM Thumb, SPARC, ARM64 and RISC-V (short IDs `04`–`0B`; the older long IDs `03 03 xx xx` for the first six;
an optional 4-byte start offset as property), and Zstandard under the ID `04 F7 11 01` that other 7z tools write (observed by
running them), as well as `F7 11 01`, which this library wrote up to 1.2.2 (the frame is self-describing, so the coder's
properties are ignored). Any other coder, or one with several
streams (BCJ2), raises `ArchiveUnsupportedException` naming the method ID, when the content is opened;
listing works. Each coder's output is cut to the unpack size the header gives; a coder that ends early is a truncated-data
error naming the folder's first packed stream offset.

## Limits and safety

- `SevenZipReaderOptions.MaxHeaderSize` (default 64 MiB) bounds the next header and any encoded header, checked on the
  declared size before allocating.
- `MaxDictionarySize` (default 64 MiB) bounds an LZMA or LZMA2 dictionary, checked on the header's property bytes before
  the decoder allocates (a typed limit error otherwise). It is separate from `ArchiveLimits.MaxWindowSize` because 7-Zip's
  own default dictionary is 16 MiB. The zip LZMA and xz entries use `MaxWindowSize`.
- `MaxCodersPerFolder` (default 32) and 64 streams per folder; every count read from the header is checked against the
  remaining header bytes or the limit before an array is allocated.
- **Key derivation.** The file chooses each folder's salt and cost, so the reader bounds both. A power above
  `MaxKeyDerivationPower` (default 24) is refused. The derivations of one reader together may cost at most
  16 × 2^`MaxKeyDerivationPower` + 65,536 rounds (by default 268,500,992: 16 keys at power 24, or 512 at 7-Zip's power 19),
  saturating at large values. Each derivation is charged 2^power + 64 rounds. The 64 most recently used keys, by power and
  salt, are kept and cost nothing again; all are cleared when the reader is disposed. The derivation that would pass the
  total raises the limit error for `MaxKeyDerivationPower` before any hashing; its `Requested` is the lowest value whose
  total holds it. 7-Zip uses no salt, so its archives derive one key.
- `MaxPathLength` and `MaxPathDepth` apply to every name: `GetNextEntry` checks each entry as it returns it, and `Items`
  checks all records at once. `GetNextEntry` also holds a link's target to `MaxPathLength`; `Items` leaves targets to the
  4 × `MaxPathLength` byte bound.
- File count, folder count and the files the folders are divided into, each on its own, against
  `ArchiveLimits.MaxEntryCount`, before anything of that size is allocated. A folder may hold no file.
- Packed streams against 4 × `MaxEntryCount` (BCJ2, the coder with the most inputs, has four per folder), before anything
  of that size is allocated. The error names `MaxEntryCount`; its `Limit` is 4 × `MaxEntryCount` and its `Requested` the
  declared number of packed streams.
- Each folder's unpack size against `MaxTotalSize` before any decoding;
  the declared entry sizes through the shared `Admit` check; the expansion ratio over the bytes read from packed streams
  and bytes produced.
- Coder graphs: bonds and packed indices must use each stream once, and every coder must be reachable from the result
  (a loop is refused).
- A coder in the middle of a chain can be declared far larger than the folder's result, and no entry shows that work. One
  sum per archive, the encoded header's folders included, is held to `MaxTotalSize` before anything is decoded. Each coder
  output that is not its folder's result counts, when positive, 32 × (its size − the folder's packed stream sizes) if it
  feeds a decompressor (LZMA, LZMA2, PPMd, Deflate, Deflate64, BZip2, Zstandard), and (its size − the result's size)
  otherwise. A folder with a method the reader does not support counts nothing: none of it is decoded.
- Packed stream positions are checked against the file length when the header is read.
- A file's CRC-32 is checked when it has been read to its end (`VerifyChecksum`, default on). The header CRCs always are.
  A folder CRC is checked when the folder has been decoded to its end and some file in it has no CRC of its own.
- In an encrypted folder these checks cannot be turned off: they are the only thing that tells a wrong password from the
  right one. A read that stops before the end of a file has not been checked, and an archive that stores no CRC for a file
  (and none for its folder) cannot be checked at all.
- The 7z header is at the end of the file, so the source must seek. `Archive.Open` copies a non-seekable source into
  memory first, up to `MaxTotalSize`.

## Random access and streaming

`OpenEntryStream(entry)` leases a decoder for the entry's folder and gives it back when the entry stream is disposed; the
reader keeps the two most recently used idle decoders, so opening a solid folder's entries in archive order decodes the
folder once, while going back to an earlier entry decodes from the folder's start. A decoder that threw is discarded and
the next use starts the folder over. In sequential reading the reader keeps the folder's decoder open, so an
archive read in order decodes each folder once. An entry stream can seek; seeking backwards re-decodes. A seek does not turn off
the CRC check: bytes skipped over are decoded and checked too, and the check happens when the end of the file is read.

When decoding a folder fails, the reader keeps the error and how far the failed read reached. A file of that folder that
starts at or beyond that point gets the same error without the folder being decoded again; a file that starts before it is
decoded again, gives the bytes it has before the damage, and then raises the error. A file's own wrong CRC-32 does not do this: the folder's decoder goes on. Errors of the
source stream, cancellation and the expansion-ratio limit are not kept.

## Not done yet

The BCJ2 coder. PPMd (variant H) is read (`ppmd.md`). AES-256 is read (`7z-aes-derivation.md`). Writing is in `7z-writer.md`.

## Zip entries (methods 14 and 95)

Method 14 is read as APPNOTE 5.8 describes: a 4-byte header (LZMA SDK major and minor version, then the properties size,
which must be 5), the 5 property bytes, then raw LZMA data. The uncompressed size comes from the zip headers; a streamed
entry (size unknown) must end with an end marker. Method 95 is one xz stream. Both use `ArchiveLimits.MaxWindowSize` for
the dictionary. Both are read only.
