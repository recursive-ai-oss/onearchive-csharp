using RecursiveAI.OneCompress;
using RecursiveAI.OneCompress.Brotli;
using RecursiveAI.OneCompress.BZip2;
using RecursiveAI.OneCompress.Deflate;
using RecursiveAI.OneCompress.Lz4;
using RecursiveAI.OneCompress.Lzip;
using RecursiveAI.OneCompress.Xz;
using RecursiveAI.OneCompress.Zstd;

namespace RecursiveAI.OneArchive.Tests;

/// <summary>
/// Reading a compressed archive entry by entry: the compression format's check values (RFC 1952 section 2.3.1, RFC 8878
/// section 3.1.1, the LZ4 frame, xz, bzip2 and lzip formats) come after the tar end marker, and are verified when the
/// reader reaches the end of the entries.
/// </summary>
public class CompressedTarCheckTests
{
    public static TheoryData<ArchiveCompression, bool> Formats()
    {
        var data = new TheoryData<ArchiveCompression, bool>();
        foreach (var c in new[] { ArchiveCompression.Gzip, ArchiveCompression.Zstd, ArchiveCompression.Lz4, ArchiveCompression.Xz, ArchiveCompression.Bzip2, ArchiveCompression.Lzip })
        {
            data.Add(c, false);
            data.Add(c, true);
        }

        return data;
    }

    private static byte[] Compress(ArchiveCompression compression, ReadOnlySpan<byte> data) => compression switch
    {
        ArchiveCompression.Gzip => GZip.Compress(data),
        ArchiveCompression.Zstd => Zstd.Compress(data, new ZstdCompressionOptions { Checksum = true }),
        ArchiveCompression.Lz4 => Lz4.Compress(data),
        ArchiveCompression.Xz => Xz.Compress(data),
        ArchiveCompression.Bzip2 => BZip2.Compress(data),
        ArchiveCompression.Lzip => Lzip.Compress(data),
        _ => throw new ArgumentOutOfRangeException(nameof(compression)),
    };

    // Two files and the end marker, padded to a 10240-byte record as tar writes it.
    private static byte[] MakeTar()
    {
        var tar = new MemoryStream();
        foreach (var (name, size) in new[] { ("a.bin", 5000), ("b.bin", 700) })
        {
            tar.Write(RawTar.Header(name, '0', size));
            byte[] content = new byte[(size + 511) / 512 * 512];
            for (int i = 0; i < size; i++)
            {
                content[i] = (byte)((i * 31) ^ (i >> 8));
            }

            tar.Write(content);
        }

        tar.Write(new byte[1024]);
        tar.Write(new byte[10240 - (tar.Length % 10240)]);
        return tar.ToArray();
    }

    // Damages a stored check value and leaves the compressed data alone.
    private static byte[] WrongCheck(ArchiveCompression compression, byte[] packed)
    {
        byte[] bad = [.. packed];
        int at = compression switch
        {
            ArchiveCompression.Gzip => bad.Length - 8,  // CRC32, then ISIZE
            ArchiveCompression.Zstd => bad.Length - 1,  // Content_Checksum
            ArchiveCompression.Lz4 => bad.Length - 1,   // content checksum
            ArchiveCompression.Xz => bad.Length - 12 - XzIndexSize(bad) - 1, // the last block's check
            ArchiveCompression.Bzip2 => bad.Length - 2, // stream CRC (bit-aligned)
            ArchiveCompression.Lzip => bad.Length - 20, // CRC32, data size, member size
            _ => throw new ArgumentOutOfRangeException(nameof(compression)),
        };
        bad[at] ^= 0x10;
        return bad;
    }

    private static int XzIndexSize(byte[] xz) => (BitConverter.ToInt32(xz, xz.Length - 8) + 1) * 4;

    private static Archive Open(byte[] packed, bool seekable) =>
        Archive.Open(seekable ? new MemoryStream(packed) : new ForwardOnly(packed));

    private static async Task<List<string>> ReadAll(byte[] packed, bool async, bool seekable = true, bool readContent = true)
    {
        var names = new List<string>();
        using Archive archive = Open(packed, seekable);
        using ArchiveReader reader = archive.OpenReader();
        while ((async ? await reader.GetNextEntryAsync() : reader.GetNextEntry()) is { } entry)
        {
            names.Add(entry.Name);
            if (readContent)
            {
                using Stream content = reader.OpenEntryStream();
                if (async)
                {
                    await content.CopyToAsync(Stream.Null);
                }
                else
                {
                    content.CopyTo(Stream.Null);
                }
            }
        }

        // Asking again after a verified end stays at the end.
        Assert.Null(async ? await reader.GetNextEntryAsync() : reader.GetNextEntry());
        return names;
    }

    private static Exception? ExtractError(byte[] packed)
    {
        using var temp = new TempDir();
        return Record.Exception(() => Archive.Extract(new MemoryStream(packed), temp.Combine("o")));
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task WrongCheckValueFailsAtTheEndOfTheEntries(ArchiveCompression compression, bool async)
    {
        byte[] bad = WrongCheck(compression, Compress(compression, MakeTar()));

        foreach (bool seekable in new[] { true, false })
        {
            foreach (bool readContent in new[] { true, false })
            {
                var error = await Assert.ThrowsAnyAsync<CompressionFormatException>(() => ReadAll(bad, async, seekable, readContent));
                Assert.Equal(ExtractError(bad)!.GetType(), error.GetType());
            }
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task TruncatedTrailerFailsAtTheEndOfTheEntries(ArchiveCompression compression, bool async)
    {
        byte[] packed = Compress(compression, MakeTar());
        foreach (int cut in new[] { 1, 4, 8 })
        {
            await Assert.ThrowsAnyAsync<CompressionFormatException>(() => ReadAll(packed[..^cut], async));
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task IntactArchivesRead(ArchiveCompression compression, bool async)
    {
        byte[] tar = MakeTar();
        string[] expected = ["a.bin", "b.bin"];
        byte[] one = Compress(compression, tar);
        Assert.Equal(expected, await ReadAll(one, async));
        Assert.Equal(expected, await ReadAll(one, async, seekable: false));
        Assert.Equal(expected, await ReadAll(one, async, readContent: false));

        // One tar cut across several members, frames or streams, inside an entry and inside the trailing padding.
        byte[] several = [.. Compress(compression, tar.AsSpan(0, 3000)), .. Compress(compression, tar.AsSpan(3000, 6000)), .. Compress(compression, tar.AsSpan(9000))];
        Assert.Equal(expected, await ReadAll(several, async));
        Assert.Null(ExtractError(several));

        // Two whole archives concatenated: the first end marker ends the entries.
        Assert.Equal(expected, await ReadAll([.. one, .. one], async));

        // Far more zero padding after the end marker than one record.
        Assert.Equal(expected, await ReadAll(Compress(compression, [.. tar, .. new byte[4 << 20]]), async));
    }

    // Zero bytes after the compressed stream are accepted or refused as the format's decoder has it; reading entry by
    // entry agrees with extraction.
    [Theory]
    [MemberData(nameof(Formats))]
    public async Task PaddingAfterTheCompressedStreamMatchesExtraction(ArchiveCompression compression, bool async)
    {
        byte[] packed = Compress(compression, MakeTar());
        foreach (int zeros in new[] { 1, 4, 512, 10240 })
        {
            byte[] padded = [.. packed, .. new byte[zeros]];
            Exception? extract = ExtractError(padded);
            Exception? read = await Record.ExceptionAsync(() => ReadAll(padded, async));
            Assert.Equal(extract?.GetType(), read?.GetType());
            TestContext.Current.TestOutputHelper?.WriteLine($"{compression} +{zeros} zeros: {extract?.Message ?? "accepted"}");
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task StoppingEarlyChecksNothing(ArchiveCompression compression, bool async)
    {
        byte[] bad = WrongCheck(compression, Compress(compression, MakeTar()));
        using Archive archive = Open(bad, seekable: true);
        ArchiveReader reader = archive.OpenReader();
        Assert.Equal("a.bin", (async ? await reader.GetNextEntryAsync() : reader.GetNextEntry())!.Name);
        if (async)
        {
            await reader.DisposeAsync();
        }
        else
        {
            reader.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task ASingleCompressedFileIsVerifiedWhenItsContentIsSkipped(ArchiveCompression compression, bool async)
    {
        byte[] packed = Compress(compression, ContainerVectors.Big(60_000));
        Assert.Single(await ReadAll(packed, async, readContent: false));
        Assert.Single(await ReadAll(packed, async));
        byte[] bad = WrongCheck(compression, packed);
        await Assert.ThrowsAnyAsync<CompressionFormatException>(() => ReadAll(bad, async, readContent: false));
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task CancellingTheFinalCheckDoesNotSkipIt(ArchiveCompression compression, bool async)
    {
        if (!async)
        {
            return;
        }

        byte[] bad = WrongCheck(compression, Compress(compression, MakeTar()));
        using var cancel = new CancellationTokenSource();
        var source = new ForwardOnly(bad);
        using Archive archive = Archive.Open(source);
        using ArchiveReader reader = archive.OpenReader();
        Assert.NotNull(await reader.GetNextEntryAsync());
        Assert.NotNull(await reader.GetNextEntryAsync());
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await reader.GetNextEntryAsync(cancel.Token));
        await Assert.ThrowsAnyAsync<CompressionFormatException>(async () => await reader.GetNextEntryAsync());
    }

    // Brotli (RFC 7932) stores no check value; what the end of the entries can still report is a cut-off stream.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACutOffBrotliTarFailsAtTheEndOfTheEntries(bool async)
    {
        byte[] packed = Brotli.Compress(MakeTar());
        string[] expected = ["a.bin", "b.bin"];
        using (var archive = Archive.Open(new MemoryStream(packed), new ArchiveOpenOptions { Compression = ArchiveCompression.Brotli }))
        {
            using ArchiveReader reader = archive.OpenReader();
            var names = new List<string>();
            while ((async ? await reader.GetNextEntryAsync() : reader.GetNextEntry()) is { } entry)
            {
                names.Add(entry.Name);
            }

            Assert.Equal(expected, names);
        }

        await Assert.ThrowsAnyAsync<CompressionFormatException>(async () =>
        {
            using var archive = Archive.Open(new MemoryStream(packed[..^1]), new ArchiveOpenOptions { Compression = ArchiveCompression.Brotli });
            using ArchiveReader reader = archive.OpenReader();
            while ((async ? await reader.GetNextEntryAsync() : reader.GetNextEntry()) is not null)
            {
            }
        });
    }

    private sealed class ForwardOnly(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }
}
