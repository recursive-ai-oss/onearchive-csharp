using RecursiveAI.OneArchive.SevenZip;
using RecursiveAI.OneCompress;
using DeflateCodec = RecursiveAI.OneCompress.Deflate.Deflate;
using static RecursiveAI.OneArchive.Tests.SevenZip.SevenZipFixtures;

namespace RecursiveAI.OneArchive.Tests.SevenZip;

/// <summary>What the coders in the middle of a chain make, beyond the folder's result, is held to the total size limit.</summary>
public class SevenZipHiddenWorkTests
{
    private const int Weight = 32;

    private const ulong Copy = 0x00;
    private const ulong Delta = 0x03;
    private const ulong Bcj = 0x04;
    private const ulong Deflate = 0x040108;

    // Not a method this reader has.
    private const ulong Unknown = 0x7F;

    private sealed record Folder(byte[] Packed, long Result, params (ulong Method, long Size)[] Middle)
    {
        public ulong Last { get; init; } = Deflate;
    }

    // A Deflate stream of empty stored blocks and then the content in a last one: much input for little output.
    private static byte[] Padded(int emptyBlocks, byte[] content)
    {
        var o = new List<byte>();
        for (int i = 0; i < emptyBlocks; i++)
        {
            o.AddRange([0, 0, 0, 0xFF, 0xFF]);
        }

        o.AddRange([1, (byte)content.Length, (byte)(content.Length >> 8), (byte)~content.Length, (byte)(~content.Length >> 8)]);
        o.AddRange(content);
        return [.. o];
    }

    private static byte[] Coder(ulong method)
    {
        byte[] id = method switch
        {
            Deflate => [0x04, 0x01, 0x08],
            _ => [(byte)method],
        };
        return method == Delta ? Cat(0x21, id, 1UL, 0x00) : Cat(id.Length, id);
    }

    // PackInfo and UnpackInfo. Each folder is a chain: the first method reads the packed stream, each next one reads the
    // output before it, and Last makes the folder's result.
    private static byte[] Streams(int packPos, Folder[] folders)
    {
        var o = new List<byte>(Cat(0x06, (ulong)packPos, (ulong)folders.Length, 0x09));
        foreach (Folder f in folders)
        {
            o.AddRange(Num((ulong)f.Packed.Length));
        }

        o.AddRange(Cat(0x00, 0x07, 0x0B, (ulong)folders.Length, 0));
        foreach (Folder f in folders)
        {
            o.AddRange(Num((ulong)f.Middle.Length + 1));
            foreach ((ulong method, _) in f.Middle)
            {
                o.AddRange(Coder(method));
            }

            o.AddRange(Coder(f.Last));
            for (int i = 0; i < f.Middle.Length; i++)
            {
                o.AddRange(Cat((ulong)i + 1, (ulong)i));
            }
        }

        o.Add(0x0C);
        foreach (Folder f in folders)
        {
            foreach ((_, long size) in f.Middle)
            {
                o.AddRange(Num((ulong)size));
            }

            o.AddRange(Num((ulong)f.Result));
        }

        o.AddRange([0x00, 0x00]);
        return [.. o];
    }

    private static byte[] MainHeader(params Folder[] folders) =>
        Header(Streams(0, folders), folders.Length, Names([.. folders.Select((_, i) => "f" + i)]));

    private static byte[] Archive(params Folder[] folders) => Build([.. folders.SelectMany(f => f.Packed)], MainHeader(folders));

    // Deflate over Deflate: a small packed stream that makes a middle stream of 5 * emptyBlocks + 6 bytes, which holds "x".
    private static Folder Nested(int emptyBlocks)
    {
        byte[] middle = Padded(emptyBlocks, "x"u8.ToArray());
        byte[] packed = DeflateCodec.Compress(middle);
        return new Folder(packed, 1, (Deflate, middle.Length));
    }

    private static long Counted(Folder f) => Weight * (f.Middle[0].Size - f.Packed.Length);

    private static int Read(byte[] archive, long maxTotalSize)
    {
        var options = new SevenZipReaderOptions { Limits = new ArchiveLimits { MaxTotalSize = maxTotalSize } };
        using var reader = new SevenZipReader(new MemoryStream(archive), options);
        int n = 0;
        while (reader.GetNextEntry() is not null)
        {
            using Stream s = reader.OpenEntryStream();
            var content = new MemoryStream();
            s.CopyTo(content);
            Assert.Equal("x"u8.ToArray(), content.ToArray());
            n++;
        }

        return n;
    }

    private static CompressionLimitException Refused(byte[] archive, long maxTotalSize)
    {
        CompressionLimitException ex = Assert.Throws<CompressionLimitException>(() => Read(archive, maxTotalSize));
        Assert.Equal(nameof(ArchiveLimits.MaxTotalSize), ex.LimitName);
        Assert.Equal(maxTotalSize, ex.Limit);
        return ex;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void TheSumOverTheArchiveMayReachTheLimitButNotPassIt(int folders)
    {
        Folder folder = Nested(1000);
        byte[] archive = Archive([.. Enumerable.Repeat(folder, folders)]);
        long sum = folders * Counted(folder);
        Assert.Equal(folders, Read(archive, sum));
        Assert.Equal(sum, Refused(archive, sum - 1).Requested);
    }

    [Fact]
    public void NothingIsDecodedWhenTheSumIsOverTheLimit()
    {
        // Neither packed stream is Deflate data: decoding either would be a format error.
        var junk = new Folder([.. Enumerable.Repeat((byte)0xFF, 100)], 1, (Deflate, 200));
        byte[] archive = Archive(junk, junk);
        Refused(archive, (2 * Weight * 100) - 1);
        Assert.Throws<CompressionFormatException>(() => Read(archive, 2 * Weight * 100));
    }

    [Fact]
    public void AStreamFedToADecompressorCountsEvenWhenTheResultIsAsLarge()
    {
        const long size = 900L << 20;
        byte[] archive = Archive(new Folder(new byte[1000], size, (Deflate, size)));
        Assert.Equal(Weight * (size - 1000), Refused(archive, ArchiveLimits.DefaultMaxTotalSize).Requested);
    }

    [Theory]
    [InlineData(Copy)]
    [InlineData(Delta)]
    [InlineData(Bcj)]
    public void AStreamFedToAnyOtherMethodCountsOnceBeyondTheResult(ulong method)
    {
        // packed -> Copy -> method -> 10 bytes: the stream the method reads is 1000 bytes.
        byte[] archive = Archive(new Folder(new byte[1000], 10, (Copy, 1000)) { Last = method });
        Assert.Equal(990, Refused(archive, 989).Requested);
        using var reader = new SevenZipReader(new MemoryStream(archive), new SevenZipReaderOptions { Limits = new ArchiveLimits { MaxTotalSize = 990 } });
        Assert.NotNull(reader.GetNextEntry());
    }

    [Fact]
    public void AStreamNoLargerThanThePackedDataCountsNothing()
    {
        // What AES and Copy hand to a decompressor in an ordinary archive: no more than the packed stream.
        byte[] packed = Padded(0, "x"u8.ToArray());
        Assert.Equal(1, Read(Archive(new Folder(packed, 1, (Copy, packed.Length))), 1));
    }

    [Fact]
    public void AFolderWithAnUnsupportedMethodCountsNothingAndLeavesTheOthersReadable()
    {
        byte[] content = Padded(0, "x"u8.ToArray());
        var good = new Folder(content, 1, (Copy, content.Length));
        var bad = new Folder(new byte[10], 1, (Deflate, 1L << 61), (Unknown, 1L << 61));
        byte[] archive = Archive(good, bad);
        var options = new SevenZipReaderOptions { Limits = new ArchiveLimits { MaxTotalSize = 2 } };
        using var reader = new SevenZipReader(new MemoryStream(archive), options);
        Assert.NotNull(reader.GetNextEntry());
        using (Stream s = reader.OpenEntryStream())
        {
            Assert.Equal('x', s.ReadByte());
        }

        Assert.NotNull(reader.GetNextEntry());
        using Stream unsupported = reader.OpenEntryStream();
        Assert.Throws<ArchiveUnsupportedException>(() => unsupported.ReadByte());
    }

    [Theory]
    [InlineData(1L << 40)]
    [InlineData((1L << 62) - 1)]
    public void AHugeMiddleStreamDoesNotOverflowTheSum(long middle)
    {
        // Below 2^62, the most the header may declare.
        Folder small = Nested(1);
        var huge = new Folder(small.Packed, 1, (Deflate, middle));
        CompressionLimitException ex = Refused(Archive(small, huge), 1L << 40);
        Assert.True(ex.Requested > 1L << 40);
    }

    [Fact]
    public void TheEncodedHeaderCountsIntoTheSameSum()
    {
        Folder content = Nested(100);
        byte[] plain = MainHeader(content);
        byte[] middle = Padded(2000, plain);
        var header = new Folder(DeflateCodec.Compress(middle), plain.Length, (Deflate, middle.Length));
        byte[] encoded = Cat(0x17, Streams(content.Packed.Length, [header]));
        byte[] archive = Build([.. content.Packed, .. header.Packed], encoded);
        long sum = Counted(header) + Counted(content);

        Assert.Equal(1, Read(archive, sum));
        Assert.Equal(sum, Refused(archive, sum - 1).Requested);
        Assert.Equal(Counted(header), Refused(archive, Counted(header) - 1).Requested);
    }
}
