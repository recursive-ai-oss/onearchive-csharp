# Using onearchive

How to use the two packages: the three API tiers, examples for the common jobs, the safety defaults, the determinism and stability promises, and what is not supported. Every snippet on this page is compiled and run by `tests/OneArchive.Tests/ReadmeSnippetTests.cs`.

## The three tiers

Each tier is built on the one below it; nothing in an upper tier reaches past the tier under it. Every tunable is a property of an options object, never an overload.

**One-liners.** Static methods for the common case.

```csharp
byte[] packed = Zstd.Compress(data, new ZstdCompressionOptions { Level = 19 });
byte[] again = Zstd.Decompress(packed);
```

**Encoder, decoder and stream.** Types shaped like `BrotliEncoder` and `BrotliStream`: `OperationStatus` over spans for allocation-free steady-state use, and a `Stream` with synchronous and asynchronous paths.

```csharp
var encoder = new ZstdEncoder(new ZstdCompressionOptions { Level = 5 });
byte[] buffer = new byte[ZstdEncoder.GetMaxCompressedLength(data.Length)];
OperationStatus status = encoder.Compress(data, buffer, out int consumed, out int written, isFinalBlock: true);
// status is Done once the frame is complete: buffer[..written] holds it.

using (var stream = new ZstdStream(output, new ZstdCompressionOptions { Level = 3 }, leaveOpen: true))
{
    stream.Write(data);
}
```

**Raw parts.** The pieces the codecs are made of, public and documented, for bespoke use: Zstandard's FSE and Huffman tables, sequence coding, block writer, match finders and dictionary trainers; LZMA's range coder, match finders and price model; Deflate's Huffman builder and block splitter; the bzip2, Brotli, PPMd and LZX building blocks.

```csharp
// Optimal length-limited Huffman code lengths, the part deflate's block writer uses.
uint[] frequencies = new uint[286];
foreach (byte b in data)
{
    frequencies[b]++;
}

byte[] lengths = new byte[286];
new DeflateHuffmanBuilder().BuildLengths(frequencies, maxBits: 15, lengths);

uint crc = Crc32.Compute(data);
```

## Examples

**Zstandard with a trained dictionary.** Small, similar messages (game state, log lines, RPC payloads) compress far better against a dictionary trained on samples of them.

```csharp
var samples = new List<ReadOnlyMemory<byte>>();
for (int i = 0; i < 400; i++)
{
    samples.Add(Encoding.ASCII.GetBytes($"{{\"id\":{i},\"kind\":\"move\",\"x\":{i * 7 % 100},\"y\":{i * 13 % 100},\"owner\":\"player-{i % 4}\"}}"));
}

ZstdCompressionDictionary dictionary = ZstdCompressionDictionary.Train(samples, new ZstdDictionaryTrainingOptions { DictionarySize = 2048 });

byte[] message = Encoding.ASCII.GetBytes("{\"id\":9001,\"kind\":\"move\",\"x\":42,\"y\":17,\"owner\":\"player-1\"}");
byte[] packed = Zstd.Compress(message, new ZstdCompressionOptions { Level = 3, Dictionary = dictionary });
byte[] again = Zstd.Decompress(packed, new ZstdDecompressionOptions { Dictionary = dictionary.ForDecompression });
```

Training uses the COVER and fast-COVER algorithms ([zstd-dictionary-training.md](zstd-dictionary-training.md)). Dictionaries are the standard format, so the `zstd` tool reads them.

**LZ4, gzip and xz.**

```csharp
byte[] lz4 = Lz4.Compress(data, new Lz4CompressionOptions { Level = 9 });
byte[] fromLz4 = Lz4.Decompress(lz4);

byte[] gz = GZip.Compress(data, new DeflateOptions { Level = 6 });
byte[] fromGz = GZip.Decompress(gz);

byte[] xz = Xz.Compress(data, new XzCompressionOptions { Lzma = new LzmaOptions { Preset = 6 }, Check = XzCheck.Crc64 });
byte[] fromXz = Xz.Decompress(xz);
```

**Archives.** The format is found from the bytes, then the extension. `Archive.Create` picks format and compression from the file name.

```csharp
Archive.Create(archivePath).Add(source, "assets").Save();    // format and compression come from the extension

using (Archive archive = Archive.Open(archivePath))           // entries; random access when the source can seek
{
    foreach (ArchiveEntry entry in archive.Entries)
    {
        Console.WriteLine($"{entry.Name} {entry.Size}");
    }
}

ArchiveExtractResult result = Archive.Extract(archivePath, outDir);   // paths, links and sizes are checked by default
```

**Zip with AES.** WinZip AES-256 (AE-2) on write; the same password on read.

```csharp
Archive.Create(zipPath, new ArchiveCreateOptions
{
    Zip = new ZipWriterOptions { Password = "correct horse", AesStrength = ZipAesStrength.Aes256 },
}).Add(source, "secret").Save();

Archive.Extract(zipPath, outDir, new ArchiveExtractOptions { Password = "correct horse" });
```

**Reading a damaged zip.** Recovery mode is off by default. When on, the reader resynchronises on the next local header, falls back to the local headers when the central directory is gone, and lists everything it skipped ([zip-recovery.md](zip-recovery.md)).

```csharp
using FileStream file = File.OpenRead(zipPath);
using var reader = new ZipReader(file, new ZipReaderOptions { Recovery = true });
while (reader.GetNextEntry() is { } entry)
{
    using Stream content = reader.OpenEntryStream();
    // read what survives
}

foreach (ZipDamage damage in reader.Damage)
{
    Console.WriteLine($"{damage.Kind} at {damage.Offset}: {damage.Reason}");
}
```

## Safety

Archives can be hostile, so the checks below are on by default and each loosening is an option. Versions before 1.3.0 had gaps in the link and path checks, so use 1.3.0 or later for archives you don't trust; the [changelog](../CHANGELOG.md) lists what was fixed.

- **Every entry's path and link target is checked before the entry is written.** Absolute paths, drive letters, UNC paths, `..`, backslash separators in zip names, NUL in names, symbolic links and hard links that escape or that a later entry would write through, and device and FIFO entries are refused with an `ArchiveSafetyException` that names the rule and the entry. Entries written before the refused one stay on disk. [archive.md](archive.md#safety-defaults) lists every rule and the option on `ArchiveExtractOptions` that loosens it, where there is one. Changes that another process makes to the target folder during extraction are not defended against.
- **Limits are on by default** (`ArchiveLimits`): 1 GiB of total output, an expansion ratio of 1000 once more than 32 MiB were produced, 100,000 entries, 4096-character paths, 64 levels of nesting, a 128 MiB Zstandard or brotli window or xz/lzip dictionary. A limit hit raises a `CompressionLimitException`, never a truncated result. Overlapping zip entries and nested zip bombs hit them.
- **Decoder memory is bounded** by the declared window and checked against a configurable maximum before anything is allocated.
- **One typed hierarchy.** Everything derives from `CompressionException`: `CompressionFormatException` (format, byte offset, what was expected), `CompressionLimitException`, `ArchiveSafetyException`, `ArchiveUnsupportedException`, `ArchivePasswordException`. Only these, argument exceptions, `OperationCanceledException` and I/O exceptions from your own streams leave a public method.

```csharp
var options = new ArchiveExtractOptions
{
    Limits = new ArchiveLimits { MaxTotalSize = 100L << 20, MaxEntryCount = 1000 },
};

try
{
    Archive.Extract(archivePath, safeDir, options);
}
catch (CompressionException e)
{
    Console.WriteLine(e.Message);   // names the format, the offset and what was expected
}
```

Every decoder and container parser has a fuzz target, and the unchecked-memory accessors that make the hot loops fast are bounds-checked in the `Checked` build configuration that the tests and fuzzers run in.

## Determinism

Compressed output depends only on the input and the options: never on the operating system, the CPU or its SIMD features, the runtime version, the JIT tier, native versus WebAssembly, or the number of threads. SIMD code computes the same function as its scalar path, never changing which candidates a match finder tries; encoder cost models are integer or fixed point; multithreaded compression cuts the input into jobs whose size comes from the options alone and writes them in order, so one thread and thirty-two give the same bytes. For LZMA2, xz and 7z, `Workers` also decides whether there are jobs at all: `Workers = 1` (the default) without a job size (`JobSize`; `BlockSize` for xz) writes one unsplit stream; every other value writes the same bytes as each other, whatever the machine. With a job size set, `Workers` does not change the bytes. That makes the output usable as a content address and safe in lockstep or replay systems.

A hash matrix compresses fixed inputs at every level and option set of every codec and compares SHA-256 manifests across x64 and arm64, the JIT and NativeAOT, with hardware intrinsics on, off and reduced, at different thread counts, and in the browser ([hash-matrix.md](hash-matrix.md)).

## Trimming and NativeAOT

Neither package has a dependency beyond the .NET base class library (OneArchive references OneCompress). Trimming and NativeAOT drop what an app does not use: no static registry roots the codecs, and Brotli's dictionary is static data reachable only from Brotli, so an app that uses only Zstandard does not carry it. `Archive` registers every codec on first use by default; a trimmed app sets the `RecursiveAI.OneArchive.AllCodecs` feature switch to false and registers the few it needs with `ArchiveCodecs.AddX()` ([archive-codecs.md](archive-codecs.md)).

Both packages target `net10.0` on Windows, Linux and macOS (x64 and arm64) and run in browser WebAssembly (AES in zip and 7z needs `System.Security.Cryptography.Aes`, which the browser does not provide).

## Stability

The public API follows [semantic versioning](https://semver.org/): breaking changes only in a major version. Compressed output is part of the contract: for a given input and options, each codec and level writes the same bytes on every platform and in every release of a major version, and a change to those bytes is a major version. Decoders may become faster or stricter about malformed input, never less compatible with valid streams.

## What it does not do

- **Compressed RAR entries.** The RAR 5 container is read (listing, metadata, stored entries); compressed entries raise a typed unsupported-method error. RAR's compression is proprietary.
- **Quantum folders in cab.** There is no public specification; they raise a typed unsupported-method error. Stored, MSZIP and LZX folders are read.
- **7z's BCJ2 filter.** Entries that use it are listed and raise a typed unsupported-method error when opened.
- **AES in the browser.** Zip and 7z encryption need the BCL's `Aes`, which browser WebAssembly lacks; ZipCrypto reading works there.
- **Spanned zip archives and PKWARE strong encryption.**
- **UDF, WIM, xar, LHA, WARC, dmg and vhd.**
