using System.Buffers;
using RecursiveAI.OneCompress.BZip2;

namespace RecursiveAI.OneCompress.Tests;

/// <summary>The decoder's buffers follow the data, whatever block size the header declares.</summary>
public class BZip2GrowthTests
{
    // Text-like bytes (many short symbols), then long runs of one byte (few symbols that stand for many).
    private static byte[] Data(int length, int seed)
    {
        var random = new Random(seed);
        var data = new byte[length];
        for (int i = 0; i < length;)
        {
            int run = random.Next(8) == 0 ? random.Next(1, 20_000) : 1;
            byte value = (byte)random.Next(seed % 2 == 0 ? 256 : 7);
            data.AsSpan(i, Math.Min(run, length - i)).Fill(value);
            i += run;
        }

        return data;
    }

    private static byte[] Decode(BZip2Decoder decoder, byte[] stream, int chunk)
    {
        var output = new MemoryStream();
        var buffer = new byte[chunk];
        int consumed = 0;
        OperationStatus status;
        do
        {
            status = decoder.Decompress(stream.AsSpan(consumed, Math.Min(chunk, stream.Length - consumed)), buffer, out int c, out int w);
            consumed += c;
            output.Write(buffer, 0, w);
            Assert.False(status == OperationStatus.NeedMoreData && consumed == stream.Length, "truncated");
        }
        while (status != OperationStatus.Done);

        return output.ToArray();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4095)]
    [InlineData(4096)]
    [InlineData(4097)]
    [InlineData(32_769)]
    [InlineData(262_145)]
    [InlineData(2_000_000)]
    public void EverySizeAroundAGrowthStepRoundTrips(int length)
    {
        foreach (int seed in new[] { 1, 2 })
        {
            byte[] data = Data(length, seed);
            byte[] stream = RecursiveAI.OneCompress.BZip2.BZip2.Compress(data);
            Assert.Equal(data, Decode(new BZip2Decoder(), stream, 1 << 16));
            Assert.Equal(data, Decode(new BZip2Decoder(), stream, 777));
        }
    }

    [Fact]
    public void ATinyStreamAllocatesFarLessThanItsBlockSize()
    {
        byte[] stream = RecursiveAI.OneCompress.BZip2.BZip2.Compress("hello"u8, new BZip2Options { Level = 9 });
        Decode(new BZip2Decoder(), stream, 1024);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            Decode(new BZip2Decoder(), stream, 1024);
        }

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 100L * 100 * 1024);
    }

    [Fact]
    public void AReusedDecoderGivesWhatAFreshOneGives()
    {
        var reused = new BZip2Decoder();
        foreach (int length in new[] { 5, 300_000, 10, 1_500_000, 0, 40_000, 3 })
        {
            byte[] data = Data(length, length + 1);
            byte[] stream = RecursiveAI.OneCompress.BZip2.BZip2.Compress(data);
            reused.Reset();
            Assert.Equal(data, Decode(reused, stream, 1 << 15));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ABlockLargerThanItsDeclaredSizeIsRefusedWhateverTheDecoderKept(bool usedBefore)
    {
        // Written as level 9, then relabelled level 1: the one block holds more than 100,000 symbols.
        // Random bytes, so that the run-length stages cannot shorten the block.
        byte[] data = new byte[300_000];
        new Random(1).NextBytes(data);
        byte[] stream = RecursiveAI.OneCompress.BZip2.BZip2.Compress(data, new BZip2Options { Level = 9 });
        var decoder = new BZip2Decoder();
        if (usedBefore)
        {
            Decode(decoder, stream, 1 << 16);
            decoder.Reset();
        }

        stream[3] = (byte)'1';
        var error = Assert.Throws<CompressionFormatException>(() => Decode(decoder, stream, 1 << 16));
        Assert.Contains("100000", error.Message, StringComparison.Ordinal);
    }
}
