using System.Buffers;
using RecursiveAI.OneCompress.Brotli;
using RecursiveAI.OneCompress.Lz4;
using RecursiveAI.OneCompress.Zstd;

namespace RecursiveAI.OneCompress.Tests;

/// <summary>Ordinary loops around the end of a stream: every output size, and calls made again after the end.</summary>
public class FinishedStreamAttackTests
{
    private delegate OperationStatus Step(ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written, bool isFinalBlock);

    // The usual loop: call until Done. However small the output, one frame comes out, the same as with room to spare.
    private static byte[] UntilDone(Step step, byte[] input, int room)
    {
        var output = new MemoryStream();
        byte[] buffer = new byte[room];
        int at = 0;
        for (int calls = 0; calls < 100_000; calls++)
        {
            OperationStatus status = step(input.AsSpan(at), buffer, out int consumed, out int written, true);
            at += consumed;
            output.Write(buffer, 0, written);
            if (status == OperationStatus.Done)
            {
                return output.ToArray();
            }
        }

        throw new InvalidOperationException("never done");
    }

    [Fact]
    public void EveryDestinationSizeGivesOneFrame()
    {
        foreach (int length in (int[])[0, 1, 100, 5000])
        {
            byte[] input = Enumerable.Range(0, length).Select(i => (byte)(i % 37)).ToArray();
            byte[] zstd = UntilDone(new ZstdEncoder().Compress, input, 10_000);
            byte[] lz4 = UntilDone(new Lz4Encoder().Compress, input, 100_000);
            for (int room = 1; room <= zstd.Length + 2; room++)
            {
                Assert.Equal(zstd, UntilDone(new ZstdEncoder().Compress, input, room));
            }

            for (int room = 1; room <= lz4.Length + 2; room++)
            {
                Assert.Equal(lz4, UntilDone(new Lz4Encoder().Compress, input, room));
            }
        }
    }

    // A whole brotli stream offered in pieces of every size, with output room of several sizes, never counts as trailing data.
    [Fact]
    public void ValidBrotliNeverCountsAsTrailingData()
    {
        var random = new Random(5);
        foreach (int length in (int[])[0, 1, 40, 3000, 70_000])
        {
            byte[] input = Enumerable.Range(0, length).Select(i => (byte)(random.Next(4) == 0 ? random.Next(256) : i % 11)).ToArray();
            byte[] packed = Brotli.Brotli.Compress(input);
            foreach (int piece in (int[])[1, 2, 3, 7, 8, 9, 63, 4096, int.MaxValue])
            {
                foreach (int room in (int[])[1, 5, 1000, 100_000])
                {
                    var decoder = new BrotliDecoder();
                    var output = new MemoryStream();
                    byte[] buffer = new byte[room];
                    int at = 0;
                    OperationStatus status;
                    do
                    {
                        status = decoder.Decompress(packed.AsSpan(at, Math.Min(piece, packed.Length - at)), buffer, out int consumed, out int written);
                        at += consumed;
                        output.Write(buffer, 0, written);
                    }
                    while (status != OperationStatus.Done && (at < packed.Length || status == OperationStatus.DestinationTooSmall));

                    Assert.Equal((OperationStatus.Done, packed.Length), (status, at));
                    Assert.Equal(input, output.ToArray());
                    Assert.Equal(OperationStatus.Done, decoder.Decompress([], buffer, out _, out _));
                }
            }
        }
    }

    // Meta-blocks far larger than what has been produced when their header is read, so the ring has to grow inside one.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(9)]
    public void LargeBrotliMetaBlocksDecodeWhileTheRingGrows(int quality)
    {
        var random = new Random(quality);
        foreach (int length in (int[])[65_537, 200_000, 1_500_000, 6_000_000])
        {
            foreach (int kind in (int[])[0, 1, 2])
            {
                byte[] input = new byte[length];
                for (int i = 0; i < length; i++)
                {
                    input[i] = kind == 0 ? (byte)random.Next(256) : kind == 1 ? (byte)0 : (byte)(i < 70_000 || random.Next(50) == 0 ? random.Next(256) : input[i - 65_000]);
                }

                byte[] packed = new byte[System.IO.Compression.BrotliEncoder.GetMaxCompressedLength(length)];
                Assert.True(System.IO.Compression.BrotliEncoder.TryCompress(input, packed, out int size, quality, 24));
                foreach (int piece in (int[])[4093, int.MaxValue])
                {
                    var decoder = new BrotliDecoder();
                    var output = new MemoryStream();
                    byte[] buffer = new byte[piece == 4093 ? 70_001 : length];
                    int at = 0;
                    OperationStatus status;
                    do
                    {
                        status = decoder.Decompress(packed.AsSpan(at, Math.Min(piece, size - at)), buffer, out int consumed, out int written);
                        at += consumed;
                        output.Write(buffer, 0, written);
                    }
                    while (status != OperationStatus.Done && status != OperationStatus.InvalidData && (at < size || status == OperationStatus.DestinationTooSmall));

                    Assert.Equal(OperationStatus.Done, status);
                    Assert.True(input.AsSpan().SequenceEqual(output.ToArray()), $"length {length}, kind {kind}, piece {piece}");
                }
            }
        }
    }
}
