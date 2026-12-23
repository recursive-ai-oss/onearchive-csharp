using RecursiveAI.OneCompress.BZip2;
using RecursiveAI.OneCompress.Brotli;
using RecursiveAI.OneCompress.Deflate;
using RecursiveAI.OneCompress.Lz4;
using RecursiveAI.OneCompress.Lzip;
using RecursiveAI.OneCompress.Lzma;
using RecursiveAI.OneCompress.Lzx;
using RecursiveAI.OneCompress.Ppmd;
using RecursiveAI.OneCompress.Xz;
using RecursiveAI.OneCompress.Zstd;

namespace RecursiveAI.OneCompress.Tests;

/// <summary>The one-call decompressors with an output limit of zero: they end, with a limit error if there is any output.</summary>
public class ZeroOutputLimitTests
{
    private static readonly byte[] One = [42];

    public static TheoryData<string> Codecs => new(
        "deflate", "zlib", "gzip", "zstd", "zstd-seekable", "lz4", "lz4-block", "lz4-prefixed", "brotli",
        "lzma", "lzma2", "xz", "lzip", "bzip2", "deflate64", "ppmd-h", "ppmd-i", "zstd-streamed", "lz4-streamed");

    [Theory]
    [MemberData(nameof(Codecs))]
    public async Task OneByteOfOutputPassesAZeroLimit(string codec)
    {
        (byte[] compressed, Func<byte[], byte[]> decompress) = Make(codec, One);
        CompressionLimitException e = await Assert.ThrowsAsync<CompressionLimitException>(() => Bounded(() => decompress(compressed)));
        Assert.Equal("MaxOutputSize", e.LimitName);
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public async Task EmptyOutputFitsAZeroLimit(string codec)
    {
        (byte[] compressed, Func<byte[], byte[]> decompress) = Make(codec, []);
        Assert.Empty(await Bounded(() => decompress(compressed)));
    }

    [Theory]
    [InlineData("deflate")]
    [InlineData("zlib")]
    [InlineData("gzip")]
    public async Task SpanOverloadEndsAtAZeroLimit(string codec)
    {
        byte[] compressed = Make(codec, One).Compressed;
        var options = new DeflateDecompressionOptions { MaxOutputSize = 0 };

        bool Try(int room) => codec switch
        {
            "deflate" => Deflate.Deflate.TryDecompress(compressed, new byte[room], out _, options),
            "zlib" => ZLib.TryDecompress(compressed, new byte[room], out _, options),
            _ => GZip.TryDecompress(compressed, new byte[room], out _, options),
        };

        await Assert.ThrowsAsync<CompressionLimitException>(() => Bounded(() => Try(16)));
        Assert.False(await Bounded(() => Try(0)));
    }

    // An empty stored block, and an empty fixed-Huffman block.
    [Theory]
    [InlineData(new byte[] { 1, 0, 0, 0xFF, 0xFF })]
    [InlineData(new byte[] { 3, 0 })]
    public async Task HandWrittenEmptyDeflateStreamsFitAZeroLimit(byte[] compressed)
    {
        var options = new DeflateDecompressionOptions { MaxOutputSize = 0 };
        Assert.Empty(await Bounded(() => Deflate.Deflate.Decompress(compressed, options)));
    }

    [Fact]
    public async Task OutputInALaterGZipMemberPassesAZeroLimit()
    {
        byte[] compressed = [.. GZip.Compress([]), .. GZip.Compress(One)];
        var options = new DeflateDecompressionOptions { MaxOutputSize = 0 };
        CompressionLimitException e = await Assert.ThrowsAsync<CompressionLimitException>(() => Bounded(() => GZip.Decompress(compressed, options)));
        Assert.Equal("MaxOutputSize", e.LimitName);
    }

    [Theory]
    [InlineData("deflate")]
    [InlineData("zlib")]
    [InlineData("gzip")]
    [InlineData("lzma")]
    [InlineData("lzma2")]
    [InlineData("xz")]
    [InlineData("lzip")]
    public void NegativeLimitIsRefused(string codec)
    {
        (byte[] compressed, _) = Make(codec, One);
        var options = new DeflateDecompressionOptions { MaxOutputSize = -1 };
        Assert.Throws<ArgumentOutOfRangeException>(() => codec switch
        {
            "deflate" => Deflate.Deflate.Decompress(compressed, options),
            "zlib" => ZLib.Decompress(compressed, options),
            "gzip" => GZip.Decompress(compressed, options),
            "lzma" => Lzma.Lzma.Decompress(compressed, new() { MaxOutputSize = -1 }),
            "lzma2" => Lzma2.Decompress(compressed, 0, new() { MaxOutputSize = -1 }),
            "xz" => Xz.Xz.Decompress(compressed, new() { MaxOutputSize = -1 }),
            _ => Lzip.Lzip.Decompress(compressed, new() { MaxOutputSize = -1 }),
        });
    }

    [Fact]
    public void NegativeLimitIsRefusedWhenADecoderOrStreamIsMade()
    {
        var lzma = new LzmaDecompressionOptions { MaxOutputSize = -1 };
        var xz = new XzDecompressionOptions { MaxOutputSize = -1 };
        var lzip = new LzipDecompressionOptions { MaxOutputSize = -1 };
        Action[] made =
        [
            () => _ = new LzmaDecoder(lzma),
            () => _ = new Lzma2Decoder(0, lzma),
            () => _ = new XzDecoder(xz),
            () => _ = new LzipDecoder(lzip),
            () => _ = new LzmaStream(new MemoryStream(), lzma),
            () => _ = new XzStream(new MemoryStream(), xz),
            () => _ = new LzipStream(new MemoryStream(), lzip),
        ];
        foreach (Action make in made)
        {
            Assert.Throws<ArgumentOutOfRangeException>(make);
        }
    }

    private static byte[] Streamed(byte[] data, Func<MemoryStream, Stream> wrap)
    {
        var packed = new MemoryStream();
        using (Stream encoder = wrap(packed))
        {
            encoder.Write(data);
        }

        return packed.ToArray();
    }

    // PPMd with an unknown size checks the limit before it reads the end marker, so an empty stream states its size.
    private static long Stated(byte[] data) => data.Length == 0 ? 0 : -1;

    // Each call gets its own thread and a deadline, so a regression fails the test instead of stalling the run. The deadline
    // only guards against a hang: it is far longer than any of these calls takes on a loaded machine.
    private static Task<T> Bounded<T>(Func<T> call) =>
        Task.Factory.StartNew(call, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
            .WaitAsync(TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken);

    private static (byte[] Compressed, Func<byte[], byte[]> Decompress) Make(string codec, byte[] data)
    {
        switch (codec)
        {
            case "deflate":
                return (Deflate.Deflate.Compress(data), c => Deflate.Deflate.Decompress(c, new() { MaxOutputSize = 0 }));
            case "zlib":
                return (ZLib.Compress(data), c => ZLib.Decompress(c, new() { MaxOutputSize = 0 }));
            case "gzip":
                return (GZip.Compress(data), c => GZip.Decompress(c, new() { MaxOutputSize = 0 }));
            case "zstd":
                return (Zstd.Zstd.Compress(data), c => Zstd.Zstd.Decompress(c, new() { MaxOutputSize = 0 }));
            case "zstd-streamed": // no declared content size, so the output buffer grows from nothing
                return (Streamed(data, s => new ZstdStream(s, new ZstdCompressionOptions(), leaveOpen: true)), c => Zstd.Zstd.Decompress(c, new() { MaxOutputSize = 0 }));
            case "lz4-streamed":
                return (Streamed(data, s => new Lz4Stream(s, new Lz4CompressionOptions(), leaveOpen: true)), c => Lz4.Lz4.Decompress(c, new() { MaxOutputSize = 0 }));
            case "zstd-seekable":
                return (ZstdSeekable.Compress(data), c => ZstdSeekable.Decompress(c, new() { Decompression = new() { MaxOutputSize = 0 } }));
            case "lz4":
                return (Lz4.Lz4.Compress(data), c => Lz4.Lz4.Decompress(c, new() { MaxOutputSize = 0 }));
            case "lz4-block":
                return (Lz4Block.Compress(data), c => Lz4Block.Decompress(c, new() { MaxOutputSize = 0 }));
            case "lz4-prefixed":
                return ([(byte)data.Length, .. Lz4Block.Compress(data)], c => Lz4PrefixedBlock.Decompress(c, new() { MaxOutputSize = 0 }));
            case "brotli":
                return (Brotli.Brotli.Compress(data), c => Brotli.Brotli.Decompress(c, new() { MaxOutputSize = 0 }));
            case "lzma":
                return (Lzma.Lzma.Compress(data), c => Lzma.Lzma.Decompress(c, new() { MaxOutputSize = 0 }));
            case "lzma2":
                byte[] packed = Lzma2.Compress(data, out byte property);
                return (packed, c => Lzma2.Decompress(c, property, new() { MaxOutputSize = 0 }));
            case "xz":
                return (Xz.Xz.Compress(data), c => Xz.Xz.Decompress(c, new() { MaxOutputSize = 0 }));
            case "lzip":
                return (Lzip.Lzip.Compress(data), c => Lzip.Lzip.Decompress(c, new() { MaxOutputSize = 0 }));
            case "bzip2":
                return (BZip2.BZip2.Compress(data), c => BZip2.BZip2.Decompress(c, new() { MaxOutputSize = 0 }));
            case "deflate64":
                return (Deflate64.Deflate64.Compress(data), c => Deflate64.Deflate64.Decompress(c, new() { MaxOutputSize = 0 }));
            case "ppmd-h":
                return (PpmdH.Compress(data), c => PpmdH.Decompress(c, new() { MaxOutputSize = 0, OutputSize = Stated(data) }));
            default:
                return (PpmdI.Compress(data), c => PpmdI.Decompress(c, new() { MaxOutputSize = 0, OutputSize = Stated(data) }));
        }
    }

    [Fact]
    public void ANegativeOutputLimitIsAnArgumentError()
    {
        static void Refused(Action action) => Assert.Throws<ArgumentOutOfRangeException>(action);

        byte[] data = [1, 2, 3, 4, 5];
        Refused(() => _ = new BrotliDecoder(new BrotliDecompressionOptions { MaxOutputSize = -1 }));
        Refused(() => _ = new BZip2Decoder(new BZip2DecompressionOptions { MaxOutputSize = -1 }));
        Refused(() => _ = new PpmdHDecoder(new PpmdHDecompressionOptions { MaxOutputSize = -1 }));
        Refused(() => _ = new PpmdIDecoder(new PpmdIDecompressionOptions { MaxOutputSize = -1 }));
        Refused(() => Lz4Block.Decompress(Lz4Block.Compress(data), new Lz4BlockOptions { MaxOutputSize = -1 }));
        Refused(() => Lz4PrefixedBlock.Decompress([5, .. Lz4Block.Compress(data)], new Lz4BlockOptions { MaxOutputSize = -1 }));
        Refused(() => global::RecursiveAI.OneCompress.Lzx.Lzx.Decompress(data, 15, 5, new LzxDecompressionOptions { MaxOutputSize = -1 }));
    }
}
