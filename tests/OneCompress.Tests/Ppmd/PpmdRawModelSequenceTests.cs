using RecursiveAI.OneCompress.Ppmd;

namespace RecursiveAI.OneCompress.Tests;

/// <summary>
/// The raw models read their memory without bounds checks, so a call that does not follow from the calls before it must be
/// refused, or work, and must never run on a model that is part way through an update.
/// </summary>
public class PpmdRawModelSequenceTests
{
    private static readonly byte[] s_data = PpmdRoundTripTests.Sample(40_000, 11);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AModelThatDecodedEncodesAfterReset(bool variantI)
    {
        var random = new byte[64];
        new Random(1).NextBytes(random);
        random[0] = 0;
        var h = new PpmdHModel(6, 1 << 16);
        var i = new PpmdIModel(6, 1 << 16);
        int pos = 0;
        if (variantI)
        {
            i.StartDecoding(random, ref pos);
            i.Reset();
            i.StartEncoding();
        }
        else
        {
            h.StartDecoding(random, ref pos);
            h.Reset();
            h.StartEncoding();
        }

        var packed = new MemoryStream();
        foreach (byte b in s_data)
        {
            if (variantI)
            {
                i.EncodeSymbol(b);
                packed.Write(i.PendingOutput);
                i.ConsumeOutput(i.PendingOutput.Length);
            }
            else
            {
                h.EncodeSymbol(b);
                packed.Write(h.PendingOutput);
                h.ConsumeOutput(h.PendingOutput.Length);
            }
        }
    }

    [Theory]
    [InlineData(false, -1)]
    [InlineData(true, -1)]
    [InlineData(false, 256)]
    [InlineData(true, 256)]
    public void NothingIsEncodedAfterTheEndMarker(bool variantI, int last)
    {
        Action<int> encode;
        if (variantI)
        {
            var model = new PpmdIModel(6, 1 << 16);
            model.StartEncoding();
            encode = model.EncodeSymbol;
        }
        else
        {
            var model = new PpmdHModel(6, 1 << 16);
            model.StartEncoding();
            encode = model.EncodeSymbol;
        }

        foreach (byte b in s_data.AsSpan(0, 3000))
        {
            encode(b);
        }

        if (last > 255)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => encode(last));
            return;
        }

        encode(last);
        Assert.Throws<InvalidOperationException>(() => encode('a'));
    }
}
