using System.Text;
using RecursiveAI.OneArchive.Tar;
using RecursiveAI.OneCompress;
using RecursiveAI.OneCompress.Zstd;

namespace RecursiveAI.OneArchive.Tests;

public class ArchiveTests
{
    private static void MakeTree(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "src/sub"));
        Directory.CreateDirectory(Path.Combine(root, "empty"));
        File.WriteAllText(Path.Combine(root, "src/a.txt"), "alpha\n");
        File.WriteAllBytes(Path.Combine(root, "src/sub/b.bin"), Enumerable.Range(0, 70_000).Select(i => (byte)(i * 7)).ToArray());
        File.WriteAllText(Path.Combine(root, "z.txt"), string.Empty);
        File.SetLastWriteTimeUtc(Path.Combine(root, "src/a.txt"), new DateTime(2023, 3, 4, 5, 6, 7, DateTimeKind.Utc));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Path.Combine(root, "src/sub/b.bin"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead);
            File.CreateSymbolicLink(Path.Combine(root, "src/link"), "a.txt");
        }
    }

    internal static string Describe(string root)
    {
        var sb = new StringBuilder();
        foreach (string path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal))
        {
            string rel = Path.GetRelativePath(root, path);
            var info = new FileInfo(path);
            if (info.LinkTarget is { } target)
            {
                sb.Append(rel).Append(" -> ").Append(target).Append('\n');
            }
            else if (Directory.Exists(path))
            {
                sb.Append(rel).Append("/ ").Append(OperatingSystem.IsWindows() ? string.Empty : ((int)File.GetUnixFileMode(path)).ToString("x", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
            }
            else
            {
                sb.Append(rel).Append(' ').Append(info.Length).Append(' ')
                    .Append(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)))[..16]).Append(' ')
                    .Append(new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds()).Append(' ')
                    .Append(OperatingSystem.IsWindows() ? string.Empty : ((int)File.GetUnixFileMode(path)).ToString("x", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
            }
        }

        return sb.ToString();
    }

    [Theory]
    [InlineData("a.tar", ArchiveCompression.None)]
    [InlineData("a.tar.zst", ArchiveCompression.Zstd)]
    [InlineData("a.tar.lz4", ArchiveCompression.Lz4)]
    [InlineData("a.tzst", ArchiveCompression.Zstd)]
    public void CreateExtractRoundTrip(string fileName, ArchiveCompression compression)
    {
        using var t = new TempDir();
        string src = t.Combine("tree");
        MakeTree(src);
        string archive = t.Combine(fileName);
        Archive.Create(archive).Add(src, "").Save();

        using (var opened = Archive.Open(archive))
        {
            Assert.Equal(ArchiveFormat.Tar, opened.Format);
            Assert.Equal(compression, opened.Compression);
            Assert.True(opened.IsRandomAccess);
            var names = opened.Entries.Select(e => e.Name).ToList();
            Assert.Contains("src/a.txt", names);
            Assert.Contains("empty", names);
            ArchiveEntry file = opened.Find("src/sub/b.bin")!;
            Assert.Equal(70_000, file.Size);
            using Stream s = opened.OpenEntry(file);
            var ms = new MemoryStream();
            s.CopyTo(ms);
            Assert.Equal(File.ReadAllBytes(Path.Combine(src, "src/sub/b.bin")), ms.ToArray());
            Assert.Equal(compression == ArchiveCompression.None, s.CanSeek);
        }

        string dest = t.Combine("out");
        var result = Archive.Extract(archive, dest);
        Assert.True(result.EntriesExtracted >= 6);
        Assert.Equal(Describe(src), Describe(dest));
    }

    [Fact]
    public void ForwardOnlySourcesAreReadOnce()
    {
        using var t = new TempDir();
        string src = t.Combine("tree");
        MakeTree(src);
        var bytes = new MemoryStream();
        Archive.Create(bytes, new ArchiveCreateOptions { Compression = ArchiveCompression.Zstd, LeaveOpen = true }).Add(src, "").Save();

        using var archive = Archive.Open(new TarTests.ForwardOnly(bytes.ToArray()), new ArchiveOpenOptions());
        Assert.False(archive.IsRandomAccess);
        Assert.Equal(ArchiveCompression.Zstd, archive.Compression);
        Assert.Throws<NotSupportedException>(() => archive.Entries);
        var r = archive.Extract(t.Combine("out"));
        Assert.True(r.EntriesExtracted > 5);
        Assert.Equal(Describe(src), Describe(t.Combine("out")));
        Assert.Throws<InvalidOperationException>(() => archive.OpenReader());
    }

    [Fact]
    public void ReadsEntriesSequentially()
    {
        var ms = new MemoryStream();
        Archive.Create(ms, new ArchiveCreateOptions { LeaveOpen = true })
            .Add(new ArchiveEntry { Name = "x.txt", Size = 3 }, "xyz"u8.ToArray())
            .Add(new ArchiveEntry { Name = "d", Kind = ArchiveEntryKind.Directory })
            .Save();
        ms.Position = 0;
        using var archive = Archive.Open(ms);
        using ArchiveReader reader = archive.OpenReader();
        var e = reader.GetNextEntry()!;
        Assert.Equal("x.txt", e.Name);
        using var sr = new StreamReader(reader.OpenEntryStream());
        Assert.Equal("xyz", sr.ReadToEnd());
        Assert.Equal("d", reader.GetNextEntry()!.Name);
        Assert.Null(reader.GetNextEntry());
    }

    [Fact]
    public void NormalizeMakesTheSameBytesFromDifferentTrees()
    {
        using var t = new TempDir();
        string one = t.Combine("one");
        string two = t.Combine("two");
        foreach (string dir in new[] { one, two })
        {
            Directory.CreateDirectory(Path.Combine(dir, "d"));
        }

        File.WriteAllText(Path.Combine(one, "d/b"), "B");
        File.WriteAllText(Path.Combine(one, "a"), "A");
        File.WriteAllText(Path.Combine(two, "a"), "A");
        File.WriteAllText(Path.Combine(two, "d/b"), "B");
        File.SetLastWriteTimeUtc(Path.Combine(two, "a"), new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var options = new ArchiveCreateOptions { Normalize = true };
        string a = t.Combine("a.tar");
        string b = t.Combine("b.tar");
        Archive.Create(a, options).Add(one, "").Save();
        Archive.Create(b, options).Add(two, "").Save();
        Assert.Equal(File.ReadAllBytes(a), File.ReadAllBytes(b));
        using var archive = Archive.Open(a);
        Assert.Equal(["a", "d", "d/b"], archive.Entries.Select(e => e.Name).ToArray());
        Assert.All(archive.Entries, e => Assert.Equal(DateTimeOffset.UnixEpoch, e.ModifiedTime));
    }

    [Fact]
    public void CompressedArchivesMatchTheirTarBytes()
    {
        var plain = new MemoryStream();
        var zst = new MemoryStream();
        byte[] payload = new byte[50_000];
        new Random(3).NextBytes(payload.AsSpan(0, 1000));
        var entry = new ArchiveEntry { Name = "p", Size = payload.Length, ModifiedTime = DateTimeOffset.UnixEpoch };
        Archive.Create(plain, new ArchiveCreateOptions { LeaveOpen = true }).Add(entry, payload).Save();
        Archive.Create(zst, new ArchiveCreateOptions { Compression = ArchiveCompression.Zstd, LeaveOpen = true }).Add(entry, payload).Save();
        Assert.Equal(plain.ToArray(), Zstd.Decompress(zst.ToArray()));
    }

    [Fact]
    public void ReferenceToolsCompressionLayerIsDetectedByMagicNotName()
    {
        byte[] tar = new RawTar().Entry("a", data: "1"u8.ToArray()).End();
        byte[] zst = Zstd.Compress(tar);
        using var archive = Archive.Open(new MemoryStream(zst), new ArchiveOpenOptions { FileName = "misnamed.tar.gz" });
        Assert.Equal(ArchiveCompression.Zstd, archive.Compression);
        Assert.Single(archive.Entries);
    }

    [Fact]
    public void UnknownAndUnsupportedInputs()
    {
        // Not an archive at all.
        var ex = Assert.Throws<CompressionFormatException>(() => Archive.Open(new MemoryStream(Encoding.ASCII.GetBytes("hello world"))));
        Assert.Equal("archive", ex.Format);

        // An empty tar has no magic: the name decides.
        using (var empty = Archive.Open(new MemoryStream(new byte[1024]), new ArchiveOpenOptions { FileName = "x.tar" }))
        {
            Assert.Empty(empty.Entries);
        }

        // gzip is read; a truncated stream is a typed format error, and a truncated xz stream is the same.
        byte[] gzip = [0x1F, 0x8B, 8, 0, 0, 0, 0, 0, 0, 3, 0, 0];
        Assert.True(Assert.Throws<CompressionFormatException>(() => Archive.Open(new MemoryStream(gzip))).IsTruncated);
        byte[] xz = [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00, 0, 4];
        var truncated = Assert.Throws<CompressionFormatException>(() => Archive.Open(new MemoryStream(xz)));
        Assert.Contains("xz", truncated.Message, StringComparison.Ordinal);
        // Every defined compression layer can be written; a value outside the enum cannot.
        Assert.Throws<ArchiveUnsupportedException>(() => Archive.Create(new MemoryStream(), new ArchiveCreateOptions { Compression = (ArchiveCompression)99 }));
        Assert.Throws<ArgumentException>(() => Archive.Create("/nonexistent/x.unknown"));
    }

    [Fact]
    public void DetectionByMagicAndName()
    {
        byte[] ustar = new RawTar().Entry("a").End();
        Assert.Equal(ArchiveFormat.Tar, ArchiveDetector.DetectFormat(ustar));
        // A version 7 header has no magic; a valid checksum is the evidence.
        byte[] v7 = RawTar.Header("old", '0', 0, seal: false);
        Array.Clear(v7, 257, 8);
        RawTar.Seal(v7);
        Assert.Equal(ArchiveFormat.Tar, ArchiveDetector.DetectFormat(v7));
        Assert.Equal(ArchiveFormat.Unknown, ArchiveDetector.DetectFormat(new byte[512]));
        Assert.Equal(ArchiveFormat.Unknown, ArchiveDetector.DetectFormat(Encoding.ASCII.GetBytes(new string('x', 600))));
        Assert.Equal(ArchiveCompression.Zstd, ArchiveDetector.DetectCompression([0x28, 0xB5, 0x2F, 0xFD, 0]));
        Assert.Equal(ArchiveCompression.Lz4, ArchiveDetector.DetectCompression([0x04, 0x22, 0x4D, 0x18]));
        Assert.Equal(ArchiveCompression.Xz, ArchiveDetector.DetectCompression([0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00]));
        Assert.Equal((ArchiveFormat.Tar, ArchiveCompression.Zstd), ArchiveDetector.FromFileName("/x/Y.TAR.ZST"));
        Assert.Equal((ArchiveFormat.Tar, ArchiveCompression.Gzip), ArchiveDetector.FromFileName("a.tgz"));
        Assert.Equal((ArchiveFormat.Unknown, ArchiveCompression.Zstd), ArchiveDetector.FromFileName("a.zst"));
        Assert.Equal((ArchiveFormat.Unknown, ArchiveCompression.None), ArchiveDetector.FromFileName("a.txt"));
    }

    [Fact]
    public void ExpansionRatioStopsCompressedBombs()
    {
        var ms = new MemoryStream();
        Archive.Create(ms, new ArchiveCreateOptions { Compression = ArchiveCompression.Zstd, LeaveOpen = true })
            .Add(new ArchiveEntry { Name = "zeros", Size = 64 << 20 }, new byte[64 << 20])
            .Save();
        Assert.True(ms.Length < 64 << 10);
        using var t = new TempDir();
        var ex = Assert.Throws<CompressionLimitException>(() => Archive.Extract(new MemoryStream(ms.ToArray()), t.Combine("out")));
        Assert.Equal("MaxExpansionRatio", ex.LimitName);

        // Raising the ratio lets the same archive through.
        var ok = Archive.Extract(new MemoryStream(ms.ToArray()), t.Combine("out2"), new ArchiveExtractOptions { Limits = new ArchiveLimits { MaxExpansionRatio = 0 } });
        Assert.Equal(64 << 20, ok.BytesWritten);
    }

    [Fact]
    public void TruncatedCompressedArchiveIsAnError()
    {
        var ms = new MemoryStream();
        byte[] data = new byte[300_000];
        new Random(4).NextBytes(data);
        Archive.Create(ms, new ArchiveCreateOptions { Compression = ArchiveCompression.Zstd, LeaveOpen = true })
            .Add(new ArchiveEntry { Name = "r", Size = data.Length }, data).Save();
        byte[] full = ms.ToArray();
        using var t = new TempDir();
        foreach (int cut in new[] { 10, 100, full.Length / 2, full.Length - 20, full.Length - 1 })
        {
            Assert.ThrowsAny<CompressionException>(() => Archive.Extract(new MemoryStream(full[..cut]), t.Combine("o" + cut)));
        }
    }

    [Fact]
    public async Task ExtractAsyncAndCancellation()
    {
        using var t = new TempDir();
        string src = t.Combine("tree");
        MakeTree(src);
        string archive = t.Combine("a.tar.zst");
        await Task.Run(() => Archive.Create(archive).Add(src, "").Save());
        var result = await Archive.ExtractAsync(archive, t.Combine("out"));
        Assert.True(result.EntriesExtracted > 5);
        Assert.Equal(Describe(src), Describe(t.Combine("out")));

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await Archive.ExtractAsync(archive, t.Combine("out2"), cancellationToken: cts.Token));
    }

    [Fact]
    public void SparseFilesExtractWithHoles()
    {
        byte[] h = RawTar.Header("sparse.bin", 'S', 15, gnu: true, seal: false);
        RawTar.Octal(h, 386, 12, 100);
        RawTar.Octal(h, 398, 12, 10);
        RawTar.Octal(h, 410, 12, 500);
        RawTar.Octal(h, 422, 12, 5);
        RawTar.Octal(h, 483, 12, 1_000_000);
        RawTar.Seal(h);
        byte[] tar = new RawTar().Raw(h).Data(Encoding.ASCII.GetBytes("ABCDEFGHIJxyz12")).End();
        using var t = new TempDir();
        var result = Archive.Extract(new MemoryStream(tar), t.Combine("out"));
        Assert.Equal(1, result.EntriesExtracted);
        byte[] file = File.ReadAllBytes(t.Combine("out/sparse.bin"));
        Assert.Equal(1_000_000, file.Length);
        Assert.Equal("ABCDEFGHIJ", Encoding.ASCII.GetString(file, 100, 10));
        Assert.Equal("xyz12", Encoding.ASCII.GetString(file, 500, 5));
    }

    [Fact]
    public void BuilderRefusesMissingFilesAndSecondSave()
    {
        using var t = new TempDir();
        var b = Archive.Create(t.Combine("a.tar"));
        Assert.Throws<FileNotFoundException>(() => b.Add(t.Combine("nothing")));
        b.Save();
        Assert.Throws<ObjectDisposedException>(() => b.Save());
        Assert.True(new FileInfo(t.Combine("a.tar")).Length == 10240);
    }

    [Fact]
    public void ZstdSkippableAndConcatenatedFramesAreTolerated()
    {
        byte[] tar = new RawTar().Entry("a", data: "1"u8.ToArray()).End();
        byte[] a = Zstd.Compress(tar.AsSpan(0, 512));
        byte[] b = Zstd.Compress(tar.AsSpan(512));
        using var archive = Archive.Open(new MemoryStream([.. a, .. b]));
        Assert.Equal("a", archive.Entries.Single().Name);
        Assert.IsType<TarEntry>(archive.Entries[0]);
    }

    // ---- what extraction and creation leave alone ----

    private static UnixFileMode Mode(string path) => OperatingSystem.IsWindows() ? default : File.GetUnixFileMode(path);

    [Theory]
    [InlineData(ExistingFilePolicy.Fail)]
    [InlineData(ExistingFilePolicy.Skip)]
    [InlineData(ExistingFilePolicy.Overwrite)]
    public void ADirectoryAlreadyThereKeepsItsModeAndTimeUnlessOverwriting(ExistingFilePolicy existing)
    {
        using var t = new TempDir();
        string dir = t.Combine("out/d");
        Directory.CreateDirectory(dir);
        var mine = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        Directory.SetLastWriteTimeUtc(dir, mine);
        UnixFileMode mode = Mode(dir);

        // The entry for the directory the run makes comes after its content, and after the run made it for that content.
        byte[] tar = new RawTar().Entry("d/", '5', mode: 0x1C0).Entry("new/sub/f").Entry("new/", '5', mode: 0x1C0).Entry("new/sub/", '5', mode: 0x1C0).End();
        Archive.Extract(new MemoryStream(tar), t.Combine("out"), new() { Existing = existing });

        var stored = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000).UtcDateTime;
        Assert.Equal(existing == ExistingFilePolicy.Overwrite ? stored : mine, Directory.GetLastWriteTimeUtc(dir));
        Assert.Equal(stored, Directory.GetLastWriteTimeUtc(t.Combine("out/new")));
        Assert.Equal(stored, Directory.GetLastWriteTimeUtc(t.Combine("out/new/sub")));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(existing == ExistingFilePolicy.Overwrite ? (UnixFileMode)0x1C0 : mode, Mode(dir));
            Assert.Equal((UnixFileMode)0x1C0, Mode(t.Combine("out/new")));
            Assert.Equal((UnixFileMode)0x1C0, Mode(t.Combine("out/new/sub")));
        }
    }

    [Fact]
    public void DirectoriesMadeBeforeAFailureStillGetTheirModes()
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows(), "modes");
        using var t = new TempDir();
        byte[] tar = new RawTar().Entry("d/", '5', mode: 0x1C0).Entry("d/f").Entry("../bad").End();
        Assert.Throws<ArchiveSafetyException>(() => Archive.Extract(new MemoryStream(tar), t.Combine("out")));
        Assert.Equal((UnixFileMode)0x1C0, Mode(t.Combine("out/d")));
    }

    [Fact]
    public void SkipLeavesWhatIsInTheWayOfAnEntryOfAnotherKind()
    {
        using var t = new TempDir();
        Directory.CreateDirectory(t.Combine("out/dir"));
        File.WriteAllText(t.Combine("out/file"), "mine");
        byte[] tar = new RawTar().Entry("file/", '5').Entry("dir").Entry("after").End();
        ArchiveExtractResult result = Archive.Extract(new MemoryStream(tar), t.Combine("out"), new() { Existing = ExistingFilePolicy.Skip });
        Assert.Equal(2, result.EntriesSkipped);
        Assert.Equal("mine", File.ReadAllText(t.Combine("out/file")));
        Assert.True(Directory.Exists(t.Combine("out/dir")));
        Assert.True(File.Exists(t.Combine("out/after")));
    }

    // Cancels once the reader has taken more than the given number of bytes.
    private sealed class CancelAt(byte[] data, int at, CancellationTokenSource source) : MemoryStream(data, writable: false)
    {
        public override int Read(byte[] buffer, int offset, int count) => Seen(base.Read(buffer, offset, count));

        public override int Read(Span<byte> buffer)
        {
            byte[] copy = new byte[buffer.Length];
            int n = Read(copy, 0, copy.Length);
            copy.AsSpan(0, n).CopyTo(buffer);
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            return Read(buffer.Span);
        }

        private int Seen(int n)
        {
            if (Position > at)
            {
                source.Cancel();
            }

            return n;
        }
    }

    [Theory]
    [InlineData(false, 100_000)]
    [InlineData(true, 100_000)]
    [InlineData(false, 300_000)]
    [InlineData(true, 300_000)]
    public async Task AFileCancelledMidwayIsRemoved(bool async, int at)
    {
        using var t = new TempDir();
        byte[] tar = new RawTar().Entry("big", data: new byte[300_100]).End();
        using var cancel = new CancellationTokenSource();
        var source = new CancelAt(tar, at, cancel);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            if (async)
            {
                await Archive.ExtractAsync(source, t.Combine("out"), null, cancel.Token);
            }
            else
            {
                Archive.Extract(source, t.Combine("out"), null, cancel.Token);
            }
        });
        Assert.False(File.Exists(t.Combine("out/big")));
    }

    [Fact]
    public void FollowedLinksAreAddedWithWhatTheyLeadTo()
    {
        TestLinks.Require();
        using var t = new TempDir();
        Directory.CreateDirectory(t.Combine("src/real"));
        File.WriteAllText(t.Combine("src/real/a"), "content of a");
        File.SetLastWriteTimeUtc(t.Combine("src/real/a"), new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc));
        File.CreateSymbolicLink(t.Combine("src/file-link"), Path.Combine("real", "a"));
        Directory.CreateSymbolicLink(t.Combine("src/dir-link"), "real");

        Archive.Create(t.Combine("a.tar"), new ArchiveCreateOptions { FollowSymlinks = true }).Add(t.Combine("src")).Save();
        using (var archive = Archive.Open(t.Combine("a.tar")))
        {
            ArchiveEntry link = archive.Find("src/file-link")!;
            Assert.Equal(ArchiveEntryKind.File, link.Kind);
            Assert.Equal(12, link.Size);
            Assert.Equal(new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc), link.ModifiedTime!.Value.UtcDateTime);
            Assert.Equal(12, archive.Find("src/dir-link/a")!.Size);
        }

        File.CreateSymbolicLink(t.Combine("src/dangling"), "nothing");
        Assert.Throws<FileNotFoundException>(() => Archive.Create(t.Combine("b.tar"), new ArchiveCreateOptions { FollowSymlinks = true }).Add(t.Combine("src")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFifoIsRefusedWithoutBeingOpened(bool throughALink)
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows(), "FIFOs");
        using var t = new TempDir();
        Directory.CreateDirectory(t.Combine("src"));
        File.WriteAllText(t.Combine("src/empty"), string.Empty);
        Tools.Run("mkfifo", [t.Combine(throughALink ? "fifo" : "src/fifo")]);
        if (throughALink)
        {
            File.CreateSymbolicLink(t.Combine("src/fifo"), t.Combine("fifo"));
        }

        // Opening a FIFO blocks for ever: the deadline only keeps a regression from stalling the run.
        Task add = Task.Run(() => Archive.Create(t.Combine("a.tar"), new ArchiveCreateOptions { FollowSymlinks = true }).Add(t.Combine("src")).Save());
        await Assert.ThrowsAsync<ArchiveUnsupportedException>(() => add.WaitAsync(TimeSpan.FromMinutes(2), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ASocketIsRefusedWhenItIsAdded()
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows(), "sockets in the file system");

        // A socket's path has a small limit, so it gets a short one.
        string dir = Directory.CreateTempSubdirectory("s").FullName;
        try
        {
            using var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
            string path = Path.Combine(dir, "s");
            Assert.SkipUnless(path.Length < 100, "the temporary directory's path is too long for a socket");
            socket.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(path));
            Assert.Throws<IOException>(() => Archive.Create(new MemoryStream()).Add(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ACharacterDeviceNamedItselfIsStillAnEmptyFile()
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows(), "device nodes");
        var output = new MemoryStream();
        Archive.Create(output, new ArchiveCreateOptions { LeaveOpen = true }).Add("/dev/null", "nothing").Save();
        output.Position = 0;
        using var archive = Archive.Open(output);
        Assert.Equal(0, archive.Entries.Single().Size);
    }

    [Fact]
    public void ALinkWithSlashesInItsTargetCanBeOpened()
    {
        TestLinks.Require();
        using var t = new TempDir();
        byte[] tar = new RawTar().Entry("a/b/f", data: "body"u8.ToArray()).Entry("link", '2', link: "a/b/f").End();
        Archive.Extract(new MemoryStream(tar), t.Combine("out"));
        Assert.Equal("body", File.ReadAllText(t.Combine("out/link")));
    }

    // ---- probing ----

    [Theory]
    [InlineData("x.zip", ArchiveFormat.Zip)]
    [InlineData("x.7z", ArchiveFormat.SevenZip)]
    [InlineData("x.tar", ArchiveFormat.Tar)]
    [InlineData("x.tar.zst", ArchiveFormat.Tar)]
    [InlineData("x.zst", ArchiveFormat.SingleStream)]
    [InlineData("x.cpio", ArchiveFormat.Cpio)]
    [InlineData("x.a", ArchiveFormat.Ar)]
    [InlineData("x.iso", ArchiveFormat.Iso)]
    [InlineData("x.cfb", ArchiveFormat.CompoundFile)]
    public void CanOpenFindsTheFormatByContentAndRestoresThePosition(string name, ArchiveFormat expected)
    {
        using var t = new TempDir();
        File.WriteAllText(t.Combine("f"), "content");
        Archive.Create(t.Combine(name)).Add(t.Combine("f")).Save();
        var stream = new MemoryStream([.. new byte[7], .. File.ReadAllBytes(t.Combine(name))]) { Position = 7 };
        Assert.True(Archive.CanOpen(stream, out ArchiveFormat format));
        Assert.Equal(expected, format);
        Assert.Equal(7, stream.Position);
        Assert.True(stream.CanRead);
        Assert.True(Archive.CanOpen(t.Combine(name), out _));
    }

    [Fact]
    public void CanOpenIsFalseForGarbageAndDamageWithoutThrowing()
    {
        var noise = new byte[100_000];
        new Random(1).NextBytes(noise);
        byte[][] inputs =
        [
            [],
            noise,
            [.. "PK\u0003\u0004"u8, .. noise],
            [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, .. noise],
            [0x28, 0xB5, 0x2F, 0xFD, .. noise],
            [0x1F, 0x8B, .. noise],
            [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, .. noise],
        ];
        var recover = new ArchiveOpenOptions { Zip = new RecursiveAI.OneArchive.Zip.ZipReaderOptions { Recovery = true }, CompoundFile = new RecursiveAI.OneArchive.Cfb.CompoundFileReaderOptions { Recovery = true } };
        var forced = new ArchiveOpenOptions { Format = ArchiveFormat.Zip, Zip = new RecursiveAI.OneArchive.Zip.ZipReaderOptions { Recovery = true } };
        foreach (byte[] input in inputs)
        {
            foreach (ArchiveOpenOptions? options in new[] { null, recover, forced })
            {
                var stream = new MemoryStream(input);
                Assert.False(Archive.CanOpen(stream, out ArchiveFormat format, options));
                Assert.Equal(ArchiveFormat.Unknown, format);
                Assert.Equal(0, stream.Position);
            }
        }
    }

    [Fact]
    public void CanOpenWithRecoveryAcceptsAZipThatStillHasAnEntry()
    {
        var output = new MemoryStream();
        Archive.Create(output, new ArchiveCreateOptions { Format = ArchiveFormat.Zip, LeaveOpen = true }).Add(new ArchiveEntry { Name = "a", Size = 3 }, "abc"u8.ToArray()).Save();
        byte[] cut = output.ToArray()[..^30];
        Assert.True(Archive.CanOpen(new MemoryStream(cut), out ArchiveFormat format, new ArchiveOpenOptions { Zip = new RecursiveAI.OneArchive.Zip.ZipReaderOptions { Recovery = true } }));
        Assert.Equal(ArchiveFormat.Zip, format);
    }

    // ---- cancellation of synchronous reads ----

    // Cancels once the source has been read past a point, and counts what is read.
    private sealed class Watched(byte[] data, CancellationTokenSource source) : MemoryStream(data, writable: false)
    {
        public long CancelAfter { get; set; } = long.MaxValue;

        public long Furthest { get; private set; }

        public bool Seekable { get; init; }

        public override bool CanSeek => Seekable;

        public override int Read(byte[] buffer, int offset, int count) => Seen(base.Read(buffer, offset, count));

        public override int Read(Span<byte> buffer)
        {
            byte[] copy = new byte[buffer.Length];
            int n = Read(copy, 0, copy.Length);
            copy.AsSpan(0, n).CopyTo(buffer);
            return n;
        }

        private int Seen(int n)
        {
            Furthest = Math.Max(Furthest, Position);
            if (Position > CancelAfter)
            {
                source.Cancel();
            }

            return n;
        }
    }

    [Theory]
    [InlineData("x.tar")]
    [InlineData("x.tar.lz4")]
    [InlineData("x.zip")]
    public void ASynchronousSkipStopsAtTheToken(string name)
    {
        using var t = new TempDir();
        var big = new byte[4 << 20];
        new Random(2).NextBytes(big);
        File.WriteAllBytes(t.Combine("big"), big);
        Archive.Create(t.Combine(name)).Add(t.Combine("big")).Add(t.Combine("big"), "again").Save();
        byte[] data = File.ReadAllBytes(t.Combine(name));

        using var cancel = new CancellationTokenSource();
        var source = new Watched(data, cancel);
        using var archive = Archive.Open(source);
        using ArchiveReader reader = archive.OpenReader();
        Assert.NotNull(reader.GetNextEntry(cancel.Token));
        source.CancelAfter = 1 << 20;
        Assert.ThrowsAny<OperationCanceledException>(() => reader.GetNextEntry(cancel.Token));
        Assert.InRange(source.Furthest, 1, 2 << 20);
    }

    [Theory]
    [InlineData("x.7z")]
    [InlineData("x.tar")]
    public void AnEntryStreamStopsAtItsToken(string name)
    {
        using var t = new TempDir();
        var big = new byte[1 << 20];
        new Random(3).NextBytes(big);
        File.WriteAllBytes(t.Combine("big"), big);
        Archive.Create(t.Combine(name)).Add(t.Combine("big")).Add(t.Combine("big"), "again").Save();

        using var archive = Archive.Open(t.Combine(name));
        using ArchiveReader reader = archive.OpenReader();
        reader.GetNextEntry();
        reader.GetNextEntry();
        using var cancel = new CancellationTokenSource();
        using (Stream content = reader.OpenEntryStream(cancel.Token))
        {
            Assert.True(content.Read(new byte[100]) > 0);
            cancel.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => _ = content.Read(new byte[100]));
        }

        Assert.ThrowsAny<OperationCanceledException>(() => reader.OpenEntryStream(cancel.Token));
    }

    // The token given when the entry is opened also stops the decoding that an asynchronous read has to do first.
    [Fact]
    public async Task AnAsynchronousReadStopsAtTheOpenTokenWhileTheFolderIsDecoded()
    {
        using var t = new TempDir();
        var big = new byte[4 << 20];
        new Random(4).NextBytes(big);
        File.WriteAllBytes(t.Combine("big"), big);
        Archive.Create(t.Combine("x.7z")).Add(t.Combine("big")).Add(t.Combine("big"), "again").Save();

        using var cancel = new CancellationTokenSource();
        var source = new Watched(File.ReadAllBytes(t.Combine("x.7z")), cancel) { Seekable = true };
        using var archive = Archive.Open(source);
        using ArchiveReader reader = archive.OpenReader();
        reader.GetNextEntry();
        reader.GetNextEntry();
        using Stream content = reader.OpenEntryStream(cancel.Token);
        source.CancelAfter = 1 << 20;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => _ = await content.ReadAsync(new byte[100], TestContext.Current.CancellationToken));
    }

    // The check for special files must not refuse an ordinary empty file for its time.
    [Theory]
    [InlineData(1960)]
    [InlineData(2300)]
    public void AnEmptyFileWithAFarTimeIsAdded(int year)
    {
        using var t = new TempDir();
        File.WriteAllBytes(t.Combine("empty"), []);
        var time = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(t.Combine("empty"), time);
        time = File.GetLastWriteTimeUtc(t.Combine("empty")); // Some file systems cannot hold such a time and store the nearest they can.
        Archive.Create(t.Combine("a.tar")).Add(t.Combine("empty")).Save();
        using var archive = Archive.Open(t.Combine("a.tar"));
        Assert.Equal(time, archive.Find("empty")!.ModifiedTime!.Value.UtcDateTime);
    }

    [Theory]
    [InlineData("itself")]
    [InlineData("twice itself")]
    [InlineData("its parent")]
    [InlineData("each other")]
    public void ALinkCycleEndsAtOnce(string shape)
    {
        TestLinks.Require();
        using var t = new TempDir();
        Directory.CreateDirectory(t.Combine("src/a"));
        Directory.CreateDirectory(t.Combine("src/b"));
        (string Link, string Target)[] links = shape switch
        {
            "itself" => [("src/a/l", ".")],
            "twice itself" => [("src/a/l", "."), ("src/a/m", ".")],
            "its parent" => [("src/a/l", "..")],
            _ => [("src/a/l", Path.Combine("..", "b")), ("src/b/m", Path.Combine("..", "a"))],
        };
        foreach ((string link, string target) in links)
        {
            Directory.CreateSymbolicLink(t.Combine(link), target);
        }

        var builder = Archive.Create(new MemoryStream(), new ArchiveCreateOptions { FollowSymlinks = true });
        Assert.Throws<InvalidOperationException>(() => builder.Add(t.Combine("src")));
        Assert.InRange(builder.DirectoriesListed, 1, 3);
    }

    [Fact]
    public void ADirectoryReachedByTwoLinksIsAddedUnderEach()
    {
        TestLinks.Require();
        using var t = new TempDir();
        Directory.CreateDirectory(t.Combine("elsewhere/sub"));
        File.WriteAllText(t.Combine("elsewhere/sub/f"), "body");
        Directory.CreateDirectory(t.Combine("src"));
        Directory.CreateSymbolicLink(t.Combine("src/one"), t.Combine("elsewhere"));
        Directory.CreateSymbolicLink(t.Combine("src/two"), t.Combine("elsewhere"));
        var output = new MemoryStream();
        var builder = Archive.Create(output, new ArchiveCreateOptions { FollowSymlinks = true, LeaveOpen = true });
        builder.Add(t.Combine("src")).Save();
        Assert.Equal(5, builder.DirectoriesListed);
        output.Position = 0;
        using var archive = Archive.Open(output);
        Assert.Equal(4, archive.Find("src/one/sub/f")!.Size);
        Assert.Equal(4, archive.Find("src/two/sub/f")!.Size);
    }

    // On Windows only a link of the directory kind opens as a directory; elsewhere there is one kind.
    [Fact]
    public void LinksToDirectoriesOpenAsDirectories()
    {
        TestLinks.Require();
        using var t = new TempDir();
        byte[] tar = new RawTar()
            .Entry("early", '2', link: "later/dir")
            .Entry("chain", '2', link: "early")
            .Entry("later/dir/f", data: "body"u8.ToArray())
            .Entry("late", '2', link: "later/dir")
            .Entry("file", '2', link: "later/dir/f")
            .End();
        string target = t.Combine("out");

        // The second run replaces the directory links the first one left.
        for (int run = 0; run < 2; run++)
        {
            Archive.Extract(new MemoryStream(tar), target, new() { Existing = ExistingFilePolicy.Overwrite });
            foreach (string link in new[] { "early", "chain", "late" })
            {
                string path = Path.Combine(target, link);
                Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint | FileAttributes.Directory), link);
                Assert.Equal("body", File.ReadAllText(Path.Combine(path, "f")));
                Assert.Single(Directory.GetFiles(path));
            }

            Assert.Equal("body", File.ReadAllText(Path.Combine(target, "file")));
            Assert.False(File.GetAttributes(Path.Combine(target, "file")).HasFlag(FileAttributes.Directory));
        }

        // Replacing a directory link removes the link and leaves what it led to.
        Archive.Extract(new MemoryStream(new RawTar().Entry("early", data: "now a file"u8.ToArray()).End()), target, new() { Existing = ExistingFilePolicy.Overwrite });
        Assert.Equal("now a file", File.ReadAllText(Path.Combine(target, "early")));
        Assert.Equal("body", File.ReadAllText(Path.Combine(target, "later", "dir", "f")));
    }

    [Fact]
    public void ADirectoryLinkIsMadeEvenWhenExtractionStopsEarly()
    {
        TestLinks.Require();
        using var t = new TempDir();
        byte[] tar = new RawTar().Entry("link", '2', link: "dir").Entry("dir/f").Entry("../bad").End();
        Assert.Throws<ArchiveSafetyException>(() => Archive.Extract(new MemoryStream(tar), t.Combine("out")));
        Assert.Single(Directory.GetFiles(t.Combine("out/link")));
    }

    [Theory]
    [InlineData(ArchiveFormat.Zip, ArchiveEntryKind.Directory)]
    [InlineData(ArchiveFormat.Zip, ArchiveEntryKind.Symlink)]
    [InlineData(ArchiveFormat.Tar, ArchiveEntryKind.Directory)]
    [InlineData(ArchiveFormat.Tar, ArchiveEntryKind.Symlink)]
    [InlineData(ArchiveFormat.Tar, ArchiveEntryKind.HardLink)]
    [InlineData(ArchiveFormat.Tar, ArchiveEntryKind.CharacterDevice)]
    [InlineData(ArchiveFormat.Tar, ArchiveEntryKind.BlockDevice)]
    [InlineData(ArchiveFormat.Tar, ArchiveEntryKind.Fifo)]
    [InlineData(ArchiveFormat.Cpio, ArchiveEntryKind.Directory)]
    [InlineData(ArchiveFormat.Cpio, ArchiveEntryKind.Symlink)]
    [InlineData(ArchiveFormat.Cpio, ArchiveEntryKind.CharacterDevice)]
    [InlineData(ArchiveFormat.Cpio, ArchiveEntryKind.BlockDevice)]
    [InlineData(ArchiveFormat.Cpio, ArchiveEntryKind.Fifo)]
    [InlineData(ArchiveFormat.Iso, ArchiveEntryKind.Directory)]
    [InlineData(ArchiveFormat.Iso, ArchiveEntryKind.Symlink)]
    [InlineData(ArchiveFormat.Iso, ArchiveEntryKind.HardLink)]
    [InlineData(ArchiveFormat.Iso, ArchiveEntryKind.CharacterDevice)]
    [InlineData(ArchiveFormat.Iso, ArchiveEntryKind.BlockDevice)]
    [InlineData(ArchiveFormat.Iso, ArchiveEntryKind.Fifo)]
    public void WritersRefuseContentTheyWouldDrop(ArchiveFormat format, ArchiveEntryKind kind)
    {
        var entry = new ArchiveEntry
        {
            Name = "e",
            Kind = kind,
            LinkTarget = kind is ArchiveEntryKind.Symlink or ArchiveEntryKind.HardLink ? "t" : null,
        };
        byte[] harmless = kind == ArchiveEntryKind.Symlink ? "t"u8.ToArray() : [];

        byte[] Write(bool offerContent)
        {
            var output = new MemoryStream();
            using (ArchiveWriter w = format switch
            {
                ArchiveFormat.Zip => new Zip.ZipWriter(output, leaveOpen: true),
                ArchiveFormat.Tar => new Tar.TarWriter(output, leaveOpen: true),
                ArchiveFormat.Cpio => new Cpio.CpioWriter(output, leaveOpen: true),
                _ => new Iso.IsoWriter(output, leaveOpen: true),
            })
            {
                w.WriteEntry(new ArchiveEntry { Name = "t", Size = 1 }, new byte[] { 7 });
                if (offerContent)
                {
                    Assert.Throws<ArgumentException>(() => w.WriteEntry(entry, "lost"u8.ToArray()));
                }

                w.WriteEntry(entry, offerContent ? new MemoryStream(harmless) : null);
            }

            return output.ToArray();
        }

        Assert.Equal(Write(false), Write(true));
    }

    [Fact]
    public void AZipDirectoryThatHoldsDataCanStillBeCopied()
    {
        byte[] data = "odd"u8.ToArray();
        var zip = new MemoryStream();
        using (var w = new Zip.ZipWriter(zip, leaveOpen: true))
        {
            var raw = new Zip.ZipRawEntry
            {
                RawName = "d/"u8.ToArray(),
                Method = Zip.ZipMethod.Store,
                CompressedSize = data.Length,
                UncompressedSize = data.Length,
                Crc32 = RecursiveAI.OneCompress.Checksums.Crc32.Compute(data),
            };
            w.WriteRawEntry(raw, new MemoryStream(data));
        }

        using var r = new Zip.ZipReader(new MemoryStream(zip.ToArray()));
        ArchiveEntry directory = r.GetNextEntry()!;
        Assert.Equal(ArchiveEntryKind.Directory, directory.Kind);
        using (Stream check = r.OpenEntryStream())
        {
            Assert.Equal(data[0], check.ReadByte()); // the reader does hand the data over
        }

        using var tar = new Tar.TarWriter(new MemoryStream());
        using Stream content = r.OpenEntryStream();
        tar.WriteEntry(directory, content);
    }

    [Theory]
    [InlineData(ArchiveFormat.Zip)]
    [InlineData(ArchiveFormat.Tar)]
    [InlineData(ArchiveFormat.Cpio)]
    [InlineData(ArchiveFormat.Iso)]
    [InlineData(ArchiveFormat.Ar)]
    public void WritersRefuseContentForAFileOfSizeZero(ArchiveFormat format)
    {
        var entry = new ArchiveEntry { Name = "e" };

        byte[] Write(bool offerContent)
        {
            var output = new MemoryStream();
            using (ArchiveWriter w = NewWriter(format, output))
            {
                if (offerContent)
                {
                    ArgumentException refused = Assert.Throws<ArgumentException>(() => w.WriteEntry(entry, "lost"u8.ToArray()));
                    Assert.Contains("set Size", refused.Message, StringComparison.Ordinal);
                }

                w.WriteEntry(entry, offerContent ? new MemoryStream() : null);
            }

            return output.ToArray();
        }

        Assert.Equal(Write(false), Write(true));
    }

    [Theory]
    [InlineData(ArchiveFormat.Zip)]
    [InlineData(ArchiveFormat.Tar)]
    [InlineData(ArchiveFormat.Cpio)]
    [InlineData(ArchiveFormat.Iso)]
    [InlineData(ArchiveFormat.Ar)]
    public void CopyingAZipReadForwardOnlyDoesNotEmptyItsFiles(ArchiveFormat format)
    {
        var zip = new MemoryStream();
        using (var w = new Zip.ZipWriter(zip, new Zip.ZipWriterOptions { DataDescriptors = Zip.ZipDataDescriptorMode.Always }, leaveOpen: true))
        {
            w.WriteEntry(new ArchiveEntry { Name = "f", Size = 4 }, "data"u8.ToArray());
        }

        using var r = new Zip.ZipReader(new ForwardOnly(zip.ToArray()));
        ArchiveEntry entry = r.GetNextEntry()!;
        Assert.Equal(0, entry.Size); // the size only follows the data
        using Stream content = r.OpenEntryStream();
        using ArchiveWriter copy = NewWriter(format, new MemoryStream());
        Assert.Throws<ArgumentException>(() => copy.WriteEntry(entry, content));
    }

    // Files under /proc report a length of 0 whatever they hold.
    [Theory]
    [InlineData("a.zip")]
    [InlineData("a.tar")]
    [InlineData("a.cpio")]
    [InlineData("a.iso")]
    [InlineData("a.a")]
    [InlineData("a.7z")]
    [InlineData("a.cfb")]
    [InlineData("a.tar.gz")]
    public void CreatingFromAFileThatReportsNoLengthStoresAnEmptyEntry(string archive)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Needs /proc.");
        using var dir = new TempDir();
        string path = Path.Combine(dir.Root, archive);
        Archive.Create(path).Add("/proc/version", "version").Save(TestContext.Current.CancellationToken);

        using Archive opened = Archive.Open(path);
        using ArchiveReader r = opened.OpenReader();
        ArchiveEntry entry = r.GetNextEntry()!;
        Assert.Equal(("version", 0L), (entry.Name, entry.Size));
    }

    [Fact]
    public void CreatingASingleCompressedFileFromAFileThatReportsNoLengthNamesIt()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Needs /proc.");
        using var dir = new TempDir();
        ArchiveBuilder builder = Archive.Create(Path.Combine(dir.Root, "version.gz")).Add("/proc/version");

        ArgumentException refused = Assert.Throws<ArgumentException>(() => builder.Save(TestContext.Current.CancellationToken));
        Assert.Contains("/proc/version", refused.Message, StringComparison.Ordinal);
    }

    private static ArchiveWriter NewWriter(ArchiveFormat format, Stream output) => format switch
    {
        ArchiveFormat.Zip => new Zip.ZipWriter(output, leaveOpen: true),
        ArchiveFormat.Tar => new Tar.TarWriter(output, leaveOpen: true),
        ArchiveFormat.Cpio => new Cpio.CpioWriter(output, leaveOpen: true),
        ArchiveFormat.Ar => new Ar.ArWriter(output, leaveOpen: true),
        _ => new Iso.IsoWriter(output, leaveOpen: true),
    };

    private sealed class ForwardOnly(byte[] data) : MemoryStream(data, false)
    {
        public override bool CanSeek => false;
    }
}
