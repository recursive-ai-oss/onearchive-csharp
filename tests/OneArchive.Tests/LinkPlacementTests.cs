using System.Diagnostics;
using System.Text;
using RecursiveAI.OneCompress;
using RecursiveAI.OneArchive.Cpio;
using RecursiveAI.OneArchive.Zip;

namespace RecursiveAI.OneArchive.Tests;

/// <summary>
/// Where an entry really lands on disk: names that pass through links made earlier in the archive or already present in
/// the target. Every case also checks that nothing beside the target changed.
/// </summary>
public class LinkPlacementTests
{
    /// <summary>A target a few levels down, with files beside it that an extraction must leave alone.</summary>
    private sealed class Sandbox : IDisposable
    {
        private readonly TempDir _temp = new();

        public Sandbox()
        {
            Target = _temp.Combine(Path.Combine("p", "q", "target"));
            Outside = _temp.Combine("outside");
            Directory.CreateDirectory(Target);
            Directory.CreateDirectory(Path.Combine(Outside, "dir"));
            File.WriteAllText(Path.Combine(Outside, "f"), "secret");
            File.WriteAllText(Path.Combine(Outside, "dir", "g"), "secret");
            Directory.SetLastWriteTimeUtc(Path.Combine(Outside, "dir"), new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        }

        public string Root => _temp.Root;

        public string Target { get; }

        public string Outside { get; }

        public string In(string relative) => Path.Combine(Target, relative);

        public string Read(string relative) => File.ReadAllText(In(relative));

        // Everything under the sandbox except the target's contents. Links are recorded, never followed.
        public string Snapshot()
        {
            var lines = new StringBuilder();
            Walk(Root);
            return lines.ToString();

            void Walk(string directory)
            {
                foreach (string path in Directory.GetFileSystemEntries(directory).Order(StringComparer.Ordinal))
                {
                    var info = new FileInfo(path);
                    lines.Append(Path.GetRelativePath(Root, path));
                    if (info.LinkTarget is { } link)
                    {
                        lines.Append(" -> ").Append(link).Append('\n');
                    }
                    else if (Directory.Exists(path))
                    {
                        bool above = Target.StartsWith(path, StringComparison.Ordinal);
                        if (!above)
                        {
                            lines.Append(" dir ").Append(Directory.GetLastWriteTimeUtc(path).Ticks).Append(Mode(path));
                        }

                        lines.Append('\n');
                        if (path != Target)
                        {
                            Walk(path);
                        }
                    }
                    else
                    {
                        lines.Append(' ').Append(File.ReadAllText(path)).Append(File.GetLastWriteTimeUtc(path).Ticks).Append(Mode(path)).Append('\n');
                    }
                }
            }

            static string Mode(string path) => OperatingSystem.IsWindows() ? string.Empty : " " + File.GetUnixFileMode(path);
        }

        public void Dispose()
        {
            // Junctions are removed on their own first: a recursive delete on Windows does not get past them.
            if (OperatingSystem.IsWindows())
            {
                foreach (string path in Directory.GetDirectories(Target))
                {
                    if (new DirectoryInfo(path).LinkTarget is not null)
                    {
                        Directory.Delete(path);
                    }
                }
            }

            _temp.Dispose();
        }
    }

    private static readonly ArchiveExtractOptions s_through = new() { AllowWriteThroughSymlinks = true };

    private static ArchiveExtractOptions Options(bool through, LinkPolicy symlinks = LinkPolicy.Safe, ExistingFilePolicy existing = ExistingFilePolicy.Fail) =>
        new() { AllowWriteThroughSymlinks = through, Symlinks = symlinks, Existing = existing };

    private static void NeedsLinks() => TestLinks.Require();

    private static bool CaseInsensitive()
    {
        using var t = new TempDir();
        File.WriteAllText(t.Combine("a"), string.Empty);
        return File.Exists(t.Combine("A"));
    }

    // Runs the extraction and checks that whatever happened, nothing beside the target changed.
    private static string? Run(Sandbox box, byte[] archive, ArchiveExtractOptions? options = null)
    {
        string before = box.Snapshot();
        string? rule = null;
        try
        {
            Archive.Extract(new MemoryStream(archive), box.Target, options);
        }
        catch (ArchiveSafetyException e)
        {
            rule = e.Rule;
        }

        Assert.Equal(before, box.Snapshot());
        return rule;
    }

    private static RawTar Link(RawTar tar, string name, string target) => tar.Entry(name, '2', link: target);

    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    private static byte[] Build(string format, params (string Name, string? Link, string? Content)[] entries)
    {
        if (format == "tar")
        {
            var tar = new RawTar();
            foreach (var (name, link, content) in entries)
            {
                tar = link is not null ? Link(tar, name, link) : content is not null ? tar.Entry(name, data: Text(content)) : tar.Entry(name + "/", '5');
            }

            return tar.End();
        }

        var output = new MemoryStream();
        using (ArchiveWriter writer = format == "zip" ? new ZipWriter(output, leaveOpen: true) : new CpioWriter(output, leaveOpen: true))
        {
            foreach (var (name, link, content) in entries)
            {
                var entry = new ArchiveEntry
                {
                    Name = link is null && content is null && format == "zip" ? name + "/" : name,
                    Kind = link is not null ? ArchiveEntryKind.Symlink : content is not null ? ArchiveEntryKind.File : ArchiveEntryKind.Directory,
                    LinkTarget = link,
                    Size = content?.Length ?? 0,
                };
                writer.WriteEntry(entry, content is null ? default : Text(content));
            }
        }

        return output.ToArray();
    }

    // ---- links created through links ----

    [Theory]
    [InlineData("tar")]
    [InlineData("zip")]
    [InlineData("cpio")]
    public void ALinkMadeThroughAnotherIsCheckedWhereItLands(string format)
    {
        NeedsLinks();
        using var box = new Sandbox();
        byte[] archive = Build(format, ("a", null, null), ("a/b", "..", null), ("a/b/c", "..", null), ("c/zz", null, "evil"));
        Assert.Equal("link-escape", Run(box, archive, s_through));
        Assert.False(File.Exists(Path.Combine(box.Target, "..", "zz")));
    }

    [Theory]
    [InlineData("tar")]
    [InlineData("zip")]
    [InlineData("cpio")]
    public void ALinkMadeThroughADeeperLinkIsCheckedWhereItLands(string format)
    {
        NeedsLinks();
        using var box = new Sandbox();
        byte[] archive = Build(format, ("d/e", null, null), ("d/e/up", "../..", null), ("d/e/up/x", "../..", null), ("x/zz", null, "evil"));
        Assert.Equal("link-escape", Run(box, archive, s_through));
    }

    [Fact]
    public async Task ALinkMadeThroughAnotherIsCheckedWhenExtractingAsynchronously()
    {
        NeedsLinks();
        using var box = new Sandbox();
        byte[] archive = Build("tar", ("a", null, null), ("a/b", "..", null), ("a/b/c", "..", null), ("c/zz", null, "evil"));
        string before = box.Snapshot();
        var e = await Assert.ThrowsAsync<ArchiveSafetyException>(async () => await Archive.ExtractAsync(new MemoryStream(archive), box.Target, s_through));
        Assert.Equal("link-escape", e.Rule);
        Assert.Equal(before, box.Snapshot());

        using var other = new Sandbox();
        using Archive opened = Archive.Open(new MemoryStream(archive));
        Assert.Throws<ArchiveSafetyException>(() => opened.Extract(other.Target, s_through));
    }

    [Fact]
    public void WithoutWriteThroughALinkCannotBeMadeThroughAnother()
    {
        NeedsLinks();
        using var box = new Sandbox();
        byte[] archive = Build("tar", ("a", null, null), ("a/b", "..", null), ("a/b/c", "..", null), ("c/zz", null, "evil"));
        Assert.Equal("link-write-through", Run(box, archive));
    }

    [Fact]
    public void ALinkMovedDeeperMayClimbAsFarAsItsRealPlaceAllows()
    {
        NeedsLinks();
        using var box = new Sandbox();
        byte[] archive = Build("tar", ("deep/er", null, null), ("l", "deep/er", null), ("l/up", "../..", null), ("l/up/f", null, "x"));
        Assert.Null(Run(box, archive, s_through));
        Assert.Equal("x", box.Read("f"));
    }

    // ---- hard links ----

    [Theory]
    [InlineData("f", "f")]
    [InlineData("f", "./f")]
    [InlineData("d/f", "d\\f")]
    public void AHardLinkOntoItsOwnTargetKeepsTheFile(string name, string target)
    {
        using var box = new Sandbox();
        byte[] tar = new RawTar().Entry(name, data: Text("body")).Entry(name, '1', link: target).End();
        Assert.Null(Run(box, tar, Options(false, existing: ExistingFilePolicy.Overwrite)));
        Assert.Equal("body", box.Read(name));
        Assert.Single(Directory.GetFiles(box.Target, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void AHardLinkOntoItsOwnTargetStillFollowsTheExistingFilePolicy()
    {
        byte[] tar = new RawTar().Entry("f", data: Text("body")).Entry("f", '1', link: "f").End();
        using var box = new Sandbox();
        Assert.Equal("existing-file", Run(box, tar));
        Assert.Equal("body", box.Read("f"));

        using var other = new Sandbox();
        Assert.Null(Run(other, tar, Options(false, existing: ExistingFilePolicy.Skip)));
        Assert.Equal("body", other.Read("f"));
    }

    [Fact]
    public void AHardLinkDifferingOnlyInCaseFromItsTargetKeepsTheContent()
    {
        using var box = new Sandbox();
        byte[] tar = new RawTar().Entry("f", data: Text("body")).Entry("F", '1', link: "f").End();
        Assert.Null(Run(box, tar, Options(false, existing: ExistingFilePolicy.Overwrite)));
        Assert.Equal("body", box.Read("f"));
        Assert.Equal("body", box.Read("F"));
        Assert.Equal(CaseInsensitive() ? 1 : 2, Directory.GetFiles(box.Target).Length);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AHardLinkCopiesTheFileTheExtractionWroteEvenIfItsPathWasRedirected(bool outward)
    {
        NeedsLinks();
        using var box = new Sandbox();
        var tar = new RawTar().Entry("real/", '5').Entry("other/", '5').Entry("other/f", data: Text("two"));
        Link(tar, "l", "real").Entry("l/f", data: Text("one"));
        Link(tar, "l", outward ? box.Outside : "other").Entry("h", '1', link: "l/f");
        Assert.Null(Run(box, tar.End(), Options(true, outward ? LinkPolicy.Unsafe : LinkPolicy.Safe, ExistingFilePolicy.Overwrite)));
        Assert.Equal("one", box.Read("h"));
    }

    // ---- links already in the target ----

    public static TheoryData<string, LinkPolicy> ThroughDiskLink()
    {
        var data = new TheoryData<string, LinkPolicy>();
        foreach (string kind in new[] { "file", "deep file", "directory", "directory itself", "symlink", "hard link" })
        {
            data.Add(kind, LinkPolicy.Safe);
            data.Add(kind, LinkPolicy.Skip);
        }

        return data;
    }

    private static byte[] ThroughOut(string kind)
    {
        var tar = new RawTar().Entry("f", data: Text("evil"));
        switch (kind)
        {
            case "file": tar.Entry("out/zz", data: Text("evil")); break;
            case "deep file": tar.Entry("out/new/zz", data: Text("evil")); break;
            case "directory": tar.Entry("out/zz/", '5'); break;
            case "directory itself": tar.Entry("out/", '5'); break;
            case "symlink": Link(tar, "out/zz", "f"); break;
            default: tar.Entry("out/zz", '1', link: "f"); break;
        }

        return tar.End();
    }

    [Theory]
    [MemberData(nameof(ThroughDiskLink))]
    public void ALinkAlreadyInTheTargetThatLeadsOutIsNotWrittenThrough(string kind, LinkPolicy symlinks)
    {
        NeedsLinks();
        foreach (bool through in new[] { false, true })
        {
            using var box = new Sandbox();
            Directory.CreateSymbolicLink(box.In("out"), Path.Combine(box.Outside, "dir"));
            string? rule = Run(box, ThroughOut(kind), Options(through, symlinks, ExistingFilePolicy.Overwrite));
            Assert.Equal("link-write-through", rule);
        }
    }

    [Fact]
    public void UnsafeLinksWithWriteThroughStillFollowAnyLink()
    {
        NeedsLinks();
        using var box = new Sandbox();
        Directory.CreateSymbolicLink(box.In("out"), Path.Combine(box.Outside, "dir"));
        Archive.Extract(new MemoryStream(ThroughOut("file")), box.Target, Options(true, LinkPolicy.Unsafe));
        Assert.Equal("evil", File.ReadAllText(Path.Combine(box.Outside, "dir", "zz")));
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("absolute")]
    [InlineData("chained")]
    public void ALinkAlreadyInTheTargetThatStaysInsideIsFollowedWhenAllowed(string kind)
    {
        NeedsLinks();
        using var box = new Sandbox();
        Directory.CreateDirectory(box.In("real"));
        Directory.CreateSymbolicLink(box.In("l"), kind == "absolute" ? box.In("real") : "real");
        if (kind == "chained")
        {
            Directory.CreateSymbolicLink(box.In("m"), "l");
        }

        string name = kind == "chained" ? "m" : "l";
        Assert.Null(Run(box, ThroughOutNamed(name), s_through));
        Assert.Equal("x", box.Read(Path.Combine("real", "zz")));
        Assert.Equal("x", box.Read(Path.Combine("real", "h")));

        static byte[] ThroughOutNamed(string l) => new RawTar().Entry(l + "/zz", data: Text("x")).Entry(l + "/h", '1', link: l + "/zz").End();
    }

    [Theory]
    [InlineData("f")]
    [InlineData("symlink")]
    [InlineData("hard link")]
    public void ALinkInTheDestinationIsReplacedNotFollowed(string kind)
    {
        NeedsLinks();
        using var box = new Sandbox();
        File.CreateSymbolicLink(box.In("x"), Path.Combine(box.Outside, "f"));
        var tar = new RawTar().Entry("f", data: Text("new"));
        _ = kind switch
        {
            "symlink" => Link(tar, "x", "f"),
            "hard link" => tar.Entry("x", '1', link: "f"),
            _ => tar.Entry("x", data: Text("new")),
        };
        Assert.Null(Run(box, tar.End(), Options(false, existing: ExistingFilePolicy.Overwrite)));
        Assert.Equal("new", box.Read("x"));
    }

    [Theory]
    [InlineData("disk/f")]
    [InlineData("disk")]
    [InlineData("./disk/./f")]
    [InlineData("disk/missing")]
    public void ANewLinkThatWouldLeadOutThroughAnExistingOneIsRefused(string target)
    {
        NeedsLinks();
        foreach (bool through in new[] { false, true })
        {
            using var box = new Sandbox();
            Directory.CreateSymbolicLink(box.In("disk"), box.Outside);
            byte[] tar = Link(new RawTar(), "n", target).End();
            Assert.Equal("link-escape", Run(box, tar, Options(through)));
            Assert.False(File.Exists(box.In("n")));
            Assert.Null(Run(box, tar, Options(through, LinkPolicy.Skip)));
        }
    }

    [Fact]
    public void AnExistingEntryIsSkippedBeforeItsNewLinkTargetMatters()
    {
        NeedsLinks();
        using var box = new Sandbox();
        Directory.CreateSymbolicLink(box.In("disk"), box.Outside);
        File.WriteAllText(box.In("n"), "kept");
        Assert.Null(Run(box, Link(new RawTar(), "n", "disk/f").End(), Options(false, existing: ExistingFilePolicy.Skip)));
        Assert.Equal("kept", box.Read("n"));
    }

    [Fact]
    public void LinksThatLoopDoNotHangAndCannotBeWrittenThrough()
    {
        NeedsLinks();
        var tar = new RawTar();
        Link(tar, "a", "b");
        Link(tar, "b", "a");
        Link(tar, "c", "a/x");
        tar.Entry("a/x", data: Text("x"));
        using var box = new Sandbox();
        Assert.Equal("link-write-through", Run(box, tar.End(), s_through));
    }

    // ---- paths that change under later entries ----

    [Fact]
    public void ARedirectedLinkIsFollowedAfresh()
    {
        NeedsLinks();
        var tar = new RawTar().Entry("a/", '5').Entry("b/", '5');
        Link(tar, "l", "a").Entry("l/s/one", data: Text("1"));
        Link(tar, "l", "b").Entry("l/s/two", data: Text("2"));
        using var box = new Sandbox();
        Assert.Null(Run(box, tar.End(), Options(true, existing: ExistingFilePolicy.Overwrite)));
        Assert.Equal("1", box.Read(Path.Combine("a", "s", "one")));
        Assert.Equal("2", box.Read(Path.Combine("b", "s", "two")));
    }

    [Fact]
    public void ARedirectedLinkInTheMiddleOfAChainIsFollowedAfresh()
    {
        NeedsLinks();
        var tar = new RawTar().Entry("a/", '5').Entry("b/", '5');
        Link(tar, "l1", "a");
        Link(tar, "l2", "l1").Entry("l2/one", data: Text("1"));
        Link(tar, "l1", "b").Entry("l2/two", data: Text("2"));
        using var box = new Sandbox();
        Assert.Null(Run(box, tar.End(), Options(true, existing: ExistingFilePolicy.Overwrite)));
        Assert.Equal("1", box.Read(Path.Combine("a", "one")));
        Assert.Equal("2", box.Read(Path.Combine("b", "two")));
    }

    [Fact]
    public void DirectoryMetadataStaysWithTheDirectoryWhenItsPathIsRedirected()
    {
        NeedsLinks();
        using var box = new Sandbox();
        var tar = new RawTar().Entry("real/", '5');
        Link(tar, "l", "real").Entry("l/dir/", '5', mode: Convert.ToInt32("700", 8));
        Link(tar, "l", box.Outside);
        Assert.Null(Run(box, tar.End(), Options(true, LinkPolicy.Unsafe, ExistingFilePolicy.Overwrite)));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal((UnixFileMode)Convert.ToInt32("700", 8), File.GetUnixFileMode(box.In(Path.Combine("real", "dir"))));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADirectoryIsNeverReplacedByALink(bool through)
    {
        NeedsLinks();
        foreach (var tar in new[] { new RawTar().Entry("d/", '5'), new RawTar().Entry("d/f", data: Text("x")) })
        {
            using var box = new Sandbox();
            Assert.Equal("existing-file", Run(box, Link(tar, "d", ".").End(), Options(through, existing: ExistingFilePolicy.Overwrite)));
        }
    }

    [Theory]
    [InlineData("..\\..\\x", 0)]
    [InlineData("..\\x", 0)]
    [InlineData("a/..", 0)]
    [InlineData("./../x", 0)]
    public void BackslashesAndDotDotInTargetsAreRefused(string target, int depth)
    {
        NeedsLinks();
        using var box = new Sandbox();
        Assert.Equal("link-escape", Run(box, Link(new RawTar(), "n" + depth, target).End(), s_through));
    }

    [Fact]
    public void BackslashNamesAreCheckedWhereTheyLand()
    {
        NeedsLinks();
        using var box = new Sandbox();
        byte[] tar = Build("tar", ("a", null, null), ("a\\b", "..", null), ("a\\b\\c", "..", null), ("c\\zz", null, "evil"));
        Assert.Equal("link-escape", Run(box, tar, s_through));
    }

    [Fact]
    public void LongLinkTargetsThatLeadNowhereAreQuickToCheck()
    {
        NeedsLinks();
        using var box = new Sandbox();
        var tar = new RawTar();
        string target = string.Join('/', Enumerable.Repeat("a", 1500));
        for (int i = 0; i < 2000; i++)
        {
            tar.Pax(("linkpath", target)).Entry("n" + i, '2', link: "a");
        }

        var clock = Stopwatch.StartNew();
        try
        {
            Run(box, tar.End());
        }
        catch (IOException)
        {
            // Some systems refuse to create a link with a target this long.
        }
        catch (CompressionLimitException)
        {
            // Every component counts, so this many long targets can use up the budget.
        }

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), clock.Elapsed.ToString());
    }

    // ---- links made after a link that goes through their name ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALinkThatLaterLeadsOutIsRemovedEvenWhenExtractionStopsEarly(bool stopsEarly)
    {
        NeedsLinks();
        using var box = new Sandbox();
        Directory.CreateDirectory(box.In("sub"));
        Directory.CreateSymbolicLink(box.In(Path.Combine("sub", "ext")), box.Outside);
        var tar = new RawTar();
        Link(tar, "x", "y/ext");
        Link(tar, "y", "sub");
        if (stopsEarly)
        {
            tar.Entry("../bad", data: Text("x"));
        }

        Assert.Equal(stopsEarly ? "path-traversal" : "link-escape", Run(box, tar.End()));
        Assert.Null(new FileInfo(box.In("x")).LinkTarget);
        Assert.Equal("sub", new FileInfo(box.In("y")).LinkTarget);
    }

    // ---- cost ----

    // A chain of links deep in the tree, so that following its head costs thousands of file-system calls.
    private static RawTar Chain()
    {
        string down = string.Concat(Enumerable.Repeat("d/", 60));
        string up = string.Concat(Enumerable.Repeat("../", 60));
        var tar = new RawTar().Pax(("path", down)).Entry("n", '5').Entry("end/", '5');
        for (int i = 0; i < 120; i++)
        {
            tar.Pax(("path", $"{down}l{i}"), ("linkpath", i == 119 ? up + "end" : $"{up}{down}l{i + 1}")).Entry("n", '2', link: "n");
        }
        return tar;
    }

    private static readonly string s_head = string.Concat(Enumerable.Repeat("d/", 60)) + "l0";

    [Fact]
    public void FollowingLinksIsBoundedForTheWholeExtraction()
    {
        NeedsLinks();
        using var box = new Sandbox();
        RawTar tar = Chain();
        for (int i = 0; i < 3000; i++)
        {
            tar.Pax(("linkpath", s_head)).Entry("m" + i, '2', link: "m");
        }

        var clock = Stopwatch.StartNew();
        var e = Assert.Throws<CompressionLimitException>(() => Archive.Extract(new MemoryStream(tar.End()), box.Target));
        Assert.True(clock.Elapsed < TimeSpan.FromMinutes(3), clock.Elapsed.ToString());
        Assert.Equal("LinkResolutionSteps", e.LimitName);
    }

    [Fact]
    public void ALongChainIsFollowedOnceForTheFilesWrittenThroughIt()
    {
        NeedsLinks();
        using var box = new Sandbox();
        RawTar tar = Chain();
        tar.Pax(("linkpath", s_head)).Entry("head", '2', link: "h");
        for (int i = 0; i < 3000; i++)
        {
            tar.Entry("head/f" + i, data: Text("x"));
        }

        var clock = Stopwatch.StartNew();
        Assert.Null(Run(box, tar.End(), s_through));
        Assert.True(clock.Elapsed < TimeSpan.FromMinutes(3), clock.Elapsed.ToString());
        Assert.Equal(3000, Directory.GetFiles(box.In("end")).Length);
    }

    [Fact]
    public void ADirectoryGetsItsModeEvenWhenALinkIsRemovedAtTheEnd()
    {
        NeedsLinks();
        using var box = new Sandbox();
        Directory.CreateDirectory(box.In("sub"));
        Directory.CreateSymbolicLink(box.In(Path.Combine("sub", "ext")), box.Outside);
        var tar = new RawTar().Entry("d/", '5', mode: Convert.ToInt32("700", 8));
        Link(tar, "x", "y/ext");
        Link(tar, "y", "sub");
        Assert.Equal("link-escape", Run(box, tar.End()));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal((UnixFileMode)Convert.ToInt32("700", 8), File.GetUnixFileMode(box.In("d")));
        }
    }

    [Fact]
    public void ArchivesFullOfOrdinaryLinksStayUnderTheBound()
    {
        NeedsLinks();
        using var box = new Sandbox();
        var tar = new RawTar().Entry("versions/1.2.3/lib/", '5');
        Link(tar, "current", "versions/1.2.3");
        for (int i = 0; i < 3000; i++)
        {
            tar.Entry($"current/lib/f{i}", data: Text("x"));
            Link(tar, $"current/lib/s{i}", $"f{i}");
        }

        Assert.Null(Run(box, tar.End(), s_through));
    }

    // ---- the target itself reached through a link ----

    [Fact]
    public void ATargetReachedThroughALinkWorks()
    {
        NeedsLinks();
        using var box = new Sandbox();
        string alias = Path.Combine(box.Root, "p", "alias");
        Directory.CreateSymbolicLink(alias, box.Target);
        Directory.CreateDirectory(box.In("abs-real"));
        Directory.CreateSymbolicLink(box.In("by-alias"), Path.Combine(alias, "abs-real"));
        Directory.CreateSymbolicLink(box.In("by-real"), box.In("abs-real"));
        var tar = new RawTar().Entry("sub/", '5');
        Link(tar, "l", "sub").Entry("l/f", data: Text("x")).Entry("by-alias/a", data: Text("a")).Entry("by-real/r", data: Text("r"));
        Link(tar, "l/g", "f");
        Link(tar, "l/up", "../by-alias/a");
        Archive.Extract(new MemoryStream(tar.End()), alias, s_through);
        Assert.Equal("x", box.Read(Path.Combine("sub", "g")));
        Assert.Equal("a", box.Read(Path.Combine("abs-real", "a")));
        Assert.Equal("r", box.Read(Path.Combine("abs-real", "r")));
        var e = Assert.Throws<ArchiveSafetyException>(() => Archive.Extract(new MemoryStream(Build("tar", ("a", null, null), ("a/b", "..", null), ("a/b/c", "..", null), ("c/zz", null, "evil"))), alias, s_through));
        Assert.Equal("link-escape", e.Rule);
    }

    // ---- names that differ only in case ----

    [Fact]
    public void ALinkFoundUnderAnotherCaseIsStillALink()
    {
        NeedsLinks();
        using var box = new Sandbox();
        Directory.CreateSymbolicLink(box.In("D"), Path.Combine(box.Outside, "dir"));
        string? rule = Run(box, new RawTar().Entry("d/zz", data: Text("x")).End(), s_through);
        Assert.Equal(CaseInsensitive() ? "link-write-through" : null, rule);
    }

    // ---- Windows ----

    [Theory]
    [InlineData("a/C:/x/y")]
    [InlineData("a/C:x")]
    [InlineData("sub/Z:/x")]
    [InlineData("ff:stream")]
    public void ColonsInLaterNameComponentsAreRefusedOnWindows(string name)
    {
        using var box = new Sandbox();
        byte[] tar = new RawTar().Entry(name, data: Text("x")).End();
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("invalid-name", Run(box, tar));
            Assert.Empty(Directory.GetFileSystemEntries(box.Target));
        }
        else
        {
            Assert.Null(Run(box, tar));
        }
    }

    [Theory]
    [InlineData("a/C:/{0}/f", UnsafePathHandling.Reject)]
    [InlineData("a\\C:{0}\\f", UnsafePathHandling.Reject)]
    [InlineData("C:C:/{0}/f", UnsafePathHandling.Sanitize)]
    public void ADriveInALaterComponentCreatesNothingElsewhere(string pattern, UnsafePathHandling unsafePaths)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "drives");
        using var box = new Sandbox();
        string probe = "onearchive-probe-" + Guid.NewGuid().ToString("N");
        // Both the current directory of the drive and its root: which one a later drive leads to depends on what follows it.
        string[] elsewhere = [Path.GetFullPath("C:" + probe), @"C:\" + probe];
        byte[] tar = new RawTar().Entry(string.Format(System.Globalization.CultureInfo.InvariantCulture, pattern, probe), data: Text("x")).End();
        try
        {
            Run(box, tar, new ArchiveExtractOptions { UnsafePaths = unsafePaths });
            Assert.DoesNotContain(elsewhere, Directory.Exists);
        }
        finally
        {
            foreach (string created in elsewhere.Where(Directory.Exists))
            {
                Directory.Delete(created, true);
            }
        }
    }

    [Theory]
    [InlineData("a/.. /.. /x")]
    [InlineData("a/.../.../x")]
    [InlineData(".. /x")]
    public void NamesMadeOfDotsAndSpacesStayInside(string name)
    {
        using var box = new Sandbox();
        try
        {
            Run(box, new RawTar().Entry(name, data: Text("x")).End());
        }
        catch (IOException)
        {
            // A platform may refuse such a name; nothing beside the target changed (checked below).
        }

        Assert.False(File.Exists(Path.Combine(box.Root, "p", "q", "x")));
        Assert.False(File.Exists(Path.Combine(box.Root, "p", "x")));
    }

    [Theory]
    [InlineData("jj/zz")]
    [InlineData("JJ/zz")]
    [InlineData("jj./zz")]
    [InlineData("jj::$INDEX_ALLOCATION/zz")]
    [InlineData("jj:$I30:$INDEX_ALLOCATION/zz")]
    public void AJunctionThatLeadsOutIsNotWrittenThrough(string name)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "junctions");
        foreach (bool through in new[] { false, true })
        {
            using var box = new Sandbox();
            Junction(box.In("jj"), Path.Combine(box.Outside, "dir"));
            string? rule = Run(box, new RawTar().Entry(name, data: Text("x")).End(), Options(through, existing: ExistingFilePolicy.Overwrite));
            Assert.Equal(name.Contains(':', StringComparison.Ordinal) ? "invalid-name" : "link-write-through", rule);
        }
    }

    [Fact]
    public void AJunctionToAWholeVolumeIsNotWrittenThrough()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "junctions");
        using var box = new Sandbox();
        string drive = Path.GetPathRoot(box.Root)!;
        using var mountvol = Process.Start(new ProcessStartInfo("mountvol", drive + " /L") { RedirectStandardOutput = true })!;
        string volume = mountvol.StandardOutput.ReadToEnd().Trim();
        mountvol.WaitForExit();
        Junction(box.In("vol"), volume);
        string probe = "onearchive-probe-" + Guid.NewGuid().ToString("N");
        try
        {
            Assert.Equal("link-write-through", Run(box, new RawTar().Entry("vol/" + probe + "/f", data: Text("x")).End(), s_through));
        }
        finally
        {
            if (Directory.Exists(drive + probe))
            {
                Directory.Delete(drive + probe, true);
            }
        }
    }

    [Fact]
    public void AJunctionThatStaysInsideIsFollowedWhenAllowed()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "junctions");
        using var box = new Sandbox();
        Directory.CreateDirectory(box.In("real"));
        Junction(box.In("j"), box.In("real"));
        Assert.Null(Run(box, new RawTar().Entry("j/sub/zz", data: Text("x")).End(), s_through));
        Assert.Equal("x", box.Read(Path.Combine("real", "sub", "zz")));
    }

    private static void Junction(string link, string target)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }
}
