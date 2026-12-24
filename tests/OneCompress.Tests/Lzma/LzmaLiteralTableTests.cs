using System.Buffers;
using RecursiveAI.OneCompress.Lzma;
using OneShot = RecursiveAI.OneCompress.Lzma.Lzma;

namespace RecursiveAI.OneCompress.Tests;

/// <summary>
/// Above lc + lp = 4 the decoder sets a literal table up when its context first comes up. These check that this changes no
/// output, that nothing of an earlier stream shows through, and that a short stream does not pay for every table.
/// </summary>
public class LzmaLiteralTableTests
{
    public static TheoryData<int, int> Settings => new() { { 5, 0 }, { 1, 4 }, { 8, 0 }, { 6, 2 }, { 8, 4 } };

    // Text-like stretches, noise and repeats, so that literals, matched literals and matches all occur in many contexts.
    private static byte[] Data(int seed, int length)
    {
        var random = new Random(seed);
        var data = new byte[length];
        for (int i = 0; i < length; i++)
        {
            data[i] = (i / 997 % 3) switch
            {
                0 => (byte)random.Next(256),
                1 => (byte)('a' + random.Next(5)),
                _ => i > 1500 && random.Next(40) != 0 ? data[i - 1200] : (byte)random.Next(256),
            };
        }

        return data;
    }

    private static byte[] Compress(byte[] data, int lc, int lp) =>
        OneShot.Compress(data, new LzmaOptions { Preset = 1, Lc = lc, Lp = lp });

    [Theory]
    [MemberData(nameof(Settings))]
    public void RoundTripsInOnePieceAndInSmallPieces(int lc, int lp)
    {
        foreach (int length in new[] { 0, 1, 40, 5_000, 300_000 })
        {
            byte[] data = Data(length, length);
            byte[] compressed = Compress(data, lc, lp);
            Assert.Equal(data, OneShot.Decompress(compressed));

            // A few bytes at a time: nearly every symbol is then cut by the end of the input, undone and decoded again.
            var decoder = new LzmaDecoder();
            var output = new MemoryStream();
            var chunk = new byte[333];
            var random = new Random(length);
            int at = 0;
            OperationStatus status;
            do
            {
                int given = Math.Min(random.Next(1, 4), compressed.Length - at);
                status = decoder.Decompress(compressed.AsSpan(at, given), chunk, out int consumed, out int written);
                at += consumed;
                output.Write(chunk, 0, written);
                Assert.NotEqual(OperationStatus.InvalidData, status);
                Assert.True(consumed > 0 || written > 0 || status == OperationStatus.Done, "no progress");
            }
            while (status != OperationStatus.Done);

            Assert.Equal(data, output.ToArray());
        }
    }

    [Fact]
    public void ADecoderCoreUsedBeforeDecodesLikeANewOne()
    {
        var core = new LzmaDecoderCore();
        (int Lc, int Lp, int Length)[] streams =
        [
            (8, 4, 200_000), (8, 4, 60), (3, 0, 50_000), (8, 4, 3_000), (0, 0, 2_000), (5, 0, 100_000), (8, 0, 9_000), (2, 2, 4_000), (6, 2, 70),
        ];
        for (int i = 0; i < streams.Length; i++)
        {
            (int lc, int lp, int length) = streams[i];
            byte[] data = Data(i, length);
            byte[] compressed = Compress(data, lc, lp);
            var output = new byte[length];

            core.Configure(lc, lp, 2);
            core.SetDictionary(System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(compressed.AsSpan(1)));
            core.ResetDictionary(length);
            core.ResetState();
            Assert.True(core.StartRangeDecoder(compressed.AsSpan(13, 5)));
            core.Decode(compressed.AsSpan(18), out _, output, out int written, length);

            Assert.Equal(length, written);
            Assert.Equal(data, output);
        }
    }

    [Fact]
    public void AShortStreamDoesNotAllocateEveryLiteralTable()
    {
        byte[] data = Data(1, 40);
        byte[] compressed = Compress(data, 8, 4);
        OneShot.Decompress(compressed); // what the runtime allocates once is not counted

        long before = GC.GetAllocatedBytesForCurrentThread();
        byte[] output = OneShot.Decompress(compressed);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(data, output);
        Assert.InRange(allocated, 0, 256 * 1024); // every table would be 6 MiB
    }
}
