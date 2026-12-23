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

    // Windows takes "a." for "a" in most calls, but would make a link entry "a." under that very name: the check then
    // looked at one file while the link was made as another.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALinkNamedWithATrailingDotIsNotLeftLeadingOut(bool through)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "trailing dots are dropped on Windows");
        TestLinks.Require();
        using var t = new TempDir();
        string target = t.Combine("out");
        byte[] tar = new RawTar().Entry("a.", '2', link: ".").Entry("a./L.", '2', link: "..").End();

        var e = Assert.Throws<ArchiveSafetyException>(
            () => Archive.Extract(new MemoryStream(tar), target, new() { AllowWriteThroughSymlinks = through }));

        Assert.Equal(through ? "link-escape" : "link-write-through", e.Rule);
        Assert.Equal(["a"], Names(target));
    }

    [Fact]
    public void ALinkSpelledWithADotDoesNotCarryASecondLinkOutside()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "trailing dots are dropped on Windows");
        TestLinks.Require();
        using var t = new TempDir();
        string target = t.Combine("x/y/out");
        byte[] tar = new RawTar().Entry("a.", '2', link: "../..").Entry("a./a.", '2', link: "..").End();

        var e = Assert.Throws<ArchiveSafetyException>(() => Archive.Extract(
            new MemoryStream(tar), target, new() { Symlinks = LinkPolicy.Unsafe, Existing = ExistingFilePolicy.Skip }));

        Assert.Equal("link-write-through", e.Rule);
        Assert.Equal(["x"], Names(t.Combine(".")));
        Assert.Equal(["y"], Names(t.Combine("x")));
        Assert.Equal(["out"], Names(t.Combine("x/y")));
        Assert.Equal(["a"], Names(target));
    }

    [Fact]
    public void TrailingDotsAndSpacesAreDroppedFromEveryName()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "trailing dots are dropped on Windows");
        using var t = new TempDir();
        string target = t.Combine("out");
        var tar = new RawTar()
            .Entry("dir./f.txt.", data: "f"u8.ToArray())
            .Entry("dir /sub. ./ g ", data: "g"u8.ToArray())
            .Entry("empty. /", '5')
            .Entry("hard.", '1', link: "dir /f.txt ");
        if (TestLinks.CanCreate)
        {
            tar.Entry("soft ", '2', link: "dir./sub /");
        }

        Archive.Extract(new MemoryStream(tar.End()), target);

        string[] expected = TestLinks.CanCreate ? ["dir", "empty", "hard", "soft"] : ["dir", "empty", "hard"];
        Assert.Equal(expected, Names(target));
        Assert.Equal(["f.txt", "sub"], Names(Path.Combine(target, "dir")));
        Assert.Equal([" g"], Names(Path.Combine(target, "dir", "sub")));
        Assert.Equal("f", File.ReadAllText(Path.Combine(target, "hard")));
        if (TestLinks.CanCreate)
        {
            Assert.Equal(@"dir\sub\", new FileInfo(Path.Combine(target, "soft")).LinkTarget);
            Assert.Equal("g", File.ReadAllText(Path.Combine(target, "soft", " g")));
        }
    }

    [Theory]
    [InlineData("...", null)]
    [InlineData("a/ /b", null)]
    [InlineData("a/.. /b", null)]
    [InlineData("l", "a/...")]
    [InlineData("l", ".. /a")]
    public void AComponentOfOnlyDotsAndSpacesIsRefused(string name, string? link)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "trailing dots are dropped on Windows");
        using var t = new TempDir();
        string target = t.Combine("out");
        byte[] tar = new RawTar().Entry(name, link is null ? '0' : '2', link: link ?? string.Empty).End();

        foreach (UnsafePathHandling paths in new[] { UnsafePathHandling.Reject, UnsafePathHandling.Sanitize })
        {
            var e = Assert.Throws<ArchiveSafetyException>(
                () => Archive.Extract(new MemoryStream(tar), target, new() { UnsafePaths = paths }));
            Assert.Equal("invalid-name", e.Rule);
            Assert.Empty(Names(target));
        }
    }

    [Theory]
    [InlineData(ExistingFilePolicy.Fail)]
    [InlineData(ExistingFilePolicy.Skip)]
    [InlineData(ExistingFilePolicy.Overwrite)]
    public void ANameAndItsDottedSpellingAreOneDestination(ExistingFilePolicy existing)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "trailing dots are dropped on Windows");
        using var t = new TempDir();
        string target = t.Combine("out");
        byte[] tar = new RawTar().Entry("a", data: "first"u8.ToArray()).Entry("a.", data: "second"u8.ToArray()).End();
        var options = new ArchiveExtractOptions { Existing = existing };

        if (existing == ExistingFilePolicy.Fail)
        {
            var e = Assert.Throws<ArchiveSafetyException>(() => Archive.Extract(new MemoryStream(tar), target, options));
            Assert.Equal("existing-file", e.Rule);
        }
        else
        {
            ArchiveExtractResult result = Archive.Extract(new MemoryStream(tar), target, options);
            Assert.Equal(existing == ExistingFilePolicy.Skip ? 1 : 0, result.EntriesSkipped);
        }

        Assert.Equal(["a"], Names(target));
        Assert.Equal(existing == ExistingFilePolicy.Overwrite ? "second" : "first", File.ReadAllText(Path.Combine(target, "a")));
    }

    [Fact]
    public void AHardLinkTargetOfOnlyDotsIsRefusedUnlessHardLinksAreSkipped()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "trailing dots are dropped on Windows");
        using var t = new TempDir();
        byte[] tar = new RawTar().Entry("f", data: "f"u8.ToArray()).Entry("h", '1', link: "dir/...").End();

        var e = Assert.Throws<ArchiveSafetyException>(() => Archive.Extract(new MemoryStream(tar), t.Combine("refused")));
        Assert.Equal("hardlink-target", e.Rule);
        Assert.Contains("dots and spaces", e.Message, StringComparison.Ordinal);

        ArchiveExtractResult result = Archive.Extract(new MemoryStream(tar), t.Combine("skipped"), new() { HardLinks = LinkPolicy.Skip });
        Assert.Equal(1, result.EntriesSkipped);
        Assert.Equal(["f"], Names(t.Combine("skipped")));
    }

    [Fact]
    public void ASanitizedNameLosesItsTrailingDotsToo()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "trailing dots are dropped on Windows");
        using var t = new TempDir();
        string target = t.Combine("out");
        byte[] tar = new RawTar().Entry("/../dir./f.txt. ", data: "f"u8.ToArray()).End();

        Archive.Extract(new MemoryStream(tar), target, new() { UnsafePaths = UnsafePathHandling.Sanitize });

        Assert.Equal(["dir"], Names(target));
        Assert.Equal(["f.txt"], Names(Path.Combine(target, "dir")));
    }

    // The names as the directory lists them, not as a path would be read.
    private static string[] Names(string directory) =>
        [.. Directory.GetFileSystemEntries(directory).Select(p => Path.GetFileName(p)).Order(StringComparer.Ordinal)];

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
