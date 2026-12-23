using System.Buffers;
using RecursiveAI.OneCompress.Lzip;
using RecursiveAI.OneCompress.Lzma;
using RecursiveAI.OneCompress.Xz;

namespace RecursiveAI.OneCompress.Tests;

/// <summary>The bytes an LZMA family encoder writes depend on the input and the options, never on how the input is cut into calls.</summary>
public class EncoderSplitTests
{
    private delegate OperationStatus Step(ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written, bool isFinalBlock);

    private static readonly Dictionary<string, Func<Step>> s_encoders = new()
    {
        ["lzma-0"] = () => new LzmaEncoder(new LzmaOptions { Preset = 0 }).Compress,
        ["lzma-1"] = () => new LzmaEncoder(new LzmaOptions { Preset = 1 }).Compress,
        ["lzma-6"] = () => new LzmaEncoder().Compress,
        ["lzma-4k-dictionary"] = () => new LzmaEncoder(new LzmaOptions { DictionarySize = 4096 }).Compress,
        ["lzma-768k-dictionary"] = () => new LzmaEncoder(new LzmaOptions { DictionarySize = 3 << 18 }).Compress,
        ["lzma2-1"] = () => new Lzma2Encoder(new LzmaOptions { Preset = 1 }).Compress,
        ["lzma2-6"] = () => new Lzma2Encoder().Compress,
        ["xz-1-blocks-x86"] = () => new XzEncoder(new XzCompressionOptions { Lzma = new LzmaOptions { Preset = 1 }, BlockSize = 700_000, Filters = [XzFilter.Branch(Filters.BranchArchitecture.X86)] }).Compress,
        ["xz-6"] = () => new XzEncoder().Compress,
        ["lzip-1"] = () => new LzipEncoder(new LzipOptions { Level = 1 }).Compress,
        ["lzip-6"] = () => new LzipEncoder().Compress,
        ["lzip-6-members"] = () => new LzipEncoder(new LzipOptions { MemberSize = 1_500_000 }).Compress,
    };

    public static TheoryData<string> Encoders => [.. s_encoders.Keys];

    // Zeros, then text: long matches and short ones on both sides of every 1 MiB mark.
    private static byte[] Input()
    {
        byte[] data = new byte[3 << 20];
        LzmaEncoderTests.Text(1 << 20, 7).CopyTo(data, 3 << 19);
        return data;
    }

    private static byte[] Encode(Step step, ReadOnlySpan<byte> input, int piece)
    {
        var output = new MemoryStream();
        byte[] buffer = new byte[1 << 16];
        int at = 0;
        while (true)
        {
            int n = Math.Min(piece, input.Length - at);
            OperationStatus status = step(input.Slice(at, n), buffer, out int consumed, out int written, at + n == input.Length);
            at += consumed;
            output.Write(buffer, 0, written);
            if (status == OperationStatus.Done)
            {
                return output.ToArray();
            }
        }
    }

    [Theory]
    [MemberData(nameof(Encoders))]
    public void OutputDoesNotDependOnHowTheInputIsCut(string name)
    {
        byte[] input = Input();
        byte[] whole = Encode(s_encoders[name](), input, int.MaxValue);
        foreach (int piece in new[] { 1, 4385, 65_536, (1 << 20) - 1, (1 << 20) + 1 })
        {
            Assert.True(whole.AsSpan().SequenceEqual(Encode(s_encoders[name](), input, piece)), $"pieces of {piece} bytes change the output");
        }
    }

    [Fact]
    public void EncoderStreamsGiveTheSameBytesForSmallWrites()
    {
        byte[] input = new byte[3 << 20];
        Func<Stream, Stream>[] streams = [s => new LzmaEncoderStream(s, leaveOpen: true), s => new LzipEncoderStream(s, leaveOpen: true), s => new XzEncoderStream(s, leaveOpen: true)];
        foreach (Func<Stream, Stream> open in streams)
        {
            byte[][] results = new[] { input.Length, 65_536, 1000 }.Select(piece =>
            {
                var sink = new MemoryStream();
                using (Stream s = open(sink))
                {
                    for (int at = 0; at < input.Length; at += piece)
                    {
                        s.Write(input, at, Math.Min(piece, input.Length - at));
                    }
                }

                return sink.ToArray();
            }).ToArray();
            Assert.Equal(results[0], results[1]);
            Assert.Equal(results[0], results[2]);
        }
    }

    [Fact]
    public void NoInputIsNotACompleteStream()
    {
        Assert.Throws<CompressionFormatException>(() => new LzmaDecoder().ThrowIfIncomplete());
        Assert.Throws<CompressionFormatException>(() => LzmaDecoder.CreateRaw(new LzmaProperties(3, 0, 2, 4096)).ThrowIfIncomplete());
        Assert.Throws<CompressionFormatException>(() => new Lzma2Decoder(0).ThrowIfIncomplete());
        Assert.Throws<CompressionFormatException>(() => new XzDecoder().ThrowIfIncomplete());
        Assert.Throws<CompressionFormatException>(() => new LzipDecoder().ThrowIfIncomplete());
    }

    [Fact]
    public void EmptyContentIsACompleteStream()
    {
        byte[] output = new byte[1];
        var lzma = new LzmaDecoder();
        Assert.Equal(OperationStatus.Done, lzma.Decompress(Lzma.Lzma.Compress([]), output, out _, out _));
        lzma.ThrowIfIncomplete();
        var lzma2 = new Lzma2Decoder(0);
        Assert.Equal(OperationStatus.Done, lzma2.Decompress([0], output, out _, out _));
        lzma2.ThrowIfIncomplete();
        var xz = new XzDecoder();
        xz.Decompress(Xz.Xz.Compress([]), output, out _, out _);
        xz.ThrowIfIncomplete();
        var lzip = new LzipDecoder();
        lzip.Decompress(Lzip.Lzip.Compress([]), output, out _, out _);
        lzip.ThrowIfIncomplete();

        lzma.Reset();
        Assert.Throws<CompressionFormatException>(lzma.ThrowIfIncomplete);
    }

    [Theory]
    [InlineData(1u, 0x0C)]
    [InlineData(2304u, 0x0C)]
    [InlineData(4096u, 0x0C)]
    public void LzipNeverDeclaresADictionaryBelow4KiB(uint size, int expected) => Assert.Equal(expected, LzipEncoder.EncodeDictionarySize(size));

    [Fact]
    public void ADictionaryLargerThanAnArrayDecodesWhatFits()
    {
        byte[] data = LzmaEncoderTests.Text(1000, 3);
        byte[] packed = Lzma.Lzma.Compress(data);
        packed.AsSpan(1, 4).Fill(0xFF);
        var options = new LzmaDecompressionOptions { MaxDictionarySize = 1L << 32 };
        Assert.Equal(data, Lzma.Lzma.Decompress(packed, options));
        var output = new MemoryStream();
        using (var s = new LzmaStream(new MemoryStream(packed), options))
        {
            s.CopyTo(output);
        }

        Assert.Equal(data, output.ToArray());
    }
}
