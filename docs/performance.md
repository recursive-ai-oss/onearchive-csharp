# Speed against the fastest managed .NET libraries

Each table row is OneCompress's speed divided by the speed of the **fastest library written entirely in managed code** (1.00 = same speed, above 1.00 = faster), single-threaded, memory to memory, best of three interleaved runs, on `silesia.tar`. Slow levels run on a sample of it (four equally spaced pieces, 10 to 64 MiB in total) so a row finishes in reasonable time; the same sample feeds every candidate. A row passes at 0.87 or better with output within +1%. The native tools (`zstd`, `xz`, `brotli`, zlib-ng) and the .NET base class library's native-backed codecs are measured and kept for information.

Level numbers of different libraries are not comparable (one library's "level 6" can trade far more size for speed than another's), so a compression row is also **size-matched**: it is met when some OneCompress level writes at most 1.01 times the library's bytes at no less than 0.87 times its speed. The notes name the level that meets it. Method, candidates and the size-matched rule: [bench-method.md](bench-method.md).

- **x64:** AMD Ryzen 9 7950X3D (16 cores, 32 threads), Linux, .NET 10.0.402.
- **arm64:** Apple M2 (8 cores), macOS, .NET 10.0.402.
- **Candidates** (pinned versions): ZstdSharp.Port 0.8.8, K4os.Compression.LZ4 1.3.8, SharpCompress 1.0.0, SharpZipLib 1.4.2, DotNetZip 1.16.0, BrotliSharpLib 0.3.3, BrotliManagedFast 1.1.0, Lzma.Net 5.8.4.3, LZMA-SDK 22.1.1, System.IO.Hashing 10.0.0. Used only from `bench/`, as packages; never shipped.
- **Measured** on the 1.0.0 codecs; any later change to a codec is listed in [CHANGELOG.md](../CHANGELOG.md). Rows below 0.87 are shown as they are and marked.

## Zstandard (against ZstdSharp.Port)

| Row | x64 | arm64 | Size vs ZstdSharp | Notes |
|---|---:|---:|---:|---|
| Compress level 1 | **0.85** | 0.96 | +0.5% | **x64 below the 0.87 bar** |
| Compress level 2 | **0.82** | 0.93 | +0.4% | **x64 below the 0.87 bar** |
| Compress levels 3-4 | 0.96-0.97 | 0.93-0.94 | +0.7% to +0.8% | |
| Compress levels 5, 7, 9 | 0.91-0.95 | 1.04-1.09 | -0.2% to +0.7% | |
| Compress level 12 | 1.07 | 1.18 | +0.4% | |
| Compress levels 13-15 | 0.97-1.10 | 0.95-1.05 | +0.4% to +0.5% | |
| Compress levels 16-18 | 1.01-1.06 | 0.99-1.08 | +0.1% to +0.9% | |
| Compress level 19 | 0.90 | 0.90 | +0.4% | |
| Compress level 22 | 1.03 | 0.96 | +0.5% | |
| Decompress, levels 1 / 3 | 0.95 / 0.92 | 0.97 / 1.01 | | |
| Decompress level 19 | 0.87 | 1.00 | | x64 at the bar (0.84-0.88 over three runs) |
| Long-distance matching, level 3 | 0.91 | 0.90 | +0.7% | |
| Two workers, level 3 | 0.98 | 0.96 | +0.6% | |
| With a trained dictionary, small game payloads, compress (frames, level 1 / 3) | 2.17 / 1.97 | 1.89 / 1.73 | +0.1% / -0.2% | |
| Same, snapshots, compress (level 1 / 3) | 0.98 / 1.03 | 0.89 / 0.91 | -0.7% / -0.6% | |
| Same, decompress (frames / snapshots) | 0.96 / 0.92 | 0.98 / 1.03 | | |

Two rows are below the bar and are listed as they measured: Zstandard compression at level 1 (0.85) and level 2 (0.82) on x64. Their output is within 1% of ZstdSharp's (+0.5% and +0.4%), and arm64 meets both. Level 19 decompression on x64 sits at the bar: 0.87, the median of three runs that ranged from 0.84 to 0.88.

## LZ4 (against K4os.Compression.LZ4)

| Row | x64 | arm64 | Size vs K4os |
|---|---:|---:|---:|
| Compress level 1 | 1.26 | 1.11 | 0.0% |
| Compress level 3 | 1.29 | 1.27 | +0.2% |
| Compress level 9 | 1.37 | 1.30 | +0.8% |
| Compress level 12 | 2.04 | 2.38 | +0.6% |
| Decompress | 1.02 | 1.04 | |
| Decompress with a dictionary (game frames / snapshots) | 1.03 / 0.97 | 0.96 / 0.88 | |

No managed library compresses with an LZ4 dictionary, so those rows have no comparison.

## Deflate, zlib and gzip (against DotNetZip, SharpZipLib and SharpCompress; the fastest of them per row)

| Row | x64 | arm64 | Size vs the library |
|---|---:|---:|---:|
| Compress level 1 | 2.55 | 2.48 | -4.3% |
| Compress level 3 | 2.62 | 2.40 | -1.4% |
| Compress level 6 | 3.22 | 2.57 | -1.1% |
| Compress level 9 | 3.54 | 3.07 | -1.2% to -1.3% |
| Decompress | 3.25 | 2.62 | |
| Streaming compress level 6 (64 KiB pieces) | 3.23 | 2.61 | -1.1% |
| Streaming decompress | 2.98 | 2.48 | |
| Deflate64 decompress (against SharpCompress) | 3.18 | 2.74 | |

## Brotli (against BrotliManagedFast and BrotliSharpLib)

| Row | x64 | arm64 | Size vs the fastest | Notes |
|---|---:|---:|---:|---|
| Compress quality 0 | 1.07 | 0.94 | +0.9% | |
| Compress quality 1 | 1.12 | 1.04 | +0.4% | |
| Compress quality 2 | 0.97 | 0.91 | -0.8% | |
| Compress quality 4 | 0.60 | 0.51 | -6.6% | met by OneCompress quality 3 (1.08 / 0.91) |
| Compress quality 5 | 0.69 | 0.66 | -7.0% | met by OneCompress quality 4 (1.03 / 0.97) |
| Compress quality 7 | 0.32 | 0.29 | -11.6% | met by OneCompress quality 4 (1.03 / 0.95) |
| Compress quality 9 | 1.09 | 0.73 | -6.2% | arm64 met by OneCompress quality 8 (0.91) |
| Compress quality 11 | 0.94 | 0.99 | +0.7% | |
| Decompress (quality 5 stream) | 0.87 | 1.01 | | |

Brotli at qualities 4 to 7 is slower than BrotliManagedFast at the same quality number but writes 7-12% smaller output; those rows are met by size matching, because a lower OneCompress quality is both within 1% of its size and as fast. Against BrotliSharpLib every quality is met on both machines.

## LZMA, LZMA2, xz and lzip (against Lzma.Net, SharpCompress and the LZMA SDK package)

| Row | x64 | arm64 | Notes |
|---|---:|---:|---|
| xz decompress (preset 6 stream) | 1.33 | 1.31 | |
| LZMA decompress | 1.34 | 1.31 | |
| LZMA2 decompress | 1.49 | 1.49 | against SharpCompress |
| xz compress preset 0 | 1.05 | 1.04 | |
| xz compress preset 1 | 0.99 | 0.89 | +0.7% |
| xz compress preset 3 | met by OneCompress preset 2 (0.96) | met by preset 2 (0.91) | Lzma.Net's preset 3 writes 5% larger output |
| xz compress preset 6 | met by OneCompress preset 3 (1.52) | met by preset 3 (1.38) | OneCompress preset 6 is 14.6% smaller but 0.31 / 0.25 as fast |
| xz compress preset 9 | 1.24 | 1.38 | +0.4% |
| LZMA compress (OneCompress preset 7 vs SharpCompress) | 1.20 | 1.17 | +0.3% |
| lzip decompress | 1.51 | 1.47 | against SharpCompress |
| lzip compress | met by level 6 (0.92-1.00) | met by levels 5 and 6 (0.97-1.04) | SharpCompress ignores the level and writes 6-10% more than OneCompress levels 5 and 6 |

No managed library compresses LZMA2 on its own, so that row has no comparison.

## bzip2, PPMd and checksums

| Row | x64 | arm64 | Against |
|---|---:|---:|---|
| bzip2 compress level 9 (+0.3%) | 2.00 | 1.87 | SharpZipLib |
| bzip2 decompress | 1.49 | 1.40 | SharpZipLib |
| PPMd variant I compress / decompress (same size) | 2.15 / 2.15 | 2.09 / 2.02 | SharpCompress |
| PPMd variant H decompress | 3.85 | 3.37 | SharpCompress |
| CRC-32 | 1.77 | 1.64 | System.IO.Hashing |
| CRC-64 | 1.72 | 0.94 | System.IO.Hashing |
| xxHash64 | 1.49 | 1.66 | System.IO.Hashing |
| Adler-32 | 9.42 | 8.40 | DotNetZip |

No managed implementation exists for PPMd variant H compression, CRC-32C, LZX, MSZIP or the Zstandard seekable format, so those pass by being the only ones.
