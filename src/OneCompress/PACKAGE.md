# RecursiveAI.OneCompress

**Compression codecs for .NET in pure managed code: Zstandard, LZ4, Deflate/gzip, Brotli, LZMA/xz, bzip2, PPMd and the common checksums.** No native libraries, so it runs in browser WebAssembly and NativeAOT and writes the same compressed bytes on every operating system, CPU and thread count. Against the fastest managed library for each codec it is on par on Zstandard and Brotli (0.82 to 1.18 times its speed) and up to 3.9 times faster on Deflate, bzip2 and PPMd. Targets .NET 10.

```
dotnet add package RecursiveAI.OneCompress
```

```csharp
using System.Text;
using RecursiveAI.OneCompress.Zstd;

byte[] data = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("{\"x\":1,\"y\":2}\n", 1000)));
byte[] packed = Zstd.Compress(data, new ZstdCompressionOptions { Level = 19 });   // levels 1 (fastest) to 22 (smallest); default 3
byte[] again = Zstd.Decompress(packed);
Console.WriteLine($"{data.Length} -> {packed.Length} bytes");
```

- **Codecs:** Zstandard (with trained dictionaries and multithreading), LZ4, Deflate, zlib, gzip, Deflate64, Brotli, LZMA, LZMA2, xz, lzip, bzip2 and PPMd; CRC-32, CRC-32C, CRC-64, Adler-32 and xxHash.
- **One-liners to raw parts:** `Zstd.Compress` for the common case, `ZstdEncoder` and `ZstdStream` (shaped like the BCL's `BrotliEncoder` and `BrotliStream`) for allocation-free streaming, and the tables, match finders and range coders underneath, all public.
- **Safe on hostile input:** decoder memory is bounded and checked before it is allocated, and errors are typed and name the format, the byte offset and what was expected.

See the [README](https://github.com/recursive-ai-oss/onearchive-csharp#readme) for the speed tables and the [guide](https://github.com/recursive-ai-oss/onearchive-csharp/blob/main/docs/guide.md) for the full tour. Archives (zip, tar, 7z and more) are in [`RecursiveAI.OneArchive`](https://www.nuget.org/packages/RecursiveAI.OneArchive).

Licensed under MIT OR Apache-2.0. Third-party material is listed in `THIRD-PARTY-NOTICES.md`, included in the package.
