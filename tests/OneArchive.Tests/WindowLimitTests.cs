using System.Buffers.Binary;
using RecursiveAI.OneArchive.SevenZip;
using RecursiveAI.OneArchive.Zip;
using RecursiveAI.OneCompress;
using RecursiveAI.OneCompress.Brotli;
using RecursiveAI.OneCompress.Checksums;
using RecursiveAI.OneCompress.Lzip;
using RecursiveAI.OneCompress.Lzma;
using RecursiveAI.OneCompress.Xz;
using RecursiveAI.OneCompress.Zstd;

namespace RecursiveAI.OneArchive.Tests;

/// <summary>
/// The default window limit admits what the common tools write at their highest levels, and costs nothing for a stream that only
/// claims such a window: decoders grow their windows with the data they produce.
/// </summary>
[Collection(nameof(LargeMemory))]
public class WindowLimitTests
{
    private const long Window = ArchiveLimits.DefaultMaxWindowSize;

    // Far below any claimed window, far above what decoding a few bytes needs.
    private const long Allowance = 6 << 20;

    private static readonly byte[] s_data = "a few bytes of content"u8.ToArray();

    [Theory]
    [InlineData("a.tar.zst", 20)]
    [InlineData("a.tar.zst", 22)]
    [InlineData("a.tar.xz", 7)]
    [InlineData("a.tar.br", 24)]
    public void TheDefaultLimitsReadHighLevelsAndLargeWindows(string name, int level)
    {
        byte[] tar = new RawTar().Entry("big", data: ContainerVectors.Big(9 << 20)).End();
        byte[] packed = level switch
        {
            20 or 22 => Zstd.Compress(tar, new ZstdCompressionOptions { Level = level }),
            7 => Xz.Compress(tar, new XzCompressionOptions { Lzma = new LzmaOptions { Preset = 7 } }),
            _ => Brotli.Compress(tar, new BrotliOptions { Quality = 1, WindowBits = 24 }),
        };
        using var temp = new TempDir();
        Archive.Extract(new MemoryStream(packed), temp.Combine("o"), new ArchiveExtractOptions { FileName = name });
        Assert.Equal(9 << 20, new FileInfo(temp.Combine("o/big")).Length);
    }

    // Streams of a few bytes whose headers claim the largest window the default admits.
    private static byte[] Claiming(string codec)
    {
        switch (codec)
        {
            case "zstd":
                // RFC 8878 3.1.1: no content size, window descriptor 2^27, one raw last block.
                return [0x28, 0xB5, 0x2F, 0xFD, 0x00, 0x88, (byte)((s_data.Length << 3) | 1), 0, 0, .. s_data];
            case "brotli":
                // RFC 7932 9.1, 9.2: a 24-bit window and an uncompressed meta-block claiming 2^24 bytes; only a few follow.
                return [0xCF, 0xFF, 0xFF, 0xFF, .. s_data];
            case "xz":
                byte[] xz = Xz.Compress(s_data);
                xz[16] = 30; // the LZMA2 dictionary property for 2^27
                BinaryPrimitives.WriteUInt32LittleEndian(xz.AsSpan(20), Crc32.Compute(xz.AsSpan(12, 8)));
                return xz;
            case "lzip":
                byte[] lz = Lzip.Compress(s_data);
                lz[5] = 27;
                return lz;
            default:
                byte[] lzma = Lzma.Compress(s_data);
                BinaryPrimitives.WriteUInt32LittleEndian(lzma.AsSpan(1), (uint)Window);
                return lzma;
        }
    }

    private static long Allocated(Action action)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    [Theory]
    [InlineData("zstd")]
    [InlineData("xz")]
    [InlineData("lzip")]
    [InlineData("lzma")]
    [InlineData("brotli")]
    public void AClaimedWindowIsNotReservedOneShot(string codec)
    {
        byte[] packed = Claiming(codec);
        long bytes = Allocated(() =>
        {
            try
            {
                byte[] result = codec switch
                {
                    "zstd" => Zstd.Decompress(packed, new ZstdDecompressionOptions { MaxWindowSize = Window }),
                    "xz" => Xz.Decompress(packed, new XzDecompressionOptions { MaxDictionarySize = Window }),
                    "lzip" => Lzip.Decompress(packed, new LzipDecompressionOptions { MaxDictionarySize = Window }),
                    "lzma" => Lzma.Decompress(packed, new LzmaDecompressionOptions { MaxDictionarySize = Window }),
                    _ => Brotli.Decompress(packed),
                };
                Assert.Equal(s_data, result);
            }
            catch (CompressionFormatException) when (codec == "brotli")
            {
            }
        });
        Assert.True(bytes < Allowance, $"{codec} allocated {bytes} bytes");
    }

    [Theory]
    [InlineData("zstd", "a.zst")]
    [InlineData("xz", "a.xz")]
    [InlineData("lzip", "a.lz")]
    [InlineData("brotli", "a.br")]
    public void AClaimedWindowIsNotReservedStreaming(string codec, string name)
    {
        byte[] packed = Claiming(codec);
        long bytes = Allocated(() =>
        {
            try
            {
                using Archive archive = Archive.Open(new MemoryStream(packed), new ArchiveOpenOptions { FileName = name });
                using Stream s = archive.OpenEntry(archive.Entries[0]);
                s.CopyTo(Stream.Null);
            }
            catch (CompressionFormatException) when (codec == "brotli")
            {
            }
        });
        Assert.True(bytes < Allowance, $"{codec} allocated {bytes} bytes");
    }

    [Theory]
    [InlineData("zstd", ZipMethod.Zstd)]
    [InlineData("xz", ZipMethod.Xz)]
    [InlineData("lzma", ZipMethod.Lzma)]
    public void AClaimedWindowIsNotReservedInAZipEntry(string codec, ZipMethod method)
    {
        byte[] packed = Claiming(codec);
        if (method == ZipMethod.Lzma)
        {
            // APPNOTE 5.8.8: version, property size, then the 5 property bytes and the stream, without the .lzma size field.
            packed = [9, 20, 5, 0, .. packed.AsSpan(0, 5), .. packed.AsSpan(13)];
        }

        var zip = new MemoryStream();
        using (var w = new ZipWriter(zip, leaveOpen: true))
        {
            var raw = new ZipRawEntry { RawName = "f"u8.ToArray(), Method = method, Crc32 = Crc32.Compute(s_data), CompressedSize = packed.Length, UncompressedSize = s_data.Length };
            w.WriteRawEntry(raw, new MemoryStream(packed));
        }

        var result = new MemoryStream(s_data.Length);
        long bytes = Allocated(() =>
        {
            using var r = new ZipReader(new MemoryStream(zip.ToArray()));
            Assert.NotNull(r.GetNextEntry());
            using Stream s = r.OpenEntryStream();
            s.CopyTo(result);
        });
        Assert.Equal(s_data, result.ToArray());
        Assert.True(bytes < Allowance, $"{codec} allocated {bytes} bytes");
    }

    [Theory]
    [InlineData(SevenZipMethod.Lzma)]
    [InlineData(SevenZipMethod.Lzma2)]
    public void AClaimedDictionaryIsNotReservedInASevenZipFolder(SevenZipMethod method)
    {
        var packed = new MemoryStream();
        var options = new SevenZipWriterOptions { Method = method, Lzma = new LzmaOptions { DictionarySize = (uint)Window } };
        using (var w = new SevenZipWriter(packed, options, leaveOpen: true))
        {
            w.WriteEntry(new ArchiveEntry { Name = "f", Size = s_data.Length }, s_data);
        }

        var result = new MemoryStream(s_data.Length);
        long bytes = Allocated(() =>
        {
            using var r = new SevenZipReader(new MemoryStream(packed.ToArray()), new SevenZipReaderOptions { MaxDictionarySize = Window });
            Assert.NotNull(r.GetNextEntry());
            using Stream s = r.OpenEntryStream();
            s.CopyTo(result);
        });
        Assert.Equal(s_data, result.ToArray());
        Assert.True(bytes < Allowance, $"{method} allocated {bytes} bytes");
    }
}
