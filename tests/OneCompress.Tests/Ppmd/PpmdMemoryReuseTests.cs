using System.Buffers;
using RecursiveAI.OneCompress.Ppmd;

namespace RecursiveAI.OneCompress.Tests.Ppmd;

/// <summary>
/// A decoder can be given memory another one used. Nothing in it may reach the output: decoding over zeroed and over junk-filled
/// memory gives the same bytes and the same errors, and the memory comes back zeroed.
/// </summary>
public class PpmdMemoryReuseTests
{
    private const int DataLength = 120_000;

    private sealed record Model(bool VariantI, int Order, int Memory, PpmdRestoreMethod Restore = PpmdRestoreMethod.Restart);

    // Small models fill up many times over the data (restarts, cut-offs, glued free blocks); the large ones never do.
    private static readonly Model[] Models =
    [
        new(false, 2, 2048),
        new(false, 6, 4099),
        new(false, 16, 1 << 16),
        new(false, 8, 1 << 18),
        new(false, 8, 1 << 24),
        new(true, 2, 1 << 16),
        new(true, 8, (1 << 16) + 1),
        new(true, 16, 1 << 17, PpmdRestoreMethod.CutOff),
        new(true, 6, 1 << 16, PpmdRestoreMethod.CutOff),
        new(true, 8, 1 << 24, PpmdRestoreMethod.CutOff),
    ];

    private static byte[] Data(int kind)
    {
        var random = new Random(kind + 1);
        var data = new byte[DataLength];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = kind switch
            {
                0 => (byte)"the quick brown fox jumps over the lazy dog. "[(i + random.Next(3)) % 45],
                1 => (byte)random.Next(256),
                2 => (byte)(i / 1000),
                _ => (i / 7000 % 2) == 0 ? (byte)random.Next(8) : (byte)random.Next(256),
            };
        }

        return data;
    }

    private static byte[] Compress(Model m, byte[] data) => m.VariantI
        ? PpmdI.Compress(data, new PpmdIOptions { Order = m.Order, MemorySize = m.Memory, RestoreMethod = m.Restore })
        : PpmdH.Compress(data, new PpmdHOptions { Order = m.Order, MemorySize = m.Memory });

    // The valid stream, and ways of damaging it.
    private static IEnumerable<byte[]> Variants(byte[] stream)
    {
        yield return stream;
        var random = new Random(stream.Length);
        foreach (int cut in new[] { 0, 3, 7, stream.Length / 3, stream.Length - 2 })
        {
            yield return stream[..Math.Clamp(cut, 0, stream.Length)];
        }

        foreach (int at in new[] { 1, 6, 20, stream.Length / 4, stream.Length / 2, stream.Length - 6 })
        {
            byte[] bad = (byte[])stream.Clone();
            bad[Math.Clamp(at, 0, bad.Length - 1)] ^= (byte)(1 << random.Next(8));
            yield return bad;
        }

        byte[] noise = new byte[4000];
        random.NextBytes(noise);
        noise[0] = 0;
        yield return noise;
    }

    private static int Length(int memory) => (memory + 3) & ~3;

    private static (byte[] Output, string Error, byte[]? Returned) Decode(Model m, byte[] stream, long size, byte[]? memory)
    {
        byte[]? returned = null;
        PpmdDecoderCore core = m.VariantI
            ? new PpmdIDecoder(new PpmdIDecompressionOptions { Order = m.Order, MemorySize = m.Memory, RestoreMethod = m.Restore, OutputSize = size }, memory).Core
            : new PpmdHDecoder(new PpmdHDecompressionOptions { Order = m.Order, MemorySize = m.Memory, OutputSize = size }, memory).Core;
        core.ReturnMemoryTo(given => returned = given);
        var output = new MemoryStream();
        var chunk = new byte[1 << 14];
        int consumed = 0;
        string error = string.Empty;
        try
        {
            while (output.Length < 2 * DataLength)
            {
                OperationStatus status = core.Decompress(stream.AsSpan(consumed), chunk, out int c, out int w, isFinalBlock: true);
                consumed += c;
                output.Write(chunk, 0, w);
                if (status == OperationStatus.Done)
                {
                    break;
                }
            }
        }
        catch (CompressionException e)
        {
            error = $"{e.GetType().Name}: {e.Message}";
        }

        core.Release();
        return (output.ToArray(), error, returned);
    }

    private static byte[] Junk(int length, int kind)
    {
        var memory = new byte[length];
        if (kind == 0)
        {
            new Random(length).NextBytes(memory);
        }
        else
        {
            memory.AsSpan().Fill((byte)(kind == 1 ? 0xFF : 0x01));
        }

        return memory;
    }

    public static TheoryData<int, int> Cases()
    {
        var cases = new TheoryData<int, int>();
        for (int m = 0; m < Models.Length; m++)
        {
            for (int kind = 0; kind < 4; kind++)
            {
                cases.Add(m, kind);
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void JunkMemoryChangesNothingAndReturnedMemoryIsZero(int model, int kind)
    {
        Model m = Models[model];
        byte[] data = Data(kind);
        byte[] stream = Compress(m, data);
        bool large = m.Memory > 1 << 20;
        int variant = 0;
        foreach (byte[] s in Variants(stream))
        {
            // A 16 MiB model is slow to fill with junk and to check: the valid stream and a few damaged ones are enough.
            if (large && variant++ % 4 != 0)
            {
                continue;
            }

            foreach (long size in new long[] { data.Length, -1 })
            {
                var fresh = Decode(m, s, size, null);
                Assert.Equal(-1, fresh.Returned!.AsSpan().IndexOfAnyExcept((byte)0));
                if (s == stream && size >= 0)
                {
                    Assert.Equal(string.Empty, fresh.Error);
                    Assert.Equal(data, fresh.Output);
                }

                for (int junk = 0; junk < (large ? 1 : 3); junk++)
                {
                    // Sometimes longer than the model needs, as memory left by a larger one is.
                    var over = Decode(m, s, size, Junk(Length(m.Memory) + (junk * 1000), junk));
                    Assert.Equal(fresh.Error, over.Error);
                    Assert.True(fresh.Output.AsSpan().SequenceEqual(over.Output), "output differs over junk memory");
                }
            }
        }
    }

    [Fact]
    public void OneArrayPassedFromModelToModelStaysZeroAndDecodesRight()
    {
        var memory = new byte[1 << 24];
        var random = new Random(7);
        for (int i = 0; i < 40; i++)
        {
            Model m = Models[random.Next(Models.Length)];
            byte[] data = Data(random.Next(4))[..random.Next(1, DataLength)];
            byte[] stream = Compress(m, data);
            if (i % 3 == 2)
            {
                stream = stream[..(stream.Length / 2)];
            }

            var result = Decode(m, stream, data.Length, memory);
            Assert.Same(memory, result.Returned);
            Assert.Equal(-1, memory.AsSpan().IndexOfAnyExcept((byte)0));
            if (i % 3 != 2)
            {
                Assert.Equal(data, result.Output);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GivingMemoryBackCostsWhatWasDecodedNotTheModelSize(bool variantI)
    {
        var m = new Model(variantI, 8, 1 << 26);
        byte[] data = Data(0)[..19];
        var memory = new byte[m.Memory];
        memory.AsSpan().Fill(0xA5);
        var result = Decode(m, Compress(m, data), data.Length, memory);
        Assert.Equal(data, result.Output);

        // What is zero now is what was cleared.
        int cleared = memory.Length - System.MemoryExtensions.Count(memory.AsSpan(), (byte)0xA5);
        Assert.InRange(cleared, 1, 8 * 1024);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReleasedDecoderRefusesToGoOnAndGivesMemoryBackOnce(bool variantI)
    {
        byte[] data = Data(0);
        var m = new Model(variantI, 6, 1 << 16);
        byte[] stream = Compress(m, data);
        int returns = 0;
        PpmdDecoderCore core = variantI
            ? new PpmdIDecoder(new PpmdIDecompressionOptions { Order = m.Order, MemorySize = m.Memory, OutputSize = data.Length }).Core
            : new PpmdHDecoder(new PpmdHDecompressionOptions { Order = m.Order, MemorySize = m.Memory, OutputSize = data.Length }).Core;
        core.ReturnMemoryTo(_ => returns++);
        var output = new byte[100];
        core.Decompress(stream, output, out int consumed, out _, isFinalBlock: true);
        core.Release();
        core.Release();
        Assert.Equal(1, returns);
        Assert.Throws<ObjectDisposedException>(() => core.Decompress(stream.AsSpan(consumed), output, out _, out _, isFinalBlock: true));
    }

    // A model at the smallest size starts over every few symbols; starting over must not allocate a model.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RestartsAllocateNothing(bool variantI)
    {
        var m = new Model(variantI, 6, variantI ? 1 << 16 : 2048);
        byte[] data = Data(1);
        byte[] stream = Compress(m, data);
        Assert.Equal(data, Decode(m, stream, data.Length, null).Output); // warm up: what the runtime allocates once is not counted
        PpmdDecoderCore core = variantI
            ? new PpmdIDecoder(new PpmdIDecompressionOptions { Order = m.Order, MemorySize = m.Memory, OutputSize = data.Length }).Core
            : new PpmdHDecoder(new PpmdHDecompressionOptions { Order = m.Order, MemorySize = m.Memory, OutputSize = data.Length }).Core;
        var output = new byte[data.Length];
        core.Decompress(stream, output.AsSpan(0, 1000), out int consumed, out int written, isFinalBlock: true);
        long before = GC.GetAllocatedBytesForCurrentThread();
        core.Decompress(stream.AsSpan(consumed), output.AsSpan(written), out _, out _, isFinalBlock: true);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 32 * 1024); // far less than one model
        Assert.Equal(data, output);
    }
}
