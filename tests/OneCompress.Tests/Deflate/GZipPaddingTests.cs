using System.Buffers;
using RecursiveAI.OneCompress.Deflate;

namespace RecursiveAI.OneCompress.Tests;

/// <summary>Zero bytes after the last gzip member are padding; anything else after a member is trailing data.</summary>
public class GZipPaddingTests
{
    private static readonly byte[] s_data = [.. Enumerable.Range(0, 3000).Select(i => (byte)(i % 37))];

    private static byte[] Member => GZip.Compress(s_data);

    // At most the given number of bytes a read, so that the padding arrives apart from the member.
    private sealed class Pieces(byte[] data, int size) : MemoryStream(data, writable: false)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, size));

        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, size)]);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(Read(buffer.Span));
    }

    private static byte[] Streamed(byte[] file, int piece, DeflateDecompressionOptions? options = null)
    {
        using var stream = new DeflateCodecStream(new Pieces(file, piece), DeflateFormat.GZip, options);
        var output = new MemoryStream();
        stream.CopyTo(output);
        return output.ToArray();
    }

    // Feeds the decoder a piece at a time, as a caller of the middle tier does.
    private static byte[] Decoded(byte[] file, int piece)
    {
        var decoder = new DeflateDecoder(DeflateFormat.GZip);
        var output = new byte[2 * s_data.Length + 1];
        int at = 0;
        int written = 0;
        while (at < file.Length)
        {
            OperationStatus status = decoder.Decompress(file.AsSpan(at, Math.Min(piece, file.Length - at)), output.AsSpan(written), out int c, out int w);
            Assert.NotEqual(OperationStatus.DestinationTooSmall, status);
            at += c;
            written += w;
        }

        decoder.ThrowIfIncomplete();
        return output[..written];
    }

    private static IEnumerable<int> Splits(int length) => [1, 2, 7, Member.Length, Member.Length + 1, length];

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(512)]
    [InlineData(100_000)]
    public async Task ZerosAfterTheLastMemberAreAccepted(int zeros)
    {
        byte[] file = [.. Member, .. Member, .. new byte[zeros]];
        byte[] expected = [.. s_data, .. s_data];
        Assert.Equal(expected, GZip.Decompress(file));
        var buffer = new byte[expected.Length];
        Assert.True(GZip.TryDecompress(file, buffer, out int n));
        Assert.Equal(expected, buffer[..n]);
        foreach (int piece in zeros > 1000 ? [1000, file.Length] : Splits(file.Length))
        {
            Assert.Equal(expected, Decoded(file, piece));
            Assert.Equal(expected, Streamed(file, piece));
            var output = new MemoryStream();
            await using var stream = new DeflateCodecStream(new Pieces(file, piece), DeflateFormat.GZip);
            await stream.CopyToAsync(output, TestContext.Current.CancellationToken);
            Assert.Equal(expected, output.ToArray());
        }
    }

    [Theory]
    [InlineData("a member")]
    [InlineData("text")]
    public void AnythingElseAfterThePaddingIsTrailingData(string what)
    {
        byte[] member = Member;
        byte[] after = what == "text" ? "xx"u8.ToArray() : member;
        foreach (int zeros in new[] { 1, 40 })
        {
            byte[] file = [.. member, .. new byte[zeros], .. after];
            Assert.Equal(member.Length + zeros, Assert.Throws<CompressionFormatException>(() => GZip.Decompress(file)).Offset);
            foreach (int piece in Splits(file.Length))
            {
                Assert.Equal(member.Length + zeros, Assert.Throws<CompressionFormatException>(() => Decoded(file, piece)).Offset);
                Assert.Throws<CompressionFormatException>(() => Streamed(file, piece));
            }

            var allow = new DeflateDecompressionOptions { AllowTrailingData = true };
            Assert.Equal(s_data, GZip.Decompress(file, allow));
            foreach (int piece in Splits(file.Length))
            {
                Assert.Equal(s_data, Streamed(file, piece, allow));
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(1000)]
    public void OnlyZerosAreNotAGzipFile(int zeros)
    {
        var file = new byte[zeros];
        Assert.Throws<CompressionFormatException>(() => GZip.Decompress(file));
        foreach (int piece in new[] { 1, zeros })
        {
            Assert.Throws<CompressionFormatException>(() => Decoded(file, piece));
            Assert.Throws<CompressionFormatException>(() => Streamed(file, piece));
        }
    }

    [Fact]
    public void ZlibAndRawDeflateTakeNoPadding()
    {
        byte[] zlib = [.. ZLib.Compress(s_data), 0, 0];
        byte[] raw = [.. Deflate.Deflate.Compress(s_data), 0, 0];
        Assert.Throws<CompressionFormatException>(() => ZLib.Decompress(zlib));
        Assert.Throws<CompressionFormatException>(() => Deflate.Deflate.Decompress(raw));
    }
}
