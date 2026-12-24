using RecursiveAI.OneArchive.Tests.Rar;
using RecursiveAI.OneCompress;

namespace RecursiveAI.OneArchive.Tests;

/// <summary>A hard link is extracted as a copy, so the copy counts against the total size like any other bytes written.</summary>
public class HardLinkTotalTests
{
    private const int FileSize = 1000;

    private static readonly byte[] Content = [.. Enumerable.Range(0, FileSize).Select(i => (byte)i)];

    // A file and `links` hard links to it, in any of the forms that extract as copies.
    private static byte[] Build(string form, int links)
    {
        if (form == "tar")
        {
            var tar = new RawTar().Entry("file", data: Content);
            for (int i = 0; i < links; i++)
            {
                tar.Entry($"link{i}", '1', link: "file");
            }

            return tar.End();
        }

        ulong type = form == "rar hard link" ? 4UL : 5UL;
        var rar = new RarTestBuilder().Main().File("file", Content);
        for (int i = 0; i < links; i++)
        {
            rar.File($"link{i}", [], o => o.Extra = RarTestBuilder.Redirection(type, "file"));
        }

        return rar.End().ToArray();
    }

    private static ArchiveExtractOptions Options(long total, ExistingFilePolicy existing = ExistingFilePolicy.Fail) =>
        new() { Limits = new ArchiveLimits { MaxTotalSize = total }, Existing = existing };

    private static async Task<ArchiveExtractResult> Extract(byte[] archive, string target, ArchiveExtractOptions options, bool async) =>
        async
            ? await Archive.ExtractAsync(new MemoryStream(archive), target, options, TestContext.Current.CancellationToken)
            : Archive.Extract(new MemoryStream(archive), target, options, TestContext.Current.CancellationToken);

    public static TheoryData<string, bool> Forms()
    {
        var data = new TheoryData<string, bool>();
        foreach (string form in new[] { "tar", "rar hard link", "rar file copy" })
        {
            data.Add(form, false);
            data.Add(form, true);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task TheCopyThatWouldPassTheLimitIsNotStarted(string form, bool async)
    {
        using var t = new TempDir();
        var error = await Assert.ThrowsAsync<CompressionLimitException>(
            () => Extract(Build(form, 5), t.Combine("out"), Options((3 * FileSize) + 1), async));
        Assert.Equal(nameof(ArchiveLimits.MaxTotalSize), error.LimitName);
        Assert.Equal(4 * FileSize, error.Requested);
        Assert.Equal(["file", "link0", "link1"], Directory.GetFileSystemEntries(t.Combine("out")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task LinksUpToTheLimitExtractAsCopies(string form, bool async)
    {
        using var t = new TempDir();
        ArchiveExtractResult result = await Extract(Build(form, 3), t.Combine("out"), Options(4 * FileSize), async);
        Assert.Equal(4, result.EntriesExtracted);
        Assert.Equal(FileSize, result.BytesWritten);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(Content, File.ReadAllBytes(t.Combine($"out/link{i}")));
        }
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task ARefusedCopyLeavesAnExistingDestinationAsItWas(string form, bool async)
    {
        using var t = new TempDir();
        Directory.CreateDirectory(t.Combine("out"));
        File.WriteAllText(t.Combine("out/link0"), "before");
        await Assert.ThrowsAsync<CompressionLimitException>(
            () => Extract(Build(form, 1), t.Combine("out"), Options((2 * FileSize) - 1, ExistingFilePolicy.Overwrite), async));
        Assert.Equal("before", File.ReadAllText(t.Combine("out/link0")));
        Assert.Equal(["file", "link0"], Directory.GetFileSystemEntries(t.Combine("out")).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        await Extract(Build(form, 1), t.Combine("out"), Options(2 * FileSize, ExistingFilePolicy.Overwrite), async);
        Assert.Equal(Content, File.ReadAllBytes(t.Combine("out/link0")));
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task ALinkThatIsSkippedWritesNothingAndCountsNothing(string form, bool async)
    {
        using var t = new TempDir();
        Directory.CreateDirectory(t.Combine("out"));
        File.WriteAllText(t.Combine("out/link0"), "before");
        ArchiveExtractResult result = await Extract(Build(form, 1), t.Combine("out"), Options(FileSize, ExistingFilePolicy.Skip), async);
        Assert.Equal(1, result.EntriesSkipped);
        Assert.Equal("before", File.ReadAllText(t.Combine("out/link0")));
    }

    [Fact]
    public void CopiesOntoTheSourceItselfCountToo()
    {
        using var t = new TempDir();
        byte[] tar = new RawTar().Entry("file", data: Content).Entry("file", '1', link: "file").End();
        Assert.Throws<CompressionLimitException>(
            () => Archive.Extract(new MemoryStream(tar), t.Combine("out"), Options((2 * FileSize) - 1, ExistingFilePolicy.Overwrite), TestContext.Current.CancellationToken));
        Assert.Equal(Content, File.ReadAllBytes(t.Combine("out/file")));
        Assert.Single(Directory.GetFileSystemEntries(t.Combine("out")));
    }

    [Fact]
    public void CopiesAndFilesShareOneTotal()
    {
        // The copy comes first, then a file: together they pass the limit, and the file is removed.
        using var t = new TempDir();
        byte[] tar = new RawTar().Entry("file", data: Content).Entry("link", '1', link: "file").Entry("later", data: Content).End();
        Assert.Throws<CompressionLimitException>(
            () => Archive.Extract(new MemoryStream(tar), t.Combine("out"), Options((3 * FileSize) - 1), TestContext.Current.CancellationToken));
        Assert.False(File.Exists(t.Combine("out/later")));
    }
}
