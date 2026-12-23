# 7z writer

How `SevenZipWriter` (`src/OneArchive/SevenZip/`) writes 7z archives and the choices the format document leaves open.
Sources: `7zFormat.txt` (structures) and `Methods.txt` (method IDs); every point they do not settle was fixed by listing
archives written by 7-Zip 26.00 (see the reader notes in `7z-reader.md`). `Archive.Create("a.7z")` uses the writer;
`ArchiveCreateOptions.SevenZip` carries its options and `CompressionLevel` overrides `Level`.

## Several threads

```csharp
Archive.Create("backup.7z", new ArchiveCreateOptions { SevenZip = new() { Workers = 0 } }).Add("data/").Save(); // 0: one per processor; or 8
```

`Workers` (default 1) says how many threads compress at once, and any value but 1 is all it takes. **Turning threads on splits
the data**: the content of each folder is cut into jobs of a fixed size (the last is shorter) that are compressed separately, so
the bytes differ from the default's and the archive is a little larger (`lzma-encoder.md`, "Jobs and threads", has the
figures). `JobSize` sets that size; when it is 0 and `Workers` is not 1, the automatic size is used. The job size decides the
bytes and the thread count never does: every `Workers` other than 1 gives the same archive, on any machine and in a browser, and
so does `Workers = 1` with `JobSize = SevenZipWriterOptions.AutoJobSize`. With `Workers` 0, LZMA2 also uses fewer threads than
processors if their memory would exceed half of what the process has. Any 7z reader can read the result.

- **LZMA2** (the default method): jobs follow each other as the chunks of one LZMA2 stream in one folder, so a solid archive
  of one large file or of many small files both gain. Each job can match into the last quarter of a job's length before it,
  never more than the dictionary. `AutoJobSize` is 4 MiB at levels 1 and 2 (dictionaries of up to 1 MiB) and 12 MiB above, so
  an input of tens of MB keeps four or more threads busy; an input of one job runs on one thread. The archive is usually under
  1% larger than without jobs (measured: under 0.1% at level 1, 0.3% to 0.95% at levels 5 and 9), and more for data that
  repeats at distances beyond a job and its overlap. A dictionary much larger than a job, set explicitly or from the level,
  therefore **gains little once threads are on**. Each thread takes about 11 MiB at level 1, 19 MiB at level 2, 67 MiB at
  level 3 and 226 MiB at levels 4 to 9. The rule, the figures and the memory formula are in `lzma-encoder.md`, "Jobs and
  threads".
- **Zstandard**: the jobs are those of `ZstdCompressionOptions` (see `zstd-encoder.md`), but the rule above applies: here
  `Workers` alone turns threading on.
- **LZMA, PPMd, Deflate, Deflate64** and level 0 (Copy) compress on one thread: a `JobSize`, or a `Workers` other than
  1, with them is an `ArgumentException` that says why. `LzmaOptions.JobSize` and `Workers` inside `Lzma` are refused too; set the writer's.

What does not run in parallel: reading the content, the per-file CRC-32, filters, AES encryption, writing the output and the
header; these stay on the calling thread. Folders are compressed one after another, and a folder's last job finishes before
the next folder starts, so non-solid archives, and solid ones that the automatic filter splits into many folders, gain only
for files larger than a job. In a browser the jobs run one after another. A write that fails or is cancelled stops the running
jobs.

## Determinism

The bytes depend only on the entries (in the order the caller gives them) and `SevenZipWriterOptions` other than `Workers`. No
clock is read, and nothing depends on the platform, the CPU's vector support, the number of threads or how the content
streams chunk their reads.

## Layout

32-byte start header (signature, version 0.4, CRC over bytes 12–31, next-header offset, size and CRC), the packed streams of
every folder in order, then the header. The start header is written as zeros first and patched last, so the output must seek.
**A non-seekable output is supported by building the whole archive in a `MemoryStream` and copying it out at `Finish`**
(limited to 2 GiB); a seekable output is written in place, starting at its current position.

With `EncodeHeader` (default) the header is compressed with LZMA (preset 5, dictionary up to 16 MiB but no larger than the
header, size known so no end marker) and stored after the packed streams; the next header is then an `EncodedHeader` (0x17)
record: one pack stream, one LZMA folder with its unpack size and CRC. Without it the plain `Header` (0x01) is the next header.
An archive with no entries is just the 32-byte start header with next-header size 0, as 7-Zip writes it.

## Header content

- `MainStreamsInfo` only when some file has content: pack sizes, folders, and for each folder its file count, the sizes of
  all but the last file and a CRC-32 for every file. Folders carry no folder CRC; the per-file CRCs are in the substreams.
- `FilesInfo` in caller order: `EmptyStream` (directories, empty files and nothing else), `EmptyFile` (the empty-stream
  entries that are files), names (UTF-16LE, NUL-terminated, a trailing `/` removed, other characters kept as given),
  creation, access and modification times (100 ns ticks since 1601-01-01; the creation time is
  `SevenZipEntry.CreationTime`, or `ChangeTime` when that is not set; only the properties some entry has, an
  all-defined byte or a bit vector), and attributes. No padding (`kDummy`) entries are written.
- Attributes: `0x20` (archive) for files and symbolic links, `0x10` for directories; when the entry has a `Mode`, or is a
  symbolic link, `0x8000` is added and the high 16 bits hold `st_mode` (type `0x8000`, `0x4000` or `0xA000` plus the low 12
  permission bits). A symbolic link without a mode gets `0777`.
- A `SevenZipEntry` with `Attributes` set keeps that word in place of the `0x20` or `0x10` above, changed only where it
  would contradict the entry:
  - the directory bit `0x10` is set for directories and cleared for everything else;
  - a set `Mode` adds `0x8000` and replaces the 12 permission bits; without `Mode`, a word with `0x8000` keeps its own;
  - in a word with `0x8000`, a type that fits the kind is kept (a symbolic link needs `0xA000`; a directory `0x4000` or
    none; a file anything that is not a link, directory, device or FIFO), any other is replaced by the kind's type;
  - a symbolic link without `0x8000` gets it, with `st_mode` `0xA1FF` (or `0xA000` plus `Mode`);
  - otherwise (no `0x8000`, no `Mode`, not a link) every other bit is written as given.
- Symbolic links are files whose content is the UTF-8 link target. Hard links, devices and FIFOs raise
  `ArchiveUnsupportedException`. Anti-items are not written. Times before 1601 raise `ArgumentException`.

## Folders and coders

A file with content goes into the current folder, or starts a new one. A folder is closed before a file when `Solid` is off,
the filter chosen for the file differs from the folder's, the folder already holds `SolidFileCount` files (when non-zero), or
adding the file would pass `SolidBlockSize` bytes of content (unless the folder is empty, so a huge file still gets a folder).
Empty files and directories never touch folders.

Coder order in the header follows 7-Zip: the compression method first, then the filter, with one bond pair (input 1 ← output
0); the folder's single packed stream is the method's input. Both coders list the folder's unpack size.

| Method | ID | Properties |
|---|---|---|
| Copy | `00` | none |
| LZMA2 | `21` | 1 byte, the dictionary size code |
| LZMA | `03 01 01` | 5 bytes: `(pb*5+lp)*9+lc`, dictionary size LE32 |
| Deflate | `04 01 08` | none; raw Deflate at the given level (0–9) |
| Deflate64 | `04 01 09` | none; raw Deflate64 at the given level (0–9) |
| Zstandard | `04 F7 11 01` (the ID other 7z tools write, observed by running them) | 5 bytes: `01 05` (version), the zstd level, `00 00`, the shape observed from other tools, one of which refuses a coder without them. Standard 7-Zip builds list the method but cannot decode it. |

Filters: Delta `03` (property: distance − 1); x86 `03 03 01 03`, PowerPC `03 03 02 05`, IA-64 `03 03 04 01`, ARM `03 03 05 01`,
ARM Thumb `03 03 07 01`, SPARC `03 03 08 05` (the long IDs 7-Zip itself writes for these, checked); ARM64 `0A` and RISC-V `0B`
(short IDs). Start offset 0, no properties.

`Filter = Auto` (default) looks at the first up to 4096 bytes of the file that would open a folder: ELF (class any, machine
3/62 x86, 40 ARM, 183 ARM64, 243 RISC-V, 50 IA-64 little-endian; 20/21 PowerPC, 2/43 SPARC big-endian) and PE (`MZ`, the
`PE\0\0` signature at the offset in the header, machine `014C`/`8664` x86, `01C0` ARM, `01C2`/`01C4` Thumb, `AA64` ARM64)
get their instruction set's filter; everything else gets none. The choice is made for every file, and a file whose choice
differs from the open folder's starts a new folder, so interleaved executables and data make many folders; sort entries by
kind or set the filter explicitly to avoid that. With `Copy`, Auto means no filter.

## Levels

`Level` 0 is Copy whatever `Method` says. 1–9 mean the following, chosen by measurement against `7z a -mx=N` (Silesia text and
executables) and by listing 7-Zip's dictionary choices (LZMA2 at 256 KiB, 4 MiB and 32 MiB for -mx=1, 3 and 5):

| Level | LZMA dictionary | Encoder preset |
|---|---|---|
| 1 | 256 KiB | 3 (hash chain, fast mode) |
| 2 | 1 MiB | 3 |
| 3 | 4 MiB | 3 |
| 4 | 16 MiB | 4 |
| 5, 6 | 32 MiB | 5, 6 |
| 7–9 | 64 MiB | 7–9 |

`DictionarySize` overrides the dictionary and `Lzma` replaces the whole LZMA configuration. Deflate uses the level as is;
Zstandard maps 1–9 to levels 1, 2, 3, 5, 7, 9, 12, 16, 19.

**Dictionary and memory.** The LZMA family sizes its tables from the folder's size when it is known. A non-solid folder knows
it (the file's size). A solid folder's first 16 MiB are held back: if the folder ends within them the compressor is created
knowing the size, otherwise without; the output is a function of the data either way.

## Streaming

File content is read sequentially from the caller's stream (any `Stream`, seekable or not) in 64 KiB pieces and must be
exactly `Size` bytes; a shorter or longer stream raises `ArgumentException` and the writer refuses further writes. Content
for a file of size 0, or for a directory, is refused the same way, before anything is written, so the writer stays usable.
So is content for a symbolic link, unless it is empty or the link's target (`archive.md`, "Content a writer cannot store").
Disposing a failed writer drops the folder that was open, without finishing its coders, and does not report errors from
closing the output, so that the first error is the one the caller sees. Each piece
goes through the CRC, the filter and the compressor straight to the output, so memory is bounded by the compressor's tables
(plus the first 16 MiB of a solid folder and the entry names and CRCs until `Finish`).

## Not written

BCJ2 and BZip2 coders (PPMd is written, see `ppmd.md`), archive properties, additional streams, start-position and
comment properties.

## Encryption

An empty (not null) password is refused by the constructor (`zip-encryption.md`, "Writing").

With `SevenZipWriterOptions.Password` set, every folder gets a 7zAES coder (method ID `06 F1 07 01`) as its first coder, ahead of
the compression method and filter, which are bound to it one after another (`7z-aes-derivation.md` has the layout and key derivation).
The AES stream sits between the compressor and the file: the coder's unpack size is the compressed size, the packed size is that
rounded up to 16, and the pad bytes are zero. With `EncryptHeader` (default on) the header is always stored as an encoded
header whose folder is `[AES, LZMA]`, so names and sizes are hidden too; without it the header stays readable and only file
content is encrypted. The IV (16 bytes) comes from `RandomNumberGenerator`, or from `SevenZipWriterOptions.RandomBytes`, which
exists for tests and the hash matrix and makes the output reproducible. The key is derived once per writer with
`KeyDerivationPower` (default 19, the cost 7-Zip uses; 0 to 24 accepted).
