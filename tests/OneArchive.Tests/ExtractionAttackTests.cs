using System.Text;
using RecursiveAI.OneCompress;

namespace RecursiveAI.OneArchive.Tests;

/// <summary>Hostile orders of entries, replaced links, cancellation and failing sources against extraction and reading.</summary>
public class ExtractionAttackTests
{
    // Windows takes two spellings for one file. The link that is re-made as a directory link at the end must be the one that
    // is there, not an earlier one under another spelling: that one was not checked again and may lead outside by now.
    [Theory]
    [InlineData("X", "x")]
    [InlineData("x", "x.")]
    public void AReplacedLinkIsNotBroughtBackUnderAnotherSpelling(string first, string second)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "two spellings of one file are a Windows matter");
        TestLinks.Require();
        using var t = new TempDir();
        string target = t.Combine("target");
        string outside = t.Combine("outside");
        Directory.CreateDirectory(Path.Combine(target, "sub"));
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret"), "secret");
        File.WriteAllText(Path.Combine(target, "keep"), "keep");
        Directory.CreateSymbolicLink(Path.Combine(target, "sub", "ext"), outside);

        byte[] tar = new RawTar()
            .Entry(first, '2', link: "y/ext")
            .Entry("y", '2', link: "sub")
            .Entry(second, '2', link: "keep")
            .End();
        Archive.Extract(new MemoryStream(tar), target, new() { Existing = ExistingFilePolicy.Overwrite });

        Assert.Equal("keep", new FileInfo(Path.Combine(target, "x")).LinkTarget);
        Assert.False(File.Exists(Path.Combine(target, "x", "secret")));
    }

    // The same on any platform: the link is changed on disk just before the kinds are settled, as a replacement under
    // another spelling would change it. The link made anew must keep what is there, not what was first written.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMadeAnewLinkKeepsTheTargetItHasOnDisk(bool stopsEarly)
    {
        TestLinks.Require();
        using var t = new TempDir();
        string target = t.Combine("target");
        string link = Path.Combine(target, "x");
        var hook = new LinkKindHook
        {
            BeforeRemaking = () =>
            {
                File.Delete(link);
                File.CreateSymbolicLink(link, "now");
            },
        };
        var tar = new RawTar().Entry("first/", '5').Entry("now/", '5').Entry("x", '2', link: "first");
        if (stopsEarly)
        {
            tar.Entry("../bad");
        }

        void Run() => Archive.Extract(new MemoryStream(tar.End()), target, new() { LinkKinds = hook });
        if (stopsEarly)
        {
            Assert.Throws<ArchiveSafetyException>(Run);
        }
        else
        {
            Run();
        }

        Assert.Equal("x", Path.GetFileName(Assert.Single(hook.Remade)));
        Assert.Equal("now", new FileInfo(link).LinkTarget);
    }

    // Looking at a path on another machine contacts it, so a walk held to one root gives up before that.
    [Fact]
    public void AWalkHeldToOneRootDoesNotLeaveIt()
    {
        using var t = new TempDir();
        string root = Path.GetPathRoot(t.Root)!;
        string elsewhere = OperatingSystem.IsWindows() ? @"\\server.invalid\share\dir" : t.Root;
        string held = OperatingSystem.IsWindows() ? root : "another root";
        Assert.Null(Internal.PathRules.FollowLinks(root, elsewhere, long.MaxValue, Internal.PathRules.MaxResolvedLength, null, out long steps, out bool loop, held));
        Assert.False(loop);
        Assert.InRange(steps, 0, 16 + t.Root.Length);
        Assert.NotNull(Internal.PathRules.FollowLinks(root, t.Root, long.MaxValue, Internal.PathRules.MaxResolvedLength, null, out _, out _, root));
    }

    [Fact]
    public void ALinkOffTheVolumeStaysAFileLink()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "network shares are a Windows matter");
        TestLinks.Require();
        using var t = new TempDir();
        byte[] tar = new RawTar().Entry("x", '2', link: @"\\server.invalid\share").Entry("y", '2', link: "x").End();
        Archive.Extract(new MemoryStream(tar), t.Combine("out"), new() { Symlinks = LinkPolicy.Unsafe });
        Assert.False(File.GetAttributes(t.Combine("out/x")).HasFlag(FileAttributes.Directory));
        Assert.False(File.GetAttributes(t.Combine("out/y")).HasFlag(FileAttributes.Directory));
    }

    // A directory the run made is its own under any spelling of its name the file system takes.
    [Fact]
    public void ADirectoryMadeUnderOneSpellingGetsTheTimeOfItsEntryUnderAnother()
    {
        using var t = new TempDir();
        Directory.CreateDirectory(t.Combine("probe"));
        Assert.SkipUnless(Directory.Exists(t.Combine("PROBE")), "a file system that ignores case");
        byte[] tar = new RawTar().Entry("d/f").Entry("D/", '5').End();
        Archive.Extract(new MemoryStream(tar), t.Combine("out"));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000).UtcDateTime, Directory.GetLastWriteTimeUtc(t.Combine("out/d")));
    }

    // A directory's time that the file system cannot hold must not replace the error that stopped the extraction.
    [Fact]
    public void TheErrorThatStoppedExtractionIsTheOneReported()
    {
        using var t = new TempDir();
        byte[] tar = new RawTar().Pax(("mtime", "-12000000000")).Entry("d/", '5').Entry("../bad").End();
        Assert.Throws<ArchiveSafetyException>(() => Archive.Extract(new MemoryStream(tar), t.Combine("out")));
    }

    // A time no file system need hold is applied or left out, never an error.
    [Fact]
    public void ATimeTheFileSystemCannotHoldDoesNotStopExtraction()
    {
        using var t = new TempDir();
        byte[] tar = new RawTar().Pax(("mtime", "-12000000000")).Entry("d/", '5').Pax(("mtime", "-12000000000")).Entry("d/f").End();
        Assert.Equal(2, Archive.Extract(new MemoryStream(tar), t.Combine("out")).EntriesExtracted);
    }

    // A step of finishing up fails after the extraction has already failed, or has found a link to remove.
    [Theory]
    [InlineData("../bad", "path-traversal")]
    [InlineData(null, "link-escape")]
    public void AFailureWhileFinishingDoesNotReplaceTheError(string? bad, string rule)
    {
        TestLinks.Require();
        using var t = new TempDir();
        Directory.CreateDirectory(t.Combine("out/sub"));
        Directory.CreateDirectory(t.Combine("outside"));
        Directory.CreateSymbolicLink(t.Combine("out/sub/ext"), t.Combine("outside"));
        var tar = new RawTar();
        if (bad is null)
        {
            tar.Entry("x", '2', link: "y/ext").Entry("y", '2', link: "sub");
        }
        else
        {
            tar.Entry(bad);
        }

        var hook = new LinkKindHook { BeforeRemaking = () => throw new IOException("finishing failed") };
        var e = Assert.Throws<ArchiveSafetyException>(() => Archive.Extract(new MemoryStream(tar.End()), t.Combine("out"), new() { LinkKinds = hook }));
        Assert.Equal(rule, e.Rule);
    }

    // The first link's check fails; the outward one after it must still be found and removed.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALinkThatCannotBeCheckedDoesNotLeaveLaterOnesUnchecked(bool stopsEarly)
    {
        TestLinks.Require();
        using var t = new TempDir();
        Directory.CreateDirectory(t.Combine("out/sub"));
        Directory.CreateDirectory(t.Combine("outside"));
        Directory.CreateSymbolicLink(t.Combine("out/sub/ext"), t.Combine("outside"));
        var tar = new RawTar().Entry("a", '2', link: "sub").Entry("x", '2', link: "y/ext").Entry("y", '2', link: "sub");
        if (stopsEarly)
        {
            tar.Entry("../bad");
        }

        var hook = new LinkKindHook
        {
            Checking = path =>
            {
                if (Path.GetFileName(path) == "a")
                {
                    throw new IOException("cannot check");
                }
            },
        };
        Exception? e = Record.Exception(() => Archive.Extract(new MemoryStream(tar.End()), t.Combine("out"), new() { LinkKinds = hook }));
        Assert.IsType(stopsEarly ? typeof(ArchiveSafetyException) : typeof(IOException), e);
        Assert.Null(new FileInfo(t.Combine("out/a")).LinkTarget);
        Assert.Null(new FileInfo(t.Combine("out/x")).LinkTarget);
    }

    public static TheoryData<string, bool> Containers => new()
    {
        { "tar", false }, { "tar", true }, { "tar.gz", false }, { "tar.xz", true }, { "zip", false }, { "zip", true }, { "7z", false }, { "7z", true },
        { "cpio", false }, { "iso", false }, { "iso", true }, { "cfb", false },
    };

    private static byte[] Body(int i) => Enumerable.Range(0, 3000 + (i * 70_000)).Select(n => (byte)((n * (i + 3)) + (n >> 9))).ToArray();

    private static byte[] Build(string format)
    {
        var output = new MemoryStream();
        ArchiveFormat kind = format switch
        {
            "zip" => ArchiveFormat.Zip,
            "7z" => ArchiveFormat.SevenZip,
            "cpio" => ArchiveFormat.Cpio,
            "iso" => ArchiveFormat.Iso,
            "cfb" => ArchiveFormat.CompoundFile,
            _ => ArchiveFormat.Tar,
        };
        ArchiveCompression compression = format switch { "tar.gz" => ArchiveCompression.Gzip, "tar.xz" => ArchiveCompression.Xz, _ => ArchiveCompression.None };
        ArchiveBuilder builder = Archive.Create(output, new() { Format = kind, Compression = compression, LeaveOpen = true });
        for (int i = 0; i < 4; i++)
        {
            builder.Add(new ArchiveEntry { Name = "d/f" + i, Kind = ArchiveEntryKind.File, Size = Body(i).Length }, Body(i));
        }

        builder.Save();
        return output.ToArray();
    }

    // Fails or cancels at the given read of the source.
    private sealed class Tripwire(byte[] data, int at, Action trip) : MemoryStream(data, writable: false)
    {
        public int Reads { get; private set; }

        private void Count()
        {
            if (++Reads == at)
            {
                trip();
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Count();
            return base.Read(buffer, offset, Math.Min(count, 4096));
        }

        public override int Read(Span<byte> buffer)
        {
            Count();
            return base.Read(buffer[..Math.Min(buffer.Length, 4096)]);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => new(Read(buffer.Span));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.FromResult(Read(buffer, offset, count));
    }

    // Wherever the source fails or the token is cancelled, every file left behind is whole.
    [Theory]
    [MemberData(nameof(Containers))]
    public async Task NoHalfFileIsLeftWhereverExtractionStops(string format, bool async)
    {
        byte[] archive = Build(format);
        var problems = new StringBuilder();
        using var t = new TempDir();
        foreach (bool cancelling in (bool[])[true, false])
        {
            int stride = 1;
            for (int at = 1; at < 2000; at += stride)
            {
                stride = at < 40 ? 1 : 7;
                using var cancel = new CancellationTokenSource();
                var source = new Tripwire(archive, at, cancelling ? cancel.Cancel : () => throw new IOException("the disk is gone"));
                string target = t.Combine(cancelling + "-" + at);
                Exception? thrown = null;
                try
                {
                    if (async)
                    {
                        await Archive.ExtractAsync(source, target, null, cancel.Token);
                    }
                    else
                    {
                        Archive.Extract(source, target, null, cancel.Token);
                    }
                }
                catch (Exception e)
                {
                    thrown = e;
                }

                if (thrown is not null && !(cancelling ? thrown is OperationCanceledException : thrown is IOException))
                {
                    problems.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"cancel={cancelling} at read {at}: {thrown.GetType().Name}: {thrown.Message}");
                }

                for (int i = 0; i < 4; i++)
                {
                    string path = Path.Combine(target, "d", "f" + i);
                    if (File.Exists(path) ? !File.ReadAllBytes(path).AsSpan().SequenceEqual(Body(i)) : thrown is null && source.Reads >= at)
                    {
                        problems.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"cancel={cancelling} at read {at}: f{i} is partial or missing ({thrown?.GetType().Name ?? "no error"})");
                    }
                }

                if (source.Reads < at)
                {
                    break;
                }
            }
        }

        Assert.Equal(string.Empty, problems.ToString());
    }

    // A cancelled read of one entry must not make a later read on the same reader return wrong bytes without an error.
    [Theory]
    [InlineData("zip")]
    [InlineData("7z")]
    [InlineData("iso")]
    [InlineData("tar")]
    public void ACancelledEntryReadNeverLeadsToWrongContent(string format)
    {
        byte[] bytes = Build(format);
        var problems = new StringBuilder();
        int refused = 0;
        for (int at = 1; at < 200; at += at < 30 ? 1 : 5)
        {
            using var cancel = new CancellationTokenSource();
            int armed = 0;
            int reads = 0;
            using var stream = new Counting(new MemoryStream(bytes), () =>
            {
                if (armed == 1 && ++reads == at)
                {
                    cancel.Cancel();
                }
            });
            using Archive archive = Archive.Open(stream);
            using ArchiveReader reader = archive.OpenReader();
            var entries = new List<ArchiveEntry>();
            while (reader.GetNextEntry() is { } e)
            {
                entries.Add(e);
            }

            ArchiveEntry last = entries.Single(e => e.Name == "d/f3");
            ArchiveEntry early = entries.Single(e => e.Name == "d/f2");
            armed = 1;
            try
            {
                using Stream content = reader.OpenEntryStream(last, cancel.Token);
                content.CopyTo(Stream.Null);
            }
            catch (OperationCanceledException)
            {
            }

            armed = 0;
            foreach ((ArchiveEntry entry, int i) in new[] { (early, 2), (last, 3) })
            {
                try
                {
                    using Stream content = reader.OpenEntryStream(entry);
                    var sink = new MemoryStream();
                    content.CopyTo(sink);
                    if (!sink.ToArray().AsSpan().SequenceEqual(Body(i)))
                    {
                        problems.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"cancelled at read {at}: f{i} came back wrong ({sink.Length} bytes) without an error");
                    }
                }
                catch (CompressionException)
                {
                    refused++;
                }
            }
        }

        Assert.Equal((string.Empty, 0), (problems.ToString(), refused));
    }

    private sealed class Counting(Stream inner, Action onRead) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position { get => inner.Position; set => inner.Position = value; }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            onRead();
            return inner.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            onRead();
            return inner.Read(buffer);
        }

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // Damaged and hostile input: the probe answers, never throws for what the bytes hold, and puts the position back.
    [Theory]
    [InlineData("tar")]
    [InlineData("tar.gz")]
    [InlineData("tar.xz")]
    [InlineData("zip")]
    [InlineData("7z")]
    [InlineData("cpio")]
    [InlineData("iso")]
    [InlineData("cfb")]
    public void CanOpenNeverThrowsForWhatTheDataHolds(string format)
    {
        byte[] whole = Build(format);
        var random = new Random(format.Length * 7919);
        var problems = new SortedDictionary<string, string>();
        for (int round = 0; round < 1500; round++)
        {
            byte[] data = whole[..(round % 3 == 0 ? random.Next(whole.Length + 1) : whole.Length)];
            int area = format == "iso" ? Math.Min(data.Length, 50_000) : Math.Min(data.Length, round % 2 == 0 ? 600 : int.MaxValue);
            for (int n = random.Next(1, 8); n > 0 && data.Length > 0; n--)
            {
                int at = round % 4 == 1 ? Math.Max(0, data.Length - 1 - random.Next(200)) : random.Next(Math.Max(1, area));
                data[at] = random.Next(3) switch { 0 => (byte)0xFF, 1 => (byte)0, _ => (byte)random.Next(256) };
            }

            int lead = round % 5;
            var stream = new MemoryStream([.. new byte[lead], .. data]) { Position = lead };
            var options = new ArchiveOpenOptions
            {
                Zip = new() { Recovery = round % 7 == 0 },
                CompoundFile = new() { Recovery = round % 6 == 0 },
                Format = round % 11 != 0 ? null : format switch { "zip" => ArchiveFormat.Zip, "7z" => ArchiveFormat.SevenZip, "cpio" => ArchiveFormat.Cpio, "iso" => ArchiveFormat.Iso, "cfb" => ArchiveFormat.CompoundFile, _ => ArchiveFormat.Tar },
            };
            try
            {
                Archive.CanOpen(stream, out _, options);
            }
            catch (Exception e)
            {
                problems.TryAdd(e.GetType().Name + " " + e.TargetSite?.Name, $"round {round}: {e.Message}");
            }

            if (stream.Position != lead || !stream.CanRead)
            {
                problems.TryAdd("position", $"round {round}: {stream.Position}, expected {lead}");
            }
        }

        Assert.Equal(string.Empty, string.Join('\n', problems.Select(p => p.Key + ": " + p.Value)));
    }
}
