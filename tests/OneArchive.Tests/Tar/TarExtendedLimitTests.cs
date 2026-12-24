using System.Text;
using RecursiveAI.OneArchive.Tar;
using RecursiveAI.OneCompress;

namespace RecursiveAI.OneArchive.Tests;

/// <summary>
/// Extended headers and sparse maps are held to MaxTotalSize in a sum of their own: 2,048 bytes of them per entry are
/// free, and every further byte counts four times.
/// </summary>
public class TarExtendedLimitTests
{
    // A pax record that makes the extended header's data exactly this long (from 1,000 to 9,000 bytes).
    private static (string, string) Comment(int length) => ("comment", new string('c', length - " comment=\n".Length - 4));

    // A 512-byte header and `data` bytes of data, padded to blocks.
    private static RawTar Zeros(RawTar tar, char type, int data)
    {
        byte[] d = new byte[data];
        d[0] = (byte)'n';
        return tar.Extended(type, d);
    }

    private static TarReader Open(byte[] tar, long maxTotal, bool forwardOnly)
    {
        Stream source = forwardOnly ? new TarTests.ForwardOnly(tar) : new MemoryStream(tar);
        return new TarReader(source, new TarReaderOptions { Limits = new ArchiveLimits { MaxTotalSize = maxTotal } });
    }

    private static async Task<int> Count(byte[] tar, long maxTotal, bool forwardOnly, bool async)
    {
        using TarReader reader = Open(tar, maxTotal, forwardOnly);
        int count = 0;
        while ((async ? await reader.GetNextEntryAsync(TestContext.Current.CancellationToken) : reader.GetNextEntry()) is not null)
        {
            reader.OpenEntryStream().CopyTo(Stream.Null);
            count++;
        }

        return count;
    }

    // The archive reads with a limit of exactly `sum`, and with one byte less it is refused when the sum reaches it.
    private static async Task SumIs(byte[] tar, long sum, int entries)
    {
        foreach (bool forwardOnly in new[] { false, true })
        {
            foreach (bool async in new[] { false, true })
            {
                Assert.Equal(entries, await Count(tar, sum, forwardOnly, async));
                if (sum > 0)
                {
                    var ex = await Assert.ThrowsAsync<CompressionLimitException>(() => Count(tar, sum - 1, forwardOnly, async));
                    Assert.Equal("tar", ex.Format);
                    Assert.Equal(nameof(ArchiveLimits.MaxTotalSize), ex.LimitName);
                    Assert.Equal(sum, ex.Requested);
                }
            }
        }
    }

    [Theory]
    [InlineData('x', 1536, 0)]
    [InlineData('x', 1537, 2048)] // one byte more takes another block
    [InlineData('x', 2048, 2048)]
    [InlineData('X', 1537, 2048)]
    public Task TheFirstBytesOfAnEntryAreFree(char type, int data, long sum) =>
        SumIs(new RawTar().Extended(type, RawTar.Records([Comment(data)])).Entry("a").End(), sum, 1);

    [Theory]
    [InlineData('L')]
    [InlineData('K')]
    public async Task GnuLongHeadersCount(char type)
    {
        await SumIs(Zeros(new RawTar(), type, 1536).Entry("a").End(), 0, 1);
        await SumIs(Zeros(new RawTar(), type, 1537).Entry("a").End(), 4 * 512, 1);
    }

    [Fact]
    public async Task AllTheHeadersOfAnEntryShareOneAllowance()
    {
        // 1,024 each.
        await SumIs(Zeros(Zeros(new RawTar(), 'L', 2), 'K', 2).Entry("a").End(), 0, 1);
        await SumIs(Zeros(Zeros(new RawTar(), 'L', 2), 'K', 2).Pax(("comment", "c")).Entry("a").End(), 4 * 1024, 1);
    }

    [Fact]
    public async Task EveryEntryHasItsOwnAllowanceAndTheSumIsTheArchives()
    {
        var free = new RawTar();
        var over = new RawTar();
        for (int i = 0; i < 20; i++)
        {
            free.Pax(Comment(1536)).Entry("a" + i);
            over.Pax(Comment(2048)).Entry("a" + i);
        }

        await SumIs(free.End(), 0, 20);
        await SumIs(over.End(), 20 * 4 * 512, 20);
    }

    [Fact]
    public async Task TheSumIsApartFromTheContents()
    {
        byte[] tar = new RawTar().Pax(Comment(2048)).Entry("a", data: new byte[2048]).End();
        await SumIs(tar, 2048, 1);
    }

    [Fact]
    public async Task AGlobalHeaderCountsOnceForTheEntryThatFollows()
    {
        byte[] tar = new RawTar().GlobalPax(Comment(2048)).Entry("a").Entry("b").Entry("c").End();
        await SumIs(tar, 4 * 512, 3);

        // It shares the allowance of the entry that follows it, and of no later one.
        byte[] shared = new RawTar().GlobalPax(("comment", "c")).Pax(Comment(1536)).Entry("a").Pax(Comment(1536)).Entry("b").End();
        await SumIs(shared, 4 * 1024, 2);
    }

    [Fact]
    public async Task HeadersThatNoEntryFollowsCount()
    {
        await SumIs(new RawTar().Entry("a").GlobalPax(Comment(2048)).End(), 4 * 512, 1);
        await SumIs(new RawTar().GlobalPax(Comment(1536)).GlobalPax(("comment", "c")).End(), 4 * 1024, 0);
    }

    private static byte[] OldGnuSparse(int extensions)
    {
        byte[] h = RawTar.Header("s", 'S', 5, gnu: true, seal: false);
        RawTar.Octal(h, 386, 12, 0);
        RawTar.Octal(h, 398, 12, 5);
        h[482] = extensions > 0 ? (byte)1 : (byte)0;
        RawTar.Octal(h, 483, 12, 100);
        RawTar.Seal(h);
        RawTar tar = new RawTar().Raw(h);
        for (int i = 0; i < extensions; i++)
        {
            byte[] block = RawTar.Block();
            block[504] = i + 1 < extensions ? (byte)1 : (byte)0;
            tar.Raw(block);
        }

        return tar.Data("12345"u8.ToArray()).End();
    }

    [Fact]
    public async Task OldGnuExtensionBlocksCount()
    {
        await SumIs(OldGnuSparse(4), 100, 1); // nothing but the content's own 100
        await SumIs(OldGnuSparse(5), 4 * 512, 1);
        await SumIs(OldGnuSparse(9), 4 * 5 * 512, 1);
    }

    private static byte[] Sparse10(int mapBlocks)
    {
        // Empty regions make the map long enough to fill the blocks; the last one holds the data.
        int regions = (128 * (mapBlocks - 1)) + 1;
        byte[] map = new byte[512 * mapBlocks];
        Encoding.ASCII.GetBytes(regions + "\n" + string.Concat(Enumerable.Repeat("0\n0\n", regions - 1)) + "0\n5\n").CopyTo(map, 0);
        return new RawTar()
            .Pax(("GNU.sparse.major", "1"), ("GNU.sparse.minor", "0"), ("GNU.sparse.name", "s"), ("GNU.sparse.realsize", "100"))
            .Entry("GNUSparseFile.0/s", data: [.. map, .. "12345"u8]).End();
    }

    [Fact]
    public async Task SparseMapBlocksShareTheAllowanceOfTheirHeaders()
    {
        // The extended header takes 1,024.
        await SumIs(Sparse10(2), 100, 1);
        await SumIs(Sparse10(3), 4 * 512, 1);
        await SumIs(Sparse10(8), 4 * 6 * 512, 1);
    }

    [Theory]
    [InlineData("0.0")]
    [InlineData("0.1")]
    public async Task SparseMapsInPaxRecordsCountOnce(string version)
    {
        var records = new List<(string, string)> { ("GNU.sparse.name", "s"), ("GNU.sparse.size", "1000") };
        if (version == "0.0")
        {
            for (int i = 0; i < 40; i++)
            {
                records.Add(("GNU.sparse.offset", (i * 10).ToString(System.Globalization.CultureInfo.InvariantCulture)));
                records.Add(("GNU.sparse.numbytes", "0"));
            }
        }
        else
        {
            records.Add(("GNU.sparse.map", string.Join(',', Enumerable.Range(0, 300).Select(i => i + ",0"))));
        }

        byte[] data = RawTar.Records(records);
        long padded = (data.Length + 511) / 512 * 512;
        Assert.True(512 + padded > 2048);
        await SumIs(new RawTar().Extended('x', data).Entry("s").End(), 4 * (512 + padded - 2048), 1);
    }

    [Theory]
    [InlineData('x')]
    [InlineData('g')]
    [InlineData('L')]
    [InlineData('K')]
    public void AHeaderIsRefusedBeforeItsDataIsRead(char type)
    {
        // Only the header is there: reading the data would report a truncated archive.
        byte[] tar = RawTar.Header("h", type, 100_000);
        foreach (bool forwardOnly in new[] { false, true })
        {
            using TarReader reader = Open(tar, 1000, forwardOnly);
            var ex = Assert.Throws<CompressionLimitException>(() => reader.GetNextEntry());
            Assert.Equal(4 * (512 + 100_352 - 2048), ex.Requested);
        }
    }

    [Fact]
    public void ASparseMapBlockIsRefusedBeforeItIsRead()
    {
        foreach (byte[] whole in new[] { OldGnuSparse(9), Sparse10(8) })
        {
            // Cut off where the first block beyond the limit would start.
            int kept = whole.AsSpan().IndexOf("12345"u8) - 512;
            using TarReader reader = Open(whole[..kept], (4 * 5 * 512) - 1, forwardOnly: true);
            Assert.Throws<CompressionLimitException>(() => reader.GetNextEntry());
        }
    }

    [Fact]
    public void TheHeaderLimitOfOneEntryStays()
    {
        byte[] tar = RawTar.Header("h", 'x', (1 << 20) + 1);
        using TarReader reader = Open(tar, 1000, forwardOnly: false);
        Assert.Equal(nameof(TarReaderOptions.MaxExtendedHeaderSize), Assert.Throws<CompressionLimitException>(() => reader.GetNextEntry()).LimitName);
    }
}
