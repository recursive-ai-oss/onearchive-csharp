using System.Diagnostics;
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

    private static async Task<Exception?> ExtractError(byte[] packed, bool async = false, bool seekable = true)
    {
        using var temp = new TempDir();
        using Archive archive = Open(packed, seekable);
        return await Record.ExceptionAsync(async () =>
        {
            if (async)
            {
                await archive.ExtractAsync(temp.Combine("o"));
            }
            else
            {
                archive.Extract(temp.Combine("o"));
            }
        });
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
                Assert.Equal((await ExtractError(bad))!.GetType(), error.GetType());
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
        Assert.Null(await ExtractError(several));

        // Two whole archives concatenated: the first end marker ends the entries.
        Assert.Equal(expected, await ReadAll([.. one, .. one], async));

        // Far more zero padding after the end marker than one record.
        Assert.Equal(expected, await ReadAll(Compress(compression, [.. tar, .. new byte[4 << 20]]), async));
    }

    // Zero bytes after the data are padding (bsdtar pads piped output to 10240 bytes). xz keeps its own rule, stream
    // padding in multiples of four.
    [Theory]
    [MemberData(nameof(Formats))]
    public async Task ZeroPaddingAfterTheDataIsAccepted(ArchiveCompression compression, bool async)
    {
        byte[] tar = MakeTar();
        byte[] packed = Compress(compression, tar);
        byte[] two = [.. Compress(compression, tar.AsSpan(0, 3000)), .. Compress(compression, tar.AsSpan(3000))];
        byte[] file = Compress(compression, ContainerVectors.Big(60_000));
        foreach (int zeros in new[] { 1, 4, 511, 512, 10240, 1 << 20 })
        {
            bool refused = compression == ArchiveCompression.Xz && zeros % 4 != 0;
            foreach (byte[] data in new[] { packed, two, file })
            {
                byte[] padded = [.. data, .. new byte[zeros]];
                foreach (bool seekable in new[] { true, false })
                {
                    Exception? read = await Record.ExceptionAsync(() => ReadAll(padded, async, seekable));
                    Exception? extract = await ExtractError(padded, async, seekable);
                    if (refused)
                    {
                        Assert.IsType<CompressionFormatException>(read);
                        Assert.IsType<CompressionFormatException>(extract);
                    }
                    else
                    {
                        Assert.Null(read);
                        Assert.Null(extract);
                    }
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task OtherBytesAfterTheDataAreRefused(ArchiveCompression compression, bool async)
    {
        byte[] packed = Compress(compression, MakeTar());
        byte[][] tails =
        [
            [0x55],
            [.. "junk after the end"u8],
            [.. new byte[512], 0x55],
            [.. new byte[100_000], 0x55, .. new byte[16]],
        ];
        if (compression != ArchiveCompression.Xz)
        {
            // A member after the padding is refused; xz alone allows another stream after its stream padding.
            tails = [.. tails, [.. new byte[512], .. packed]];
        }

        foreach (byte[] tail in tails)
        {
            byte[] bad = [.. packed, .. tail];
            foreach (bool seekable in new[] { true, false })
            {
                await Assert.ThrowsAnyAsync<CompressionFormatException>(() => ReadAll(bad, async, seekable));
                Assert.IsAssignableFrom<CompressionFormatException>(await ExtractError(bad, async, seekable));
            }
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task WrongCheckValueFollowedByPaddingIsRefused(ArchiveCompression compression, bool async)
    {
        byte[] tar = MakeTar();
        byte[] bad = [.. WrongCheck(compression, Compress(compression, tar)), .. new byte[10240]];
        byte[] badFirstMember = [.. WrongCheck(compression, Compress(compression, tar.AsSpan(0, 3000))), .. Compress(compression, tar.AsSpan(3000)), .. new byte[10240]];
        foreach (byte[] data in new[] { bad, badFirstMember })
        {
            await Assert.ThrowsAnyAsync<CompressionFormatException>(() => ReadAll(data, async));
            Assert.IsAssignableFrom<CompressionFormatException>(await ExtractError(data, async, seekable: true));
        }
    }

    // The LZ4 legacy frame has no end mark; four zero bytes end it, so longer padding is padding here too.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ZeroPaddingAfterALegacyLz4FrameIsAccepted(bool async)
    {
        byte[] tar = MakeTar();
        var block = new List<byte> { 0xF0 };
        int rest = tar.Length - 15;
        for (; rest >= 255; rest -= 255)
        {
            block.Add(255);
        }

        block.Add((byte)rest);
        block.AddRange(tar);
        byte[] packed = [0x02, 0x21, 0x4C, 0x18, .. BitConverter.GetBytes(block.Count), .. block, .. new byte[10240]];
        // The legacy magic number is not detected, so the compression is named.
        var options = new ArchiveOpenOptions { Compression = ArchiveCompression.Lz4 };

        async Task<List<string>> Read(byte[] data)
        {
            using Archive archive = Archive.Open(new MemoryStream(data), options);
            using ArchiveReader reader = archive.OpenReader();
            var names = new List<string>();
            while ((async ? await reader.GetNextEntryAsync() : reader.GetNextEntry()) is { } entry)
            {
                names.Add(entry.Name);
            }

            return names;
        }

        Assert.Equal(["a.bin", "b.bin"], await Read(packed));
        await Assert.ThrowsAnyAsync<CompressionFormatException>(() => Read([.. packed, 0x55]));

        using var temp = new TempDir();
        using Archive whole = Archive.Open(new MemoryStream(packed), options);
        Assert.Equal(2, whole.Extract(temp.Combine("o")).EntriesExtracted);
    }

    // The codecs' own entry points still refuse the padding.
    [Fact]
    public void PublicCodecStreamsKeepRefusingPadding()
    {
        byte[] data = ContainerVectors.Big(1000);
        byte[] Padded(ArchiveCompression c) => [.. Compress(c, data), .. new byte[512]];
        Assert.Throws<CompressionFormatException>(() => GZip.Decompress(Padded(ArchiveCompression.Gzip)));
        Assert.Throws<CompressionFormatException>(() => Zstd.Decompress(Padded(ArchiveCompression.Zstd)));
        Stream[] streams =
        [
            new DeflateCodecStream(new MemoryStream(Padded(ArchiveCompression.Gzip)), DeflateFormat.GZip),
            new ZstdStream(new MemoryStream(Padded(ArchiveCompression.Zstd))),
            new Lz4Stream(new MemoryStream(Padded(ArchiveCompression.Lz4))),
            new BZip2Stream(new MemoryStream(Padded(ArchiveCompression.Bzip2))),
            new LzipStream(new MemoryStream(Padded(ArchiveCompression.Lzip))),
        ];
        foreach (Stream stream in streams)
        {
            using (stream)
            {
                Assert.ThrowsAny<CompressionException>(() => stream.CopyTo(Stream.Null));
            }
        }
    }

    // Piped output of the real tool, padded as it writes it.
    [Theory]
    [Trait("Category", "Interop")]
    [InlineData("-z")]
    [InlineData("--zstd")]
    [InlineData("--lz4")]
    [InlineData("-J")]
    [InlineData("-j")]
    [InlineData("--lzip")]
    public async Task BsdTarPipedOutputReadsAndExtracts(string flag)
    {
        Assert.SkipUnless(Tools.InteropEnabled, "set ONEARCHIVE_INTEROP=1 to run interop tests");
        using var temp = new TempDir();
        Directory.CreateDirectory(temp.Combine("d"));
        File.WriteAllBytes(temp.Combine("d/a.bin"), ContainerVectors.Big(100_000));
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("ONEARCHIVE_BSDTAR") ?? "bsdtar", [flag, "-cf", "-", "d"])
        {
            WorkingDirectory = temp.Combine("."),
            RedirectStandardOutput = true,
        };
        using Process tool = Process.Start(start)!;
        var piped = new MemoryStream();
        await tool.StandardOutput.BaseStream.CopyToAsync(piped);
        await tool.WaitForExitAsync();
        Assert.Equal(0, tool.ExitCode);
        byte[] packed = piped.ToArray();
        TestContext.Current.TestOutputHelper?.WriteLine($"{flag}: {packed.Length} bytes, last {packed[^1]}");

        foreach (bool async in new[] { false, true })
        {
            Assert.Contains("d/a.bin", await ReadAll(packed, async));
            Assert.Null(await ExtractError(packed, async, seekable: true));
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
