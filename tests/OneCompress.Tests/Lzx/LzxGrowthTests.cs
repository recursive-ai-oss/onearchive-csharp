using RecursiveAI.OneCompress.Lzx;

namespace RecursiveAI.OneCompress.Tests.Lzx;

/// <summary>The window follows the data decoded, whatever size the stream is declared to use.</summary>
public class LzxGrowthTests
{
    // Repeats at every distance up to the window, so that matches reach far back and wrap.
    private static byte[] Data(int length, int seed)
    {
        var random = new Random(seed);
        var data = new byte[length];
        for (int i = 0; i < length;)
        {
            int run = Math.Min(random.Next(1, 600), length - i);
            if (i > 0 && random.Next(3) != 0)
            {
                int back = random.Next(1, Math.Min(i, 1 << 21) + 1);
                for (int k = 0; k < run; k++, i++)
                {
                    data[i] = data[i - back];
                }
            }
            else
            {
                for (int k = 0; k < run; k++, i++)
                {
                    data[i] = (byte)random.Next(32);
                }
            }
        }

        return data;
    }

    private static List<byte[]> Encode(byte[] data, int windowBits) => LzxTestEncoder.Encode(data, new LzxTestEncoder.Settings
    {
        WindowBits = windowBits,
        Kinds = [LzxTestEncoder.Kind.Verbatim, LzxTestEncoder.Kind.Aligned, LzxTestEncoder.Kind.Uncompressed],
    });

    private static byte[] Decode(LzxDecoder decoder, List<byte[]> frames, int length)
    {
        var output = new byte[length];
        for (int i = 0, at = 0; i < frames.Count; i++, at += LzxDecoder.FrameSize)
        {
            decoder.DecodeFrame(frames[i], output.AsSpan(at, Math.Min(LzxDecoder.FrameSize, length - at)), out _);
        }

        return output;
    }

    [Theory]
    [InlineData(15, 100_000)]
    [InlineData(16, 1)]
    [InlineData(17, 32_768)]
    [InlineData(17, 32_769)]
    [InlineData(18, 70_000)]
    [InlineData(18, 700_000)]
    [InlineData(21, 300_000)]
    [InlineData(21, 2_097_152)]
    [InlineData(21, 5_000_000)]
    public void RoundTripsAcrossGrowthAndWrapAndAfterReset(int windowBits, int length)
    {
        var decoder = new LzxDecoder(windowBits);
        foreach (int seed in new[] { 1, 2 })
        {
            byte[] data = Data(length, seed);
            List<byte[]> frames = Encode(data, windowBits);
            decoder.Reset();
            Assert.Equal(data, Decode(decoder, frames, length));
        }
    }

    [Fact]
    public void AShortStreamAllocatesFarLessThanItsWindow()
    {
        byte[] data = Data(10, 1);
        List<byte[]> frames = Encode(data, 21);
        Decode(new LzxDecoder(21), frames, data.Length);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            Decode(new LzxDecoder(21), frames, data.Length);
        }

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 100L * 64 * 1024);
    }
}
