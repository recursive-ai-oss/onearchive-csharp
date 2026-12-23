using RecursiveAI.OneCompress.Brotli;
using RecursiveAI.OneCompress.BZip2;
using RecursiveAI.OneCompress.Deflate;
using RecursiveAI.OneCompress.Deflate64;
using RecursiveAI.OneCompress.Lzip;
using RecursiveAI.OneCompress.Lzma;
using RecursiveAI.OneCompress.Xz;
using RecursiveAI.OneCompress.Zstd;

namespace RecursiveAI.OneCompress.Tests;

public class StreamSplitTests
{
    private static readonly byte[] s_data = "split me, split me again, and once more"u8.ToArray();

    private static readonly string s_once = Convert.ToHexString(s_data);
    private static readonly string s_twice = s_once + s_once;

    // Bytes that follow one finished stream: nothing, a second stream, junk, zeros, and pieces of a gzip magic.
    private static IEnumerable<byte[]> Tails(byte[] stream) =>
    [
        [], stream, [0x1F], [0x1F, 0x8B], [0x1F, 0x00], [0x78], "junk"u8.ToArray(), [0], new byte[9], [0, 0, 0x1F], [0, .. stream],
    ];

    [Theory]
    [InlineData(DeflateFormat.Raw)]
    [InlineData(DeflateFormat.ZLib)]
    public void DeflateAndZLibEndAfterOneStreamHoweverTheInputIsSplit(DeflateFormat format)
    {
        byte[] stream = format == DeflateFormat.Raw ? Deflate.Deflate.Compress(s_data) : ZLib.Compress(s_data);
        var allow = new DeflateDecompressionOptions { AllowTrailingData = true };
        foreach (byte[] tail in Tails(stream))
        {
            string strict = StreamSplit.Outcome(s => new DeflateCodecStream(s, format), [.. stream, .. tail]);
            if (tail.Length == 0)
            {
                Assert.Equal(s_once, strict);
            }
            else
            {
                Assert.StartsWith(nameof(CompressionFormatException), strict);
            }

            Assert.Equal(s_once, StreamSplit.Outcome(s => new DeflateCodecStream(s, format, allow), [.. stream, .. tail]));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GZipMembersAndTrailingBytesReadTheSameHoweverTheInputIsSplit(bool allowTrailing)
    {
        byte[] member = GZip.Compress(s_data);
        var options = new DeflateDecompressionOptions { AllowTrailingData = allowTrailing };
        foreach (byte[] tail in Tails(member))
        {
            string outcome = StreamSplit.Outcome(s => new DeflateCodecStream(s, DeflateFormat.GZip, options), [.. member, .. tail]);
            string oneCall;
            try
            {
                oneCall = Convert.ToHexString(GZip.Decompress([.. member, .. tail], options));
            }
            catch (CompressionFormatException e)
            {
                oneCall = e.GetType().Name;
            }

            Assert.StartsWith(oneCall, outcome);
        }

        Assert.Equal(s_twice, StreamSplit.Outcome(s => new DeflateCodecStream(s, DeflateFormat.GZip, options), [.. member, .. member]));
    }

    [Fact]
    public void Deflate64EndsAfterOneStreamHoweverTheInputIsSplit()
    {
        byte[] stream = Deflate64.Deflate64.Compress(s_data);
        var allow = new Deflate64DecompressionOptions { AllowTrailingData = true };
        foreach (byte[] tail in Tails(stream))
        {
            string strict = StreamSplit.Outcome(s => new Deflate64Stream(s), [.. stream, .. tail]);
            if (tail.Length == 0)
            {
                Assert.Equal(s_once, strict);
            }
            else
            {
                Assert.StartsWith(nameof(CompressionFormatException), strict);
            }

            Assert.Equal(s_once, StreamSplit.Outcome(s => new Deflate64Stream(s, allow), [.. stream, .. tail]));
        }
    }

    [Fact]
    public void BrotliAndZstdReadTheSameHoweverTheInputIsSplit()
    {
        byte[] brotli = Brotli.Brotli.Compress(s_data);
        byte[] zstd = Zstd.Zstd.Compress(s_data);
        var allow = new BrotliDecompressionOptions { AllowTrailingData = true };
        foreach (byte[] tail in Tails(brotli))
        {
            string strict = StreamSplit.Outcome(s => new BrotliStream(s), [.. brotli, .. tail]);
            if (tail.Length == 0)
            {
                Assert.Equal(s_once, strict);
            }
            else
            {
                Assert.StartsWith(nameof(CompressionFormatException), strict);
                Assert.Throws<CompressionFormatException>(() => Brotli.Brotli.Decompress([.. brotli, .. tail]));
                Assert.Throws<CompressionFormatException>(() => Brotli.Brotli.TryDecompress([.. brotli, .. tail], new byte[s_data.Length], out _));
            }

            Assert.Equal(s_data, Brotli.Brotli.Decompress([.. brotli, .. tail], allow));
            Assert.Equal(s_once, StreamSplit.Outcome(s => new BrotliStream(s, allow), [.. brotli, .. tail]));
        }

        foreach (byte[] tail in Tails(zstd))
        {
            StreamSplit.Outcome(s => new ZstdStream(s), [.. zstd, .. tail]);
            StreamSplit.Outcome(s => new ZstdStream(s) { AllowZeroPadding = true }, [.. zstd, .. tail]);
        }

        Assert.Equal(s_twice, StreamSplit.Outcome(s => new ZstdStream(s), [.. zstd, .. zstd]));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void BZip2ReadsTheSameHoweverTheInputIsSplit(bool allowTrailing, bool allowPadding)
    {
        byte[] stream = BZip2.BZip2.Compress(s_data);
        var options = new BZip2DecompressionOptions { AllowTrailingData = allowTrailing };
        Func<Stream, Stream> open = s => new BZip2Stream(s, options) { AllowZeroPadding = allowPadding };
        byte[][] tails = [.. Tails(stream), [0x42], [0x42, 0x5A], [0x42, 0x5A, 0x68], "Bxxx"u8.ToArray(), "BZxx"u8.ToArray(), [0, 0, 0x42]];
        foreach (byte[] tail in tails)
        {
            string outcome = StreamSplit.Outcome(open, [.. stream, .. tail]);

            // Anything that does not start like a stream is trailing data when that is allowed.
            if (allowTrailing && tail.Length > 0 && !"BZh"u8.StartsWith(tail.AsSpan(0, Math.Min(3, tail.Length))))
            {
                Assert.Equal(s_once, outcome);
            }
        }

        Assert.Equal(s_twice, StreamSplit.Outcome(open, [.. stream, .. stream]));
    }

    // The outcome holds the message, which names the byte offset of the error.
    [Theory]
    [InlineData("lzma")]
    [InlineData("xz")]
    [InlineData("lzip")]
    public void LzmaFamilyErrorsNameTheSameOffsetHoweverTheInputIsSplit(string format)
    {
        (byte[] stream, Func<Stream, Stream> open, Func<Stream, Stream> lenient) = format switch
        {
            "lzma" => (Lzma.Lzma.Compress(s_data), (Func<Stream, Stream>)(s => new LzmaStream(s)),
                (Func<Stream, Stream>)(s => new LzmaStream(s, new LzmaDecompressionOptions { AllowTrailingData = true }))),
            "xz" => (Xz.Xz.Compress(s_data), s => new XzStream(s), s => new XzStream(s, new XzDecompressionOptions { AllowTrailingData = true })),
            _ => (Lzip.Lzip.Compress(s_data), s => new LzipStream(s) { AllowZeroPadding = true },
                s => new LzipStream(s, new LzipDecompressionOptions { AllowTrailingData = true }) { AllowZeroPadding = true }),
        };

        foreach (byte[] tail in Tails(stream))
        {
            StreamSplit.Outcome(open, [.. stream, .. tail]);
            StreamSplit.Outcome(lenient, [.. stream, .. tail]);
        }

        // Damage and truncation inside the stream, too.
        for (int at = 0; at < stream.Length; at += 3)
        {
            byte[] damaged = [.. stream];
            damaged[at] ^= 0x5A;
            StreamSplit.Outcome(open, damaged);
            StreamSplit.Outcome(open, stream[..at]);
        }
    }
}
