using System.Buffers;
using RecursiveAI.OneCompress.Ppmd;

namespace RecursiveAI.OneCompress.Tests;

/// <summary>
/// A decoder that threw, or reported invalid data, stopped part way through a symbol: its model must not be entered again, because
/// it reads its memory without bounds checks.
/// </summary>
public class PpmdAfterFailureTests
{
    private static readonly byte[] s_data = PpmdRoundTripTests.Sample(6000, 5);

    private static byte[] Encode(bool variantI) => variantI
        ? PpmdI.Compress(s_data, new PpmdIOptions { Order = 6, MemorySize = 1 << 20 })
        : PpmdH.Compress(s_data, new PpmdHOptions { Order = 6, MemorySize = 1 << 20 });

    private delegate OperationStatus Step(ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written, bool isFinalBlock);

    private static Step Decoder(bool variantI, long size)
    {
        if (variantI)
        {
            return new PpmdIDecoder(new PpmdIDecompressionOptions { Order = 6, MemorySize = 1 << 20, OutputSize = size, MaxOutputSize = 1 << 20 }).Decompress;
        }

        return new PpmdHDecoder(new PpmdHDecompressionOptions { Order = 6, MemorySize = 1 << 20, OutputSize = size, MaxOutputSize = 1 << 20 }).Decompress;
    }

    private static void AssertRefused(Action call)
    {
        var ex = Assert.Throws<CompressionFormatException>(call);
        Assert.Contains("after decoding failed", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryCallAfterAThrowOrInvalidDataIsRefused(bool variantI)
    {
        byte[] good = Encode(variantI);
        var rng = new Random(3);
        var output = new byte[1 << 17];
        int failures = 0;
        for (int i = 0; i < 2000; i++)
        {
            byte[] bad = (byte[])good.Clone();
            bad[rng.Next(bad.Length)] ^= (byte)(1 << rng.Next(8));
            if ((i & 1) == 0)
            {
                bad = bad[..rng.Next(bad.Length)];
            }

            Step decoder = Decoder(variantI, (i & 2) == 0 ? s_data.Length : -1);
            try
            {
                if (decoder(bad, output, out _, out _, isFinalBlock: true) != OperationStatus.InvalidData)
                {
                    continue;
                }
            }
            catch (CompressionException)
            {
            }

            failures++;
            for (int again = 0; again < 3; again++)
            {
                AssertRefused(() => decoder(good.AsSpan(rng.Next(good.Length)), output, out _, out _, isFinalBlock: again == 2));
            }
        }

        Assert.True(failures > 500);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStreamThatThrewThrowsAgain(bool variantI)
    {
        byte[] good = Encode(variantI);
        byte[] cut = good[..(good.Length / 2)];
        using var stream = variantI
            ? new PpmdStream(new MemoryStream(cut), new PpmdIDecompressionOptions { Order = 6, MemorySize = 1 << 20, OutputSize = s_data.Length })
            : new PpmdStream(new MemoryStream(cut), new PpmdHDecompressionOptions { Order = 6, MemorySize = 1 << 20, OutputSize = s_data.Length });
        Assert.Throws<CompressionFormatException>(() => stream.CopyTo(Stream.Null));
        var buffer = new byte[100];
        AssertRefused(() => _ = stream.Read(buffer, 0, buffer.Length));
        AssertRefused(() => stream.CopyTo(Stream.Null));
    }

    // The raw models are public too: after the end marker or invalid data they answer -2 until Reset.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARawModelStaysStoppedUntilReset(bool variantI)
    {
        var rng = new Random(9);
        var noise = new byte[4000];
        var h = new PpmdHModel(6, 1 << 20);
        var i = new PpmdIModel(6, 1 << 20);
        int stops = 0;
        for (int round = 0; round < 300; round++)
        {
            rng.NextBytes(noise);
            noise[0] = 0;
            noise[1] &= 0x7F;
            int pos = 0;
            if (variantI)
            {
                i.Reset();
                i.StartDecoding(noise, ref pos);
            }
            else
            {
                h.Reset();
                h.StartDecoding(noise, ref pos);
            }

            int symbol = 0;
            while (symbol >= 0)
            {
                symbol = variantI ? i.DecodeSymbol(noise, ref pos) : h.DecodeSymbol(noise, ref pos);
            }

            if (symbol == -3)
            {
                continue;
            }

            stops++;
            for (int again = 0; again < 20; again++)
            {
                int from = 0;
                Assert.Equal(-2, variantI ? i.DecodeSymbol(noise, ref from) : h.DecodeSymbol(noise, ref from));
                Assert.Equal(0, from);
            }
        }

        Assert.True(stops > 100);
    }
}
