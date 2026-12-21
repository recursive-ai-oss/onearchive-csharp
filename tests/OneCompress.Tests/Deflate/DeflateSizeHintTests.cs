using System.Buffers;
using RecursiveAI.OneCompress.Deflate;

namespace RecursiveAI.OneCompress.Tests;

/// <summary>A size hint only sizes buffers: the bytes are the ones the unhinted encoder writes, whether the hint is right, low or high, and when an encoder is reused.</summary>
public class DeflateSizeHintTests
{
    private static byte[] Compress(DeflateEncoder encoder, byte[] data, int pieceSize)
    {
        var result = new MemoryStream();
        var buffer = new byte[1 << 16];
        ReadOnlySpan<byte> rest = data;
        while (true)
        {
            ReadOnlySpan<byte> piece = rest.Length > pieceSize ? rest[..pieceSize] : rest;
            bool last = piece.Length == rest.Length;
            OperationStatus status;
            do
            {
                status = encoder.Compress(piece, buffer, out int consumed, out int written, last ? DeflateFlush.Finish : DeflateFlush.None);
                result.Write(buffer, 0, written);
                piece = piece[consumed..];
                rest = rest[consumed..];
            }
            while (status == OperationStatus.DestinationTooSmall);
            if (last)
            {
                return result.ToArray();
            }
        }
    }

    private static byte[] Decompress(byte[] compressed)
    {
        using var s = new System.IO.Compression.DeflateStream(new MemoryStream(compressed), System.IO.Compression.CompressionMode.Decompress);
        var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    public static TheoryData<int, int, long> Cases()
    {
        var data = new TheoryData<int, int, long>();
        foreach (int level in new[] { 1, 4, 6, 9, 12 })
        {
            // size, hint: right, low (also by more than the window), zero, too high and effectively unknown.
            foreach ((int size, long hint) in new (int, long)[]
            {
                (0, 0), (1, 1), (1, 0), (500, 500), (500, 100), (32_768, 32_768), (65_536, 65_535), (70_000, 1000), (600_000, 1000),
                (600_000, 0), (200_000, 200_000), (3_000_000, 3_000_000), (3_000_000, 10), (1000, 5_000_000), (5000, long.MaxValue),
            })
            {
                data.Add(level, size, hint);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void HintedOutputEqualsUnhintedOutput(int level, int size, long hint)
    {
        byte[] data = DeflateTestData.Text(level * 7 + size % 5, size);
        var options = new DeflateOptions { Level = level };
        byte[] expected = Compress(new DeflateEncoder(DeflateFormat.Raw, options), data, 1 << 22);
        foreach (int piece in new[] { 1 << 22, 4096 })
        {
            byte[] actual = Compress(new DeflateEncoder(DeflateFormat.Raw, options, hint), data, piece);
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"level {level}, {size} bytes, hint {hint}, pieces of {piece}");
        }

        Assert.Equal(data, Decompress(expected));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    [InlineData(9)]
    [InlineData(12)]
    public void ReusedEncoderWritesWhatANewOneWrites(int level)
    {
        var options = new DeflateOptions { Level = level };
        var reused = new DeflateEncoder(DeflateFormat.Raw, options, 100);
        foreach (int size in new[] { 100, 0, 70_000, 5, 300_000, 40_000, 1 })
        {
            byte[] data = DeflateTestData.Text(size % 11, size);
            reused.Reset();
            byte[] actual = Compress(reused, data, 1 << 22);
            byte[] expected = Compress(new DeflateEncoder(DeflateFormat.Raw, options), data, 1 << 22);
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"level {level}, {size} bytes");
            Assert.Equal(data, Decompress(actual));
        }
    }
}
