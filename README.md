# onearchive

[Website](https://recursiveai.org/onearchive/) · [Docs](https://recursiveai.org/onearchive/docs/) · [Cookbook](https://recursiveai.org/onearchive/cookbook/)

**Every common compression codec and archive format for .NET 10, in pure managed code.** Zstandard, LZ4, Deflate/gzip, Brotli, xz, bzip2 and more, plus zip, tar, 7z, ISO and cab behind one `Archive` API that checks paths, links and sizes when it extracts. No native libraries, so it runs anywhere .NET does, browser WebAssembly and NativeAOT included, and it writes the same compressed bytes on every operating system, CPU and thread count. Against the fastest managed library for each codec it is on par on Zstandard and Brotli (0.82 to 1.18 times its speed) and up to 3.9 times faster on Deflate, bzip2 and PPMd.

[![NuGet OneCompress](https://img.shields.io/nuget/v/RecursiveAI.OneCompress.svg?label=OneCompress)](https://www.nuget.org/packages/RecursiveAI.OneCompress)
[![NuGet OneArchive](https://img.shields.io/nuget/v/RecursiveAI.OneArchive.svg?label=OneArchive)](https://www.nuget.org/packages/RecursiveAI.OneArchive)
[![CI](https://github.com/recursive-ai-oss/onearchive-csharp/actions/workflows/ci.yml/badge.svg)](https://github.com/recursive-ai-oss/onearchive-csharp/actions/workflows/ci.yml)
[![License](https://img.shields.io/badge/license-MIT%20OR%20Apache--2.0-blue)](#license)

```csharp
using System.Text;
using RecursiveAI.OneArchive;
using RecursiveAI.OneCompress.Zstd;

// Pack a folder: format and compression come from the file name.
Archive.Create("backup.tar.zst").Add("assets").Save();

// List it, then extract it. Paths, links and sizes are checked by default.
using (Archive archive = Archive.Open("backup.tar.zst"))
{
    foreach (ArchiveEntry entry in archive.Entries)
    {
        Console.WriteLine($"{entry.Name} {entry.Size}");
    }
}

Archive.Extract("backup.tar.zst", "restored");

// Or use a codec directly.
byte[] data = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("{\"x\":1,\"y\":2}\n", 1000)));
byte[] packed = Zstd.Compress(data, new ZstdCompressionOptions { Level = 19 });   // levels 1 (fastest) to 22 (smallest); default 3
Console.WriteLine($"{data.Length} -> {packed.Length} bytes");
```

## Speed

OneCompress's speed divided by the speed of the fastest library written entirely in managed code for each codec (1.00 = the same speed, higher is faster), single-threaded, on the Silesia corpus. Ranges span the compression levels. Level numbers mean different things in different libraries, so each compression row compares levels that write the same size of output, within 1%.

| Codec | Against | Compress, x64 | Compress, arm64 | Decompress, x64 / arm64 |
|---|---|---:|---:|---:|
| Zstandard | ZstdSharp.Port | 0.82–1.10 | 0.90–1.18 | 0.87–0.95 / 0.97–1.01 |
| Zstandard, trained dictionary, small messages | ZstdSharp.Port | 0.98–2.17 | 0.89–1.89 | 0.92–0.96 / 0.98–1.03 |
| LZ4 | K4os.Compression.LZ4 | 1.26–2.04 | 1.11–2.38 | 1.02 / 1.04 |
| Deflate, zlib, gzip | DotNetZip, SharpZipLib, SharpCompress | 2.55–3.54 | 2.40–3.07 | 2.98–3.25 / 2.48–2.74 |
| Brotli | BrotliManagedFast, BrotliSharpLib | 0.94–1.12 | 0.91–1.04 | 0.87 / 1.01 |
| xz, LZMA, lzip | Lzma.Net, SharpCompress, LZMA SDK | 0.92–1.52 | 0.89–1.38 | 1.33–1.51 / 1.31–1.49 |
| bzip2 | SharpZipLib | 2.00 | 1.87 | 1.49 / 1.40 |
| PPMd | SharpCompress | 2.15 | 2.09 | 2.15–3.85 / 2.02–3.37 |

The slowest rows are Zstandard levels 1 and 2 on x64 (0.85 and 0.82). [Every row, both machines and the method →](docs/performance.md)

## Why onearchive

- **One library for every format.** Zstandard (with trained dictionaries and multithreading), LZ4, Deflate, zlib, gzip, Brotli, LZMA, xz, lzip, bzip2, PPMd and the common checksums; zip (zip64, WinZip AES, recovery of damaged files), tar, 7z (AES-256), cpio, ar, ISO 9660, cab, RAR 5 listing, the compound files inside `.doc` and `.msi`, and `.tar.gz`, `.tar.zst` and the like. `Archive.Open` finds the format from the bytes.
- **Checks for hostile input, on by default.** Extraction refuses absolute paths, `..`, symbolic and hard links that point outside the target folder, writes through links, and device entries. Limits on total size, expansion ratio and entry count stop a zip bomb with a typed exception. Versions before 1.3.0 had gaps in the link and path checks, so use 1.3.0 or later for archives you don't trust ([what is checked](docs/archive.md#safety-defaults)). Malformed input raises an exception naming the format, the byte offset and what was expected. Every parser is fuzzed.
- **The same bytes everywhere.** Output depends only on the input and the options, never on the OS, CPU features, runtime, JIT tier or thread count, and it is part of the semantic-versioning contract. Hash it, cache it, or compare builds byte for byte.
- **Runs where native code can't.** Nothing but the .NET base class library: browser WebAssembly, NativeAOT and trimmed apps, where unused codecs are dropped.
- **From one-liners to the raw parts.** `Zstd.Compress(data)` for the common case; `ZstdEncoder` and `ZstdStream` (shaped like the BCL's `BrotliEncoder` and `BrotliStream`) for allocation-free streaming; and the match finders, entropy coders and tables underneath, all public. Errors are one exception hierarchy under `CompressionException`.

## Install

```
dotnet add package RecursiveAI.OneArchive
```

`RecursiveAI.OneArchive` holds the archive formats and brings in `RecursiveAI.OneCompress`, the codecs and checksums; reference OneCompress alone if you only compress streams. Both target .NET 10 on Windows, Linux and macOS (x64 and arm64) and browser WebAssembly.

Not supported: compressed RAR entries, spanned zip, and AES in the browser; the [guide](docs/guide.md#what-it-does-not-do) lists the rest.

## Where to go

- **Using it:** [the guide](docs/guide.md): the three API tiers, trained dictionaries, zip with AES, damaged zips, the safety defaults and limits, determinism, trimming, stability, and what is not supported.
- **Each format:** [one page per codec and container](docs/README.md), with the options, defaults, limits and specification sections.
- **Evidence:** [speed tables](docs/performance.md) and [method](docs/bench-method.md), [cross-platform byte checks](docs/hash-matrix.md).
- **What changed:** [CHANGELOG.md](CHANGELOG.md).
- **Building from source:** [docs/building.md](docs/building.md).

## License

Licensed under either of [MIT](LICENSE-MIT) or [Apache-2.0](LICENSE-APACHE), at your option. Copyright (c) Recursive AI, LLC. Tables transcribed from IETF RFCs, the PPMd public-domain sources and Microsoft's open specifications are listed with their terms in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
