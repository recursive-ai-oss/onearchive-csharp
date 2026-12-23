namespace RecursiveAI.OneArchive.Tests;

/// <summary>
/// Links where a file system takes several spellings for one name, or tells links to files from links to directories.
/// The cases run wherever their spellings name one file.
/// </summary>
public class WindowsLinkAttackTests
{
    private static (string Target, string Outside) Sandbox(TempDir t)
    {
        string target = t.Combine("target");
        string outside = t.Combine("outside");
        Directory.CreateDirectory(Path.Combine(target, "sub"));
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret"), "secret");
        File.WriteAllText(Path.Combine(target, "keep"), "keep");
        Directory.CreateSymbolicLink(Path.Combine(target, "sub", "ext"), outside);
        return (target, outside);
    }

    // Whether the two spellings name one file here.
    private static bool OneName(string first, string second)
    {
        using var t = new TempDir();
        Directory.CreateDirectory(Path.GetDirectoryName(t.Combine(first))!);
        File.WriteAllText(t.Combine(first), "1");
        return File.Exists(t.Combine(second));
    }

    // The first link leads nowhere outside when made, is turned outward by "y", and is then replaced under another spelling.
    [Theory]
    [InlineData("x", "X", false)]
    [InlineData("x", "x.", false)]
    [InlineData("x.", "x ", false)]
    [InlineData("x", "x. . .", false)]
    [InlineData("d/x", "D/X", false)]
    [InlineData("d/x", "d./x", false)]
    [InlineData("longlinkname", "LONGLI~1", false)]
    [InlineData("\u00e9", "e\u0301", false)]
    [InlineData("x", "X", true)]
    [InlineData("x", "x.", true)]
    [InlineData("longlinkname", "LONGLI~1", true)]
    public void AReplacedLinkDoesNotComeBack(string first, string second, bool byHardLink)
    {
        TestLinks.Require();
        Assert.SkipUnless(OneName(first, second), "two names on this file system");
        using var t = new TempDir();
        (string target, _) = Sandbox(t);
        string up = first.Contains('/', StringComparison.Ordinal) ? "../" : string.Empty;
        var tar = new RawTar()
            .Entry(first, '2', link: up + "y/ext")
            .Entry("y", '2', link: "sub")
            .Entry("plain", data: "plain"u8.ToArray());
        tar = byHardLink ? tar.Entry(second, '1', link: "plain") : tar.Entry(second, '2', link: up + "keep");

        Exception? refused = Record.Exception(() => Archive.Extract(new MemoryStream(tar.End()), target, new() { Existing = ExistingFilePolicy.Overwrite }));

        foreach (string name in new[] { first, second })
        {
            string path = Path.Combine(target, name);
            Assert.False(File.Exists(Path.Combine(path, "secret")), $"'{name}' leads outside ({refused?.Message})");
            Assert.DoesNotContain("ext", new FileInfo(path).LinkTarget ?? string.Empty, StringComparison.Ordinal);
        }
    }

    // Links to directories in any order, with spellings of the target a system might not take for a directory.
    [Theory]
    [InlineData("later")]
    [InlineData("later/")]
    [InlineData("./later")]
    [InlineData("later/.")]
    [InlineData("later//")]
    [InlineData("LATER")]
    public void ALinkToADirectoryOpensAsOne(string spelled)
    {
        TestLinks.Require();
        Assert.SkipUnless(spelled != "LATER" || OneName("later", "LATER"), "two names on this file system");
        using var t = new TempDir();
        string target = t.Combine("out");
        byte[] tar = new RawTar()
            .Entry("second", '2', link: "first")
            .Entry("first", '2', link: spelled)
            .Entry("later/f", data: "body"u8.ToArray())
            .Entry("here", '2', link: ".")
            .Entry("later/up", '2', link: "..")
            .End();

        Archive.Extract(new MemoryStream(tar), target);

        Assert.Equal("body", File.ReadAllText(Path.Combine(target, "first", "f")));
        Assert.Equal("body", File.ReadAllText(Path.Combine(target, "second", "f")));
        Assert.Equal("body", File.ReadAllText(Path.Combine(target, "here", "later", "f")));
        Assert.Equal("body", File.ReadAllText(Path.Combine(target, "later", "up", "later", "f")));
        Assert.Single(Directory.GetFiles(Path.Combine(target, "second")));
    }

    // A second run over the directory links of the first: nothing is written through them, and replacing one, under another
    // spelling too, leaves what it led to.
    [Fact]
    public void ASecondRunDoesNotWriteThroughOrEmptyDirectoryLinks()
    {
        TestLinks.Require();
        using var t = new TempDir();
        string target = t.Combine("out");
        Archive.Extract(new MemoryStream(new RawTar().Entry("dir/f", data: "body"u8.ToArray()).Entry("link", '2', link: "dir").End()), target);
        var overwrite = new ArchiveExtractOptions { Existing = ExistingFilePolicy.Overwrite };

        var e = Assert.Throws<ArchiveSafetyException>(
            () => Archive.Extract(new MemoryStream(new RawTar().Entry("link/g", data: "g"u8.ToArray()).End()), target, overwrite));
        Assert.Equal("link-write-through", e.Rule);
        Assert.Throws<ArchiveSafetyException>(() => Archive.Extract(new MemoryStream(new RawTar().Entry("link/", '5').End()), target, overwrite));

        string spelled = OneName("link", "LINK.") ? "LINK." : "link";
        Archive.Extract(new MemoryStream(new RawTar().Entry(spelled, data: "file"u8.ToArray()).End()), target, overwrite);
        Assert.Equal("file", File.ReadAllText(Path.Combine(target, "link")));
        Assert.Equal("body", File.ReadAllText(Path.Combine(target, "dir", "f")));
        Assert.False(File.Exists(Path.Combine(target, "dir", "g")));
    }

    // Every form of a target on another machine. None of the made links is turned into a directory link.
    [Theory]
    [InlineData(@"\\localhost\C$\Windows")]
    [InlineData("//localhost/C$/Windows")]
    [InlineData(@"\\?\UNC\localhost\C$\Windows")]
    [InlineData(@"\??\UNC\localhost\C$\Windows")]
    [InlineData(@"\\.\UNC\localhost\C$\Windows")]
    public void ATargetOnAnotherMachineStaysAFileLink(string remote)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "network shares are a Windows matter");
        TestLinks.Require();
        using var t = new TempDir();
        byte[] tar = new RawTar()
            .Entry("x", '2', link: remote)
            .Entry("y", '2', link: "x")
            .Entry("z", '2', link: "x/System32")
            .End();

        Archive.Extract(new MemoryStream(tar), t.Combine("out"), new() { Symlinks = LinkPolicy.Unsafe });

        foreach (string name in new[] { "x", "y", "z" })
        {
            Assert.False(File.GetAttributes(t.Combine("out/" + name)).HasFlag(FileAttributes.Directory), name);
        }
    }

    // Times no file system need hold, on files and directories, with the run succeeding, refused and cancelled.
    [Theory]
    [InlineData("-12000000000")]
    [InlineData("-11644473600")]
    [InlineData("-11644473601")]
    [InlineData("253402300799")]
    [InlineData("-62135596800")]
    public async Task AnExtremeTimeNeitherStopsExtractionNorHidesItsError(string mtime)
    {
        using var t = new TempDir();
        RawTar Make() => new RawTar().Pax(("mtime", mtime)).Entry("d/", '5').Pax(("mtime", mtime)).Entry("d/f", data: "body"u8.ToArray());
        Assert.Equal(2, Archive.Extract(new MemoryStream(Make().End()), t.Combine("a")).EntriesExtracted);
        Assert.Equal(2, (await Archive.ExtractAsync(new MemoryStream(Make().End()), t.Combine("b"), cancellationToken: TestContext.Current.CancellationToken)).EntriesExtracted);
        Assert.Throws<ArchiveSafetyException>(() => Archive.Extract(new MemoryStream(Make().Entry("../bad").End()), t.Combine("c")));
    }
}
