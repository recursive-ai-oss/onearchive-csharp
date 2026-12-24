using RecursiveAI.OneCompress.Ppmd;

namespace RecursiveAI.OneCompress.Tests.Ppmd;

/// <summary>
/// Gluing free blocks writes a guard at the low allocation pointer. These inputs end with nothing allocated over the last
/// guard, so clearing the memory has to reach one unit past the pointer.
/// </summary>
public class PpmdGuardMemoryTests
{
    [Theory]
    [InlineData(2514)]
    [InlineData(4631)]
    [InlineData(6505)]
    [InlineData(6939)]
    [InlineData(8497)]
    public void TheGuardAtTheLowPointerIsCleared(int seed)
    {
        var random = new Random(seed);
        int order = 2 + random.Next(10);
        int memorySize = 2048 + random.Next(3000);
        int length = 1 + random.Next(6000);
        int alphabet = 2 + random.Next(254);
        var data = new byte[length];
        for (int i = 0; i < length; i++)
        {
            data[i] = (byte)random.Next(alphabet);
        }

        byte[] stream = PpmdH.Compress(data, new PpmdHOptions { Order = order, MemorySize = memorySize });
        var memory = new byte[1 << 16];
        byte[]? returned = null;
        PpmdDecoderCore core = new PpmdHDecoder(new PpmdHDecompressionOptions { Order = order, MemorySize = memorySize, OutputSize = length }, memory).Core;
        core.ReturnMemoryTo(given => returned = given);
        var output = new byte[length];
        core.Decompress(stream, output, out _, out _, isFinalBlock: true);
        core.Release();

        Assert.Equal(data, output);
        Assert.Same(memory, returned);
        Assert.Equal(-1, memory.AsSpan().IndexOfAnyExcept((byte)0));
    }
}
