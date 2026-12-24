using RecursiveAI.OneArchive.SevenZip;
using RecursiveAI.OneCompress;
using RecursiveAI.OneCompress.Lzma;
using static RecursiveAI.OneArchive.Tests.SevenZip.SevenZipFixtures;

namespace RecursiveAI.OneArchive.Tests.SevenZip;

/// <summary>The folder count of a header, which may be compressed, is held to the entry limit.</summary>
public class SevenZipFolderCountTests
{
    // Copy folders; one holds a file of five bytes if its count is 1, and nothing if it is 0.
    private static byte[] Folders(params int[] files)
    {
        int n = files.Length;
        object[] sizes = [.. files.Select(f => (object)(ulong)(5 * f))];
        byte[] streams = Cat(
            0x06, 0UL, (ulong)n, 0x09, Cat(sizes), 0x00,
            0x07, 0x0B, (ulong)n, 0, Cat([.. Enumerable.Repeat<object>(Cat(1UL, 0x00), n)]),
            0x0C, Cat(sizes), 0x00,
            0x08, 0x0D, Cat([.. files.Select(f => (object)(ulong)f)]), 0x00, 0x00);
        int total = files.Sum();
        string[] names = [.. Enumerable.Range(0, total).Select(i => "f" + i)];
        return Build([.. Enumerable.Repeat("hello"u8.ToArray(), total).SelectMany(b => b)], Header(streams, total, Names(names)));
    }

    private static int Count(byte[] archive, int maxEntries)
    {
        var options = new SevenZipReaderOptions { Limits = new ArchiveLimits { MaxEntryCount = maxEntries } };
        using var reader = new SevenZipReader(new MemoryStream(archive), options);
        int n = 0;
        while (reader.GetNextEntry() is not null)
        {
            using Stream s = reader.OpenEntryStream();
            var content = new MemoryStream();
            s.CopyTo(content);
            Assert.Equal("hello"u8.ToArray(), content.ToArray());
            n++;
        }

        return n;
    }

    [Theory]
    [InlineData(new[] { 1, 0, 1 }, 2)]
    [InlineData(new[] { 1, 0 }, 1)]
    [InlineData(new[] { 0, 0 }, 0)]
    public void FoldersThatHoldNoFileAreRead(int[] files, int expected)
    {
        Assert.Equal(expected, Count(Folders(files), files.Length));
    }

    [Fact]
    public void MoreFoldersThanTheEntryLimitAreRefused()
    {
        byte[] archive = Folders(1, 0, 1);
        CompressionLimitException ex = Assert.Throws<CompressionLimitException>(() => Count(archive, 2));
        Assert.Equal(nameof(ArchiveLimits.MaxEntryCount), ex.LimitName);
        Assert.Equal(3, ex.Requested);
    }

    [Fact]
    public void ManyFoldersInACompressedHeaderAreRefusedBeforeTheyAreAllocated()
    {
        const int n = 1_000_000;
        // A header of n Copy folders, each with an empty packed stream and no file.
        var header = new List<byte>(Cat(0x01, 0x04, 0x06, 0UL, (ulong)n, 0x09));
        header.AddRange(new byte[n]);
        header.AddRange(Cat(0x00, 0x07, 0x0B, (ulong)n, 0));
        for (int i = 0; i < n; i++)
        {
            header.Add(0x01);
            header.Add(0x00);
        }

        header.Add(0x0C);
        header.AddRange(new byte[n]);
        header.AddRange([0x00, 0x08, 0x0D]);
        header.AddRange(new byte[n]);
        header.AddRange([0x00, 0x00, 0x00]);

        byte[] packed = Lzma2.Compress(header.ToArray(), out byte property, new LzmaOptions { Preset = 1 });
        byte[] encoded = Cat(
            0x17, 0x06, 0UL, 1UL, 0x09, (ulong)packed.Length, 0x00,
            0x07, 0x0B, 1UL, 0, 1UL, 0x21, 0x21, 1UL, property,
            0x0C, (ulong)header.Count, 0x00, 0x00);
        byte[] archive = Build(packed, encoded);
        Assert.True(archive.Length < 8 * 1024);

        long before = GC.GetAllocatedBytesForCurrentThread();
        CompressionLimitException ex = Assert.Throws<CompressionLimitException>(() => Count(archive, ArchiveLimits.DefaultMaxEntryCount));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(nameof(ArchiveLimits.MaxEntryCount), ex.LimitName);
        Assert.Equal(n, ex.Requested);

        // The decoded header and its decoder; a million folder objects took hundreds of megabytes.
        Assert.True(allocated < 32L << 20, $"allocated {allocated} bytes");
    }

    [Theory]
    [InlineData(4, true)]
    [InlineData(5, false)]
    public void PackedStreamsAreHeldToFourTimesTheEntryLimit(int packed, bool allowed)
    {
        // One Copy folder of one file, and more packed streams than it uses.
        byte[] streams = Cat(
            0x06, 0UL, (ulong)packed, 0x09, 5UL, Cat([.. Enumerable.Repeat<object>(0UL, packed - 1)]), 0x00,
            0x07, 0x0B, 1UL, 0, Cat(1UL, 0x00), 0x0C, 5UL, 0x00, 0x00);
        byte[] archive = Build("hello"u8.ToArray(), Header(streams, 1, Names("a")));
        if (allowed)
        {
            Assert.Equal(1, Count(archive, 1));
            return;
        }

        CompressionLimitException ex = Assert.Throws<CompressionLimitException>(() => Count(archive, 1));
        Assert.Equal(nameof(ArchiveLimits.MaxEntryCount), ex.LimitName);
        Assert.Equal(4, ex.Limit);
        Assert.Equal(5, ex.Requested);
    }

    [Fact]
    public void ManyPackedStreamsInASmallHeaderAreRefusedBeforeTheyAreAllocated()
    {
        const int n = 4_000_000;
        var header = new List<byte>(Cat(0x01, 0x04, 0x06, 0UL, (ulong)n, 0x09));
        header.AddRange(new byte[n]);
        header.AddRange([0x00, 0x00, 0x00]);
        byte[] packed = Lzma2.Compress(header.ToArray(), out byte property, new LzmaOptions { Preset = 1 });
        byte[] archive = Build(packed, Cat(
            0x17, 0x06, 0UL, 1UL, 0x09, (ulong)packed.Length, 0x00,
            0x07, 0x0B, 1UL, 0, 1UL, 0x21, 0x21, 1UL, property,
            0x0C, (ulong)header.Count, 0x00, 0x00));

        long before = GC.GetAllocatedBytesForCurrentThread();
        CompressionLimitException ex = Assert.Throws<CompressionLimitException>(() => Count(archive, ArchiveLimits.DefaultMaxEntryCount));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(400_000, ex.Limit);
        Assert.Equal(n, ex.Requested);
        Assert.True(allocated < 32L << 20, $"allocated {allocated} bytes");
    }
}
