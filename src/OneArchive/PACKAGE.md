# RecursiveAI.OneArchive

**Archives for .NET in pure managed code: zip, tar, 7z, ISO, cab and more behind one `Archive` API that checks paths, links and sizes when it extracts.** Built on [`RecursiveAI.OneCompress`](https://www.nuget.org/packages/RecursiveAI.OneCompress) (Zstandard, LZ4, Deflate, Brotli, xz, bzip2 and more), with no native libraries: it runs in browser WebAssembly and NativeAOT and writes the same bytes on every platform. Targets .NET 10.

```
dotnet add package RecursiveAI.OneArchive
```

```csharp
using RecursiveAI.OneArchive;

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
```

- **Formats:** zip (zip64, WinZip AES, recovery of damaged files), tar (pax, GNU, sparse), 7z (solid, AES-256), cpio, ar, ISO 9660 with Joliet and Rock Ridge, cab, RAR 5 listing and stored entries, the compound files inside `.doc` and `.msi`, and single compressed files and `.tar.gz`, `.tar.zst` and the like. The format is found from the bytes, then the extension.
- **Checks for hostile input, on by default:** extraction refuses absolute paths, `..`, symbolic and hard links that point outside the target folder, writes through links, and device entries, and there are limits on total size, expansion ratio and entry count. Versions before 1.3.0 had gaps in the link and path checks, so use 1.3.0 or later for archives you don't trust. Errors are one exception hierarchy under `CompressionException` and name the format, the byte offset and what was expected. Every parser is fuzzed.
- **Not supported:** compressed RAR entries, spanned zip, and AES in the browser; the guide lists the rest.

See the [README](https://github.com/recursive-ai-oss/onearchive-csharp#readme) for the speed comparison and the [guide](https://github.com/recursive-ai-oss/onearchive-csharp/blob/main/docs/guide.md) for the full tour.

Licensed under MIT OR Apache-2.0. Third-party material is listed in `THIRD-PARTY-NOTICES.md`, included in the package.
