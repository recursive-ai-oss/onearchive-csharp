// The inputs and option sets whose compressed bytes must stay those of the first release that wrote them. This file is also
// compiled by tools/release-hashes against the published packages, so it uses only API that release has.

using RecursiveAI.HashMatrix;
using RecursiveAI.OneArchive;
using RecursiveAI.OneArchive.Ar;
using RecursiveAI.OneArchive.Cfb;
using RecursiveAI.OneArchive.Cpio;
using RecursiveAI.OneArchive.Iso;
using RecursiveAI.OneArchive.SevenZip;
using RecursiveAI.OneArchive.Tar;
using RecursiveAI.OneArchive.Zip;
using RecursiveAI.OneCompress.BZip2;
using RecursiveAI.OneCompress.Brotli;
using RecursiveAI.OneCompress.Deflate;
using RecursiveAI.OneCompress.Deflate64;
using RecursiveAI.OneCompress.Filters;
using RecursiveAI.OneCompress.Lz4;
using RecursiveAI.OneCompress.Lzip;
using RecursiveAI.OneCompress.Lzma;
using RecursiveAI.OneCompress.Ppmd;
using RecursiveAI.OneCompress.Xz;
using RecursiveAI.OneCompress.Zstd;

namespace RecursiveAI.ReleaseBytes;

internal sealed record Case(string Group, string Name, Func<byte[]> Compress, bool Heavy = false);

internal static class Cases
{
    private static readonly DateTimeOffset s_time = new(2020, 1, 2, 3, 4, 6, TimeSpan.Zero);

    // Inputs. "mixed" has what parsers treat differently: text, records, stretches that do not compress followed by copies
    // of them within and beyond 32 KiB, a long period, zeros and runs, over several blocks. "far" is over 1 MiB and repeats
    // its start at the end.
    private static readonly Lazy<byte[]> s_text = new(() => Inputs.Get("text-64k"));
    private static readonly Lazy<byte[]> s_mixed = new(() =>
    {
        byte[] text = Inputs.Get("text-64k"), binary = Inputs.Get("binary-1m"), noise = Inputs.Get("random-1m"), runs = Inputs.Get("runs-1m");
        return Join(
            text[..40_000], binary[..40_000],
            noise[..12_000], noise[..12_000],
            noise[20_000..60_000], text[40_000..60_000], noise[20_000..60_000],
            noise[60_000..105_000], noise[60_000..105_000], noise[60_000..105_000],
            new byte[30_000], runs[..20_000], binary[..20_000]);
    });

    private static readonly Lazy<byte[]> s_far = new(() =>
    {
        byte[] text = Inputs.Get("text-3m"), binary = Inputs.Get("binary-1m"), noise = Inputs.Get("random-1m");
        return Join(noise[200_000..264_000], text[..600_000], binary[..400_000], noise[200_000..264_000], new byte[70_000], text[..100_000]);
    });

    private static readonly (string Name, Func<byte[]> Data)[] s_small =
    [
        ("empty", () => []), ("one", () => [0x5A]), ("text", () => s_text.Value), ("mixed", () => s_mixed.Value),
    ];

    private static readonly (string Name, Func<byte[]> Data) s_farInput = ("far", () => s_far.Value);

    // About 5 MiB: over the 4 MiB LZ4 block and the job sizes that the fastest LZMA2 levels take with several workers, so
    // that a default that started to split would show.
    private static readonly Lazy<byte[]> s_large = new(() => Join(s_far.Value, s_far.Value, s_far.Value, s_far.Value));

    public static IEnumerable<Case> All() =>
        Zstandard().Concat(Lz4Cases()).Concat(Deflates()).Concat(Deflate64s()).Concat(Brotlis()).Concat(BZip2s())
            .Concat(Lzmas()).Concat(Xzs()).Concat(Lzips()).Concat(Ppmds()).Concat(Zips()).Concat(SevenZips()).Concat(Others());

    private static bool IsHeavy(string group, int level) => group switch
    {
        "lzma" or "xz" or "lzip" => level >= 7,
        "zstd" => level >= 19,
        _ => false,
    };

    // Every level on the small inputs, a few on the large one; each in one call, through a stream in one write, and in many.
    private static IEnumerable<Case> Codec(
        string group, string name, IEnumerable<int> levels, int[] farLevels,
        Func<int, byte[], byte[]> oneShot, Func<int, Stream, Stream>? stream)
    {
        foreach (int level in levels)
        {
            foreach ((string input, Func<byte[]> data) in farLevels.Contains(level) ? [.. s_small, s_farInput] : s_small)
            {
                // Without the length, the strongest levels allocate hundreds of megabytes: one stream case each is enough.
                bool heavy = IsHeavy(group, level);
                string id = $"{name} level {level}, {input}";
                yield return new(group, id + ", one call", () => oneShot(level, data()), heavy);
                if (stream is not null && (!heavy || input == "mixed"))
                {
                    if (!heavy)
                    {
                        yield return new(group, id + ", one write", () => Write(s => stream(level, s), data(), int.MaxValue), heavy);
                    }

                    yield return new(group, id + ", pieces", () => Write(s => stream(level, s), data(), input == "far" ? 50_000 : 4093), heavy);
                }
            }
        }
    }

    private static IEnumerable<int> Range(int from, int to) => Enumerable.Range(from, to - from + 1);

    private static IEnumerable<Case> Zstandard()
    {
        const string G = "zstd";
        static ZstdCompressionOptions O(int level) => new() { Level = level };
        foreach (Case c in Codec(G, "zstd", [-5, -1, .. Range(1, 22)], [1, 3, 6, 9, 19],
            (l, d) => Zstd.Compress(d, O(l)), (l, s) => new ZstdStream(s, O(l), leaveOpen: true)))
        {
            yield return c;
        }

        foreach (int level in new[] { 1, 3, 9, 19 })
        {
            foreach ((string what, Func<ZstdCompressionOptions> options) in new (string, Func<ZstdCompressionOptions>)[]
            {
                ("checksum", () => new() { Level = level, Checksum = true }),
                ("job size 128 KiB, 3 workers", () => new() { Level = level, JobSize = 128 * 1024, Workers = 3 }),
                ("long distance", () => new() { Level = level, LongDistanceMatching = true }),
                ("dictionary", () => new() { Level = level, Dictionary = ZstdCompressionDictionary.FromContent(s_text.Value.AsSpan(0, 30_000), 77) }),
            })
            {
                foreach ((string input, Func<byte[]> data) in new[] { s_small[3], s_farInput })
                {
                    yield return new(G, $"zstd level {level} {what}, {input}, one call", () => Zstd.Compress(data(), options()), IsHeavy(G, level));
                    yield return new(G, $"zstd level {level} {what}, {input}, pieces", () => Write(s => new ZstdStream(s, options(), leaveOpen: true), data(), 50_000), IsHeavy(G, level));
                }
            }
        }

        yield return new(G, "zstd trained dictionary", () => ZstdCompressionDictionary.Train(Samples(), new ZstdDictionaryTrainingOptions()) is var d
            ? Zstd.Compress(s_text.Value, new ZstdCompressionOptions { Dictionary = d })
            : []);
        yield return new(G, "zstd trained dictionary bytes", () => ZstdDictionary.Train(Samples()));
        yield return new(G, "zstd seekable, mixed", () => Write(s => new SeekableSink(s), s_mixed.Value, 4093));
    }

    private static List<ReadOnlyMemory<byte>> Samples() =>
        [.. Range(0, 399).Select(i => (ReadOnlyMemory<byte>)s_text.Value.AsMemory(i * 150, 400))];

    private sealed class SeekableSink(Stream destination) : Stream
    {
        private readonly ZstdSeekableWriter _writer = new(destination, new ZstdSeekableOptions(), leaveOpen: true);

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => _writer.Write(buffer.AsSpan(offset, count));

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _writer.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private static IEnumerable<Case> Lz4Cases()
    {
        static Lz4CompressionOptions O(int level) => new() { Level = level };
        int[] levels = [-5, -1, .. Range(0, 12)];
        foreach (Case c in Codec("lz4", "lz4 frame", levels, [1, 9], (l, d) => Lz4.Compress(d, O(l)), (l, s) => new Lz4Stream(s, O(l), leaveOpen: true))
            .Concat(Codec("lz4", "lz4 block", levels, [1, 9], (l, d) => Lz4Block.Compress(d, O(l)), null)))
        {
            yield return c;
        }

        foreach (int level in new[] { 1, 9 })
        {
            yield return new("lz4", $"lz4 level {level} linked 64 KiB blocks with checksums, far, pieces", () => Write(
                s => new Lz4Stream(s, new Lz4CompressionOptions { Level = level, BlockSize = Lz4BlockSize.Size64KiB, BlocksIndependent = false, BlockChecksum = true }, leaveOpen: true), s_far.Value, 50_000));
            yield return new("lz4", $"lz4 level {level} dictionary, mixed", () => Lz4.Compress(s_mixed.Value, new Lz4CompressionOptions { Level = level, Dictionary = new Lz4Dictionary(s_text.Value.AsSpan(0, 30_000), 7) }));
        }

        yield return new("lz4", "lz4 frame level 1, large", () => Lz4.Compress(s_large.Value, new Lz4CompressionOptions { Level = 1 }));
        yield return new("lz4", "lz4 trained dictionary bytes", () => Lz4Dictionary.Train(Samples()) is var d
            ? Lz4.Compress(s_text.Value, new Lz4CompressionOptions { Dictionary = d })
            : []);
    }

    private static byte[] OneShot(DeflateFormat format, byte[] data, DeflateOptions options) => format switch
    {
        DeflateFormat.ZLib => ZLib.Compress(data, options),
        DeflateFormat.GZip => GZip.Compress(data, options),
        _ => Deflate.Compress(data, options),
    };

    private static IEnumerable<Case> Deflates()
    {
        foreach (DeflateFormat format in Enum.GetValues<DeflateFormat>())
        {
            int[] levels = format == DeflateFormat.Raw ? [.. Range(0, 12)] : [1, 6, 9];
            foreach (Case c in Codec("deflate", $"{format}", levels, [1, 4, 6, 9],
                (l, d) => OneShot(format, d, new DeflateOptions { Level = l }),
                (l, s) => new DeflateEncoderStream(s, format, new DeflateOptions { Level = l }, leaveOpen: true)))
            {
                yield return c;
            }
        }

        foreach (DeflateStrategy strategy in Enum.GetValues<DeflateStrategy>().Where(s => s != DeflateStrategy.Default))
        {
            yield return new("deflate", $"deflate strategy {strategy}, mixed", () => Deflate.Compress(s_mixed.Value, new DeflateOptions { Strategy = strategy }));
        }

        yield return new("deflate", "zlib dictionary, mixed", () => ZLib.Compress(s_mixed.Value, new DeflateOptions { Dictionary = s_text.Value.AsMemory(0, 30_000) }));
    }

    private static IEnumerable<Case> Deflate64s() => Codec("deflate64", "deflate64", Range(0, 9), [1, 4, 6, 9],
        (l, d) => Deflate64.Compress(d, new Deflate64Options { Level = l }),
        (l, s) => new Deflate64Stream(s, new Deflate64Options { Level = l }, leaveOpen: true));

    private static IEnumerable<Case> Brotlis() => Codec("brotli", "brotli", Range(0, 11), [1, 5],
        (l, d) => Brotli.Compress(d, new BrotliOptions { Quality = l }),
        (l, s) => new BrotliStream(s, new BrotliOptions { Quality = l }, leaveOpen: true));

    private static IEnumerable<Case> BZip2s() => Codec("bzip2", "bzip2", Range(1, 9), [1, 9],
        (l, d) => BZip2.Compress(d, new BZip2Options { Level = l }),
        (l, s) => new BZip2Stream(s, new BZip2Options { Level = l }, leaveOpen: true));

    private static IEnumerable<Case> Lzmas()
    {
        static LzmaOptions O(int preset) => new() { Preset = preset };
        foreach (Case c in Codec("lzma", "lzma", Range(0, 9), [1, 6],
            (l, d) => Lzma.Compress(d, O(l)), (l, s) => new LzmaEncoderStream(s, O(l), leaveOpen: true))
            .Concat(Codec("lzma", "lzma2", Range(0, 9), [0, 6], (l, d) => Lzma2.Compress(d, out _, O(l)), null)))
        {
            yield return c;
        }

        yield return new("lzma", "lzma extreme, mixed", () => Lzma.Compress(s_mixed.Value, new LzmaOptions { Extreme = true }));
        yield return new("lzma", "lzma2 default options, far", () => Lzma2.Compress(s_far.Value, out _));
    }

    private static IEnumerable<Case> Xzs()
    {
        static XzCompressionOptions O(int preset) => new() { Lzma = new LzmaOptions { Preset = preset } };
        foreach (Case c in Codec("xz", "xz", Range(0, 9), [0, 6], (l, d) => Xz.Compress(d, O(l)), (l, s) => new XzEncoderStream(s, O(l), leaveOpen: true)))
        {
            yield return c;
        }

        foreach (XzCheck check in Enum.GetValues<XzCheck>())
        {
            yield return new("xz", $"xz check {check}, mixed", () => Xz.Compress(s_mixed.Value, new XzCompressionOptions { Check = check }));
        }

        yield return new("xz", "xz level 1, large", () => Xz.Compress(s_large.Value, new XzCompressionOptions { Lzma = new LzmaOptions { Preset = 1 } }));
        yield return new("xz", "xz blocks of 100000, mixed", () => Xz.Compress(s_mixed.Value, new XzCompressionOptions { BlockSize = 100_000 }));
        yield return new("xz", "xz delta filter, mixed", () => Xz.Compress(s_mixed.Value, new XzCompressionOptions { Filters = [XzFilter.Delta(4)] }));
        yield return new("xz", "xz x86 filter, mixed", () => Xz.Compress(s_mixed.Value, new XzCompressionOptions { Filters = [XzFilter.Branch(BranchArchitecture.X86)] }));
    }

    private static IEnumerable<Case> Lzips() => Codec("lzip", "lzip", Range(0, 9), [1, 6],
        (l, d) => Lzip.Compress(d, new LzipOptions { Level = l }),
        (l, s) => new LzipEncoderStream(s, new LzipOptions { Level = l }, leaveOpen: true));

    private static IEnumerable<Case> Ppmds()
    {
        foreach (Case c in Codec("ppmd", "ppmd H order", [2, 6, 16, 32], [6],
            (l, d) => PpmdH.Compress(d, new PpmdHOptions { Order = l }), (l, s) => new PpmdStream(s, new PpmdHOptions { Order = l }, leaveOpen: true))
            .Concat(Codec("ppmd", "ppmd I order", [2, 6, 16], [6],
            (l, d) => PpmdI.Compress(d, new PpmdIOptions { Order = l }), (l, s) => new PpmdStream(s, new PpmdIOptions { Order = l }, leaveOpen: true))))
        {
            yield return c;
        }
    }

    // Containers, with fixed times. Content arrives whole, or from a stream that hands it out in small pieces.

    private static ArchiveEntry Entry(string name, byte[] data, UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite) =>
        new() { Name = name, Size = data.Length, ModifiedTime = s_time, Mode = mode };

    private static (string Name, byte[] Data)[] Files() =>
    [
        ("a.txt", s_text.Value), ("empty", []), ("dir/b.bin", s_mixed.Value), ("dir/c.exe", s_mixed.Value[30_000..90_000]),
        ("a-rather-long-name-that-does-not-fit-in-the-short-fields/" + new string('n', 90) + ".txt", [1, 2, 3]),
    ];

    private static byte[] Container(Func<Stream, ArchiveWriter> create, bool pieces, (string Name, byte[] Data)[]? files = null)
    {
        var ms = new MemoryStream();
        using (ArchiveWriter writer = create(ms))
        {
            foreach ((string name, byte[] data) in files ?? Files())
            {
                if (pieces)
                {
                    writer.WriteEntry(Entry(name, data), new Pieces(data, 4093));
                }
                else
                {
                    writer.WriteEntry(Entry(name, data), (ReadOnlyMemory<byte>)data);
                }
            }

            writer.Finish();
        }

        return ms.ToArray();
    }

    private static IEnumerable<Case> Both(string group, string name, Func<Stream, ArchiveWriter> create, (string, byte[])[]? files = null)
    {
        yield return new(group, name + ", whole", () => Container(create, false, files));
        yield return new(group, name + ", pieces", () => Container(create, true, files));
    }

    private static void Fixed(Span<byte> bytes)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)(i * 37 + 11);
        }
    }

    private static List<Case> Zips()
    {
        var cases = new List<Case>();
        foreach (ZipMethod method in new[] { ZipMethod.Store, ZipMethod.Deflate, ZipMethod.Deflate64, ZipMethod.BZip2, ZipMethod.Zstd, ZipMethod.Ppmd })
        {
            cases.AddRange(Both("zip", $"zip {method}", s => new ZipWriter(s, new ZipWriterOptions { Method = method }, leaveOpen: true)));
        }

        foreach (int level in new[] { 1, 4, 9 })
        {
            cases.AddRange(Both("zip", $"zip Deflate level {level}", s => new ZipWriter(s, new ZipWriterOptions { Level = level }, leaveOpen: true)));
        }

        cases.AddRange(Both("zip", "zip zip64 with comment", s => new ZipWriter(s, new ZipWriterOptions { Zip64 = ZipZip64Mode.Always, Comment = "c" }, leaveOpen: true)));
        cases.AddRange(Both("zip", "zip data descriptors", s => new ZipWriter(s, new ZipWriterOptions { DataDescriptors = ZipDataDescriptorMode.Always }, leaveOpen: true)));
        cases.AddRange(Both("zip", "zip to a stream that cannot seek", s => new ZipWriter(new NoSeek(s), leaveOpen: true)));
        cases.AddRange(Both("zip", "zip AES", s => new ZipWriter(s, new ZipWriterOptions { Password = "secret", RandomBytes = Fixed }, leaveOpen: true)));

        foreach ((ZipMethod method, ushort flags) in new (ZipMethod, ushort)[] { (ZipMethod.Store, 0), (ZipMethod.Deflate, 0), (ZipMethod.Lzma, 2), (ZipMethod.Xz, 0), (ZipMethod.Deflate, 1), (ZipMethod.Store, 1) })
        {
            foreach (ushort? needed in new ushort?[] { null, 20 })
            {
                cases.Add(new("zip", $"zip raw entry, method {method}, flags {flags}, version needed {(needed is null ? "unset" : "20")}", () =>
                {
                    var ms = new MemoryStream();
                    using (var writer = new ZipWriter(ms, leaveOpen: true))
                    {
                        var header = new ZipRawEntry { RawName = "r"u8.ToArray(), Method = method, Flags = flags, VersionNeeded = needed, CompressedSize = 20, UncompressedSize = 20, Crc32 = 1 };
                        writer.WriteRawEntry(header, new MemoryStream(new byte[20]));
                        writer.Finish();
                    }

                    return ms.ToArray();
                }));
            }
        }

        return cases;
    }

    private static List<Case> SevenZips()
    {
        var cases = new List<Case>();
        foreach (SevenZipMethod method in Enum.GetValues<SevenZipMethod>())
        {
            foreach (bool solid in new[] { true, false })
            {
                cases.AddRange(Both("7z", $"7z {method}{(solid ? " solid" : "")}", s => new SevenZipWriter(s, new SevenZipWriterOptions { Method = method, Solid = solid }, leaveOpen: true)));
            }
        }

        cases.AddRange(Both("7z", "7z default options", s => new SevenZipWriter(s, leaveOpen: true)));
        foreach (SevenZipFilter filter in Enum.GetValues<SevenZipFilter>())
        {
            cases.Add(new("7z", $"7z filter {filter}", () => Container(s => new SevenZipWriter(s, new SevenZipWriterOptions { Filter = filter }, leaveOpen: true), false)));
        }

        foreach (int level in new[] { 1, 9 })
        {
            cases.Add(new("7z", $"7z level {level}", () => Container(s => new SevenZipWriter(s, new SevenZipWriterOptions { Level = level }, leaveOpen: true), false)));
        }

        cases.Add(new("7z", "7z solid blocks of two files, plain header", () => Container(s => new SevenZipWriter(s, new SevenZipWriterOptions { SolidFileCount = 2, EncodeHeader = false }, leaveOpen: true), false)));
        cases.Add(new("7z", "7z AES", () => Container(s => new SevenZipWriter(s, new SevenZipWriterOptions { Password = "secret", RandomBytes = Fixed, KeyDerivationPower = 6 }, leaveOpen: true), false)));
        cases.Add(new("7z", "7z level 1, large", () => Container(s => new SevenZipWriter(s, new SevenZipWriterOptions { Level = 1 }, leaveOpen: true), false, [("large.bin", s_large.Value)])));
        cases.Add(new("7z", "7z far", () => Container(s => new SevenZipWriter(s, leaveOpen: true), false, [("far.bin", s_far.Value)])));
        return cases;
    }

    // Tar, cpio, ar, ISO, compound files and the Archive builder.
    private static List<Case> Others()
    {
        var cases = new List<Case>();
        foreach (TarFormat format in new[] { TarFormat.Ustar, TarFormat.Pax })
        {
            (string, byte[])[]? files = format == TarFormat.Pax ? null : Files()[..4];
            cases.AddRange(Both("containers", $"tar {format}", s => new TarWriter(s, new TarWriterOptions { Format = format }, leaveOpen: true), files));
        }

        foreach (CpioFormat format in Enum.GetValues<CpioFormat>())
        {
            cases.AddRange(Both("containers", $"cpio {format}", s => new CpioWriter(s, new CpioWriterOptions { Format = format }, leaveOpen: true)));
            cases.Add(new("containers", $"cpio {format}, inode set on one entry only", () =>
            {
                var ms = new MemoryStream();
                using (var writer = new CpioWriter(ms, new CpioWriterOptions { Format = format }, leaveOpen: true))
                {
                    writer.WriteEntry(new CpioEntry { Name = "a", ModifiedTime = s_time, Inode = 1 }, ReadOnlyMemory<byte>.Empty);
                    writer.WriteEntry(new CpioEntry { Name = "b", ModifiedTime = s_time }, ReadOnlyMemory<byte>.Empty);
                    writer.Finish();
                }

                return ms.ToArray();
            }));
        }

        (string, byte[])[] flat = [("a.txt", s_text.Value), ("a-name-longer-than-sixteen.bin", s_mixed.Value), ("with space", [1, 2, 3])];
        foreach (ArFormat format in Enum.GetValues<ArFormat>())
        {
            cases.AddRange(Both("containers", $"ar {format}", s => new ArWriter(s, new ArWriterOptions { Format = format }, leaveOpen: true), format == ArFormat.Common ? flat[..1] : flat));
        }

        cases.AddRange(Both("containers", "ar Gnu, name with a slash", s => new ArWriter(s, leaveOpen: true), [("d/f", [1, 2, 3])]));
        cases.AddRange(Both("containers", "iso", s => new IsoWriter(s, leaveOpen: true)));
        cases.AddRange(Both("containers", "iso plain", s => new IsoWriter(s, new IsoWriterOptions { Joliet = false, RockRidge = false }, leaveOpen: true), Files()[..2]));
        cases.Add(new("containers", "compound file, entries without times", CompoundWithoutTimes));
        cases.Add(new("containers", "compound file, stream entry with a modified time", () =>
            Container(s => new CompoundFileWriter(s, leaveOpen: true), false, [("s", [1, 2, 3])])));

        foreach (ArchiveFormat format in new[] { ArchiveFormat.Zip, ArchiveFormat.SevenZip, ArchiveFormat.Tar })
        {
            ArchiveCompression[] compressions = format == ArchiveFormat.Tar ? Enum.GetValues<ArchiveCompression>() : [ArchiveCompression.None];
            foreach (ArchiveCompression compression in compressions)
            {
                cases.Add(new("containers", $"Archive.Create {format} {compression}", () => Built(format, compression, Files())));
            }
        }

        foreach (ArchiveCompression compression in Enum.GetValues<ArchiveCompression>().Where(c => c != ArchiveCompression.None))
        {
            cases.Add(new("containers", $"Archive.Create single file {compression}", () => Built(ArchiveFormat.SingleStream, compression, [("one", s_mixed.Value)])));
        }

        // Over 1 MiB, the containers hand their codec the data in pieces: the buffer marks of each have to stay.
        (string, byte[])[] one = [("far.bin", s_far.Value)];
        foreach (ArchiveCompression compression in Enum.GetValues<ArchiveCompression>().Where(c => c != ArchiveCompression.None))
        {
            cases.Add(new("containers", $"Archive.Create Tar {compression}, far", () => Built(ArchiveFormat.Tar, compression, one)));
            cases.Add(new("containers", $"Archive.Create single file {compression}, far", () => Built(ArchiveFormat.SingleStream, compression, one)));
        }

        foreach (SevenZipMethod method in Enum.GetValues<SevenZipMethod>())
        {
            cases.AddRange(Both("7z", $"7z {method}, far", s => new SevenZipWriter(s, new SevenZipWriterOptions { Method = method }, leaveOpen: true), one));
        }

        return cases;
    }

    // A compound file whose stream entries carry no time: a time on a stream is written as zero.
    private static byte[] CompoundWithoutTimes()
    {
        var ms = new MemoryStream();
        using (var writer = new CompoundFileWriter(ms, leaveOpen: true))
        {
            foreach ((string name, byte[] data) in new[] { ("s", s_text.Value), ("dir/t", s_mixed.Value) })
            {
                writer.WriteEntry(new ArchiveEntry { Name = name, Size = data.Length }, (ReadOnlyMemory<byte>)data);
            }

            writer.Finish();
        }

        return ms.ToArray();
    }

    private static byte[] Built(ArchiveFormat? format, ArchiveCompression compression, (string Name, byte[] Data)[] files)
    {
        var ms = new MemoryStream();
        var builder = Archive.Create(ms, new ArchiveCreateOptions { Format = format, Compression = compression, LeaveOpen = true });
        foreach ((string name, byte[] data) in files)
        {
            builder.Add(Entry(name, data), data);
        }

        builder.Save();
        return ms.ToArray();
    }

    private static byte[] Join(params byte[][] parts)
    {
        var ms = new MemoryStream();
        foreach (byte[] part in parts)
        {
            ms.Write(part);
        }

        return ms.ToArray();
    }

    private static byte[] Write(Func<Stream, Stream> wrap, byte[] data, int piece)
    {
        var ms = new MemoryStream();
        using (Stream s = wrap(ms))
        {
            for (int at = 0; at < data.Length; at += Math.Min(piece, data.Length - at))
            {
                s.Write(data, at, Math.Min(piece, data.Length - at));
            }
        }

        return ms.ToArray();
    }

    private sealed class Pieces(byte[] data, int piece) : MemoryStream(data, writable: false)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, piece));

        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, piece)]);
    }

    private sealed class NoSeek(Stream inner) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    }
}
