using RecursiveAI.OneCompress;

namespace RecursiveAI.OneArchive.Tests;

/// <summary>Directories that only an entry's path asks for are bounded by the entry limit, counted apart from the entries.</summary>
public class ImpliedDirectoryTests
{
    private static ArchiveExtractOptions Options(int count) => new() { Limits = new ArchiveLimits { MaxEntryCount = count } };

    private static async Task<ArchiveExtractResult> Extract(byte[] archive, string target, int count, bool async) =>
        async
            ? await Archive.ExtractAsync(new MemoryStream(archive), target, Options(count), TestContext.Current.CancellationToken)
            : Archive.Extract(new MemoryStream(archive), target, Options(count), TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneDirectoryOverTheLimitIsNotCreated(bool async)
    {
        using var t = new TempDir();
        byte[] tar = new RawTar().Entry("a/b/f", data: []).Entry("c/d/e/f", data: []).End();
        var error = await Assert.ThrowsAsync<CompressionLimitException>(() => Extract(tar, t.Combine("out"), 4, async));
        Assert.Equal(nameof(ArchiveLimits.MaxEntryCount), error.LimitName);
        Assert.Equal(5, error.Requested);
        Assert.True(Directory.Exists(t.Combine("out/c/d")));
        Assert.False(Directory.Exists(t.Combine("out/c/d/e")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AsManyAsTheLimitAreCreatedBesideAsManyEntries(bool async)
    {
        using var t = new TempDir();
        byte[] tar = new RawTar().Entry("a/b/f", data: []).Entry("c/d/f", data: []).Entry("a/b/g", data: []).Entry("c/h", data: []).End();
        ArchiveExtractResult result = await Extract(tar, t.Combine("out"), 4, async);
        Assert.Equal(4, result.EntriesExtracted);
        Assert.True(File.Exists(t.Combine("out/c/d/f")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectoriesThatExistOrAreEntriesDoNotCount(bool async)
    {
        using var t = new TempDir();
        Directory.CreateDirectory(t.Combine("out/x/y/z"));
        byte[] tar = new RawTar()
            .Entry("x/y/z/f", data: [])
            .Entry("a", '5')
            .Entry("a/b", '5')
            .Entry("a/b/f", data: [])
            .Entry("c/f", data: [])
            .End();

        // Five entries and one implied directory.
        ArchiveExtractResult result = await Extract(tar, t.Combine("out"), 5, async);
        Assert.Equal(5, result.EntriesExtracted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADirectoryListedAfterItWasNeededStaysCounted(bool async)
    {
        // Five directories are created for the first file; naming one of them later gives nothing back, so the sixth is refused.
        using var t = new TempDir();
        byte[] tar = new RawTar().Entry("a/b/c/d/e/f", data: []).Entry("a", '5').Entry("g/f", data: []).End();
        var error = await Assert.ThrowsAsync<CompressionLimitException>(() => Extract(tar, t.Combine("out"), 5, async));
        Assert.Equal(6, error.Requested);
        Assert.False(Directory.Exists(t.Combine("out/g")));
    }
}
