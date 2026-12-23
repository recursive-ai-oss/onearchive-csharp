using RecursiveAI.OneArchive.SevenZip;
using RecursiveAI.OneArchive.Tar;
using RecursiveAI.OneCompress.Lzma;
using RecursiveAI.OneCompress.Xz;

namespace RecursiveAI.OneArchive.Tests.SevenZip;

/// <summary>7z folders and the xz layer compressed as jobs on several threads.</summary>
public class SevenZipThreadsTests
{
    private const int Job = 1 << 16;

    // Many small files and one of several jobs, so a solid folder has jobs that span files and jobs inside one file.
    private static Dictionary<string, byte[]> Files()
    {
        var files = new Dictionary<string, byte[]>(SevenZipWriterTests.Content());
        for (int i = 0; i < 200; i++)
        {
            files[$"many/f{i:000}.txt"] = SevenZipFixtures.Repeat($"file {i} line\n", 40 + i);
        }

        files["large.bin"] = [.. SevenZipFixtures.Repeat("the quick brown fox\n", 15000), .. SevenZipFixtures.Lcg(11, 3 * Job)];
        files["one-job.bin"] = SevenZipFixtures.Lcg(12, Job);
        files["one-more.bin"] = SevenZipFixtures.Lcg(13, Job + 1);
        return files;
    }

    private static SevenZipWriterOptions Options(int workers, string shape) => shape switch
    {
        "solid" => new() { Level = 1, JobSize = Job, Workers = workers },
        "non-solid" => new() { Level = 1, JobSize = Job, Workers = workers, Solid = false },
        "delta-aes" => new()
        {
            Level = 1, JobSize = Job, Workers = workers, Filter = SevenZipFilter.Delta, Password = "secret", KeyDerivationPower = 4,
            RandomBytes = b => b.Fill(7),
        },
        "short-dictionary" => new()
        {
            // The dictionary, not the job, limits the overlap here.
            Level = 1, JobSize = Job, Workers = workers, Lzma = new LzmaOptions { Preset = 3, DictionarySize = 1 << 12 },
        },
        "auto" => new() { Level = 1, JobSize = SevenZipWriterOptions.AutoJobSize, Workers = workers },
        _ => new() { Level = 1, Method = SevenZipMethod.Zstd, JobSize = 1 << 17, Workers = workers },
    };

    private static void AssertReads(byte[] archive, Dictionary<string, byte[]> files, ArchivePassword password = default)
    {
        using var opened = Archive.Open(new MemoryStream(archive), new ArchiveOpenOptions { Password = password });
        using ArchiveReader reader = opened.OpenReader();
        var seen = 0;
        while (reader.GetNextEntry() is { } entry)
        {
            if (files.TryGetValue(entry.Name, out byte[]? expected))
            {
                using Stream content = reader.OpenEntryStream();
                var data = new MemoryStream();
                content.CopyTo(data);
                Assert.Equal(expected, data.ToArray());
                seen++;
            }
        }

        Assert.Equal(files.Count, seen);
    }

    [Theory]
    [InlineData("solid")]
    [InlineData("non-solid")]
    [InlineData("delta-aes")]
    [InlineData("auto")]
    [InlineData("short-dictionary")]
    [InlineData("zstd")]
    public void BytesDoNotDependOnThreads(string shape)
    {
        Dictionary<string, byte[]> files = Files();
        byte[] expected = SevenZipWriterTests.Write(Options(1, shape), files);
        AssertReads(expected, files, shape == "delta-aes" ? "secret" : default(ArchivePassword));
        foreach (int workers in (int[])[2, 3, 8, 0])
        {
            Assert.Equal(expected, SevenZipWriterTests.Write(Options(workers, shape), files));
        }
    }

    [Theory]
    [InlineData("solid")]
    [InlineData("short-dictionary")]
    [InlineData("auto")]
    [InlineData("zstd")]
    [Trait("Category", "Interop")]
    public void SevenZipReadsTheJobs(string shape)
    {
        Assert.SkipUnless(Tools.InteropEnabled, "set ONEARCHIVE_INTEROP=1 to run interop tests");
        Assert.SkipWhen(shape == "zstd", "stock 7-Zip builds cannot read the Zstandard method");
        using var tmp = new TempDir();
        string archive = tmp.Combine("a.7z");
        Dictionary<string, byte[]> files = Files();
        if (shape == "auto")
        {
            files["several-jobs.txt"] = SevenZipFixtures.Repeat("the quick brown fox jumps\n", 400_000);
        }

        File.WriteAllBytes(archive, SevenZipWriterTests.Write(Options(4, shape), files));
        string outDir = tmp.Combine("out");
        Tools.Run(Environment.GetEnvironmentVariable("ONEARCHIVE_7Z") ?? "7zz", ["x", $"-o{outDir}", archive]);
        foreach ((string name, byte[] data) in files)
        {
            Assert.Equal(data, File.ReadAllBytes(Path.Combine(outDir, name)));
        }
    }

    [Theory]
    [InlineData(SevenZipMethod.Lzma, 5)]
    [InlineData(SevenZipMethod.Ppmd, 5)]
    [InlineData(SevenZipMethod.Deflate, 5)]
    [InlineData(SevenZipMethod.Deflate64, 5)]
    [InlineData(SevenZipMethod.Copy, 5)]
    [InlineData(SevenZipMethod.Lzma2, 0)]
    public void MethodsThatCannotUseThreadsRefuseThem(SevenZipMethod method, int level)
    {
        foreach ((int job, int workers) in ((int, int)[])[(Job, 2), (Job, 1), (0, 2), (0, 0)])
        {
            var options = new SevenZipWriterOptions { Method = method, Level = level, JobSize = job, Workers = workers };
            var output = new MemoryStream();
            ArgumentException e = Assert.Throws<ArgumentException>(() => new SevenZipWriter(output, options));
            Assert.Contains(level == 0 ? "level 0 stores" : "compresses on one thread", e.Message);
            Assert.Equal(0, output.Length);
        }
    }

    [Theory]
    [InlineData(SevenZipMethod.Lzma2)]
    [InlineData(SevenZipMethod.Zstd)]
    public void WorkersAloneTakesTheAutomaticSize(SevenZipMethod method)
    {
        // Level 1 has an automatic LZMA2 job of 4 MiB and a Zstandard job of 2 MiB.
        var files = new Dictionary<string, byte[]> { ["a"] = SevenZipFixtures.Repeat("the quick brown fox jumps\n", 200_000) };
        byte[] Write(int job, int workers) =>
            SevenZipWriterTests.Write(new SevenZipWriterOptions { Method = method, Level = 1, JobSize = job, Workers = workers }, files);
        byte[] split = Write(SevenZipWriterOptions.AutoJobSize, 1);
        Assert.NotEqual(Write(0, 1), split);
        AssertReads(split, files);
        foreach (int workers in (int[])[0, 2, 8])
        {
            Assert.Equal(split, Write(0, workers));
        }
    }

    [Fact]
    public void JobSettingsOutOfPlaceAreRefused()
    {
        Assert.Throws<ArgumentException>(() => new SevenZipWriter(new MemoryStream(), new SevenZipWriterOptions { Lzma = new LzmaOptions { JobSize = Job } }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SevenZipWriter(new MemoryStream(), new SevenZipWriterOptions { Workers = -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SevenZipWriter(new MemoryStream(), new SevenZipWriterOptions { JobSize = -2 }));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void AFailedJobLeavesTheWriterFailed(int failing)
    {
        var failure = new InvalidDataException("job failed on purpose");
        var options = new SevenZipWriterOptions
        {
            JobSize = Job, Workers = 3, Lzma = new LzmaOptions { Preset = 1, JobStarting = i => { if (i == failing) { throw failure; } } },
        };
        var writer = new SevenZipWriter(new MemoryStream(), options);
        var entry = new ArchiveEntry { Name = "a", Size = 12 * Job };
        Assert.Same(failure, Assert.Throws<InvalidDataException>(() => writer.WriteEntry(entry, SevenZipFixtures.Lcg(1, 12 * Job))));
        Assert.Throws<InvalidOperationException>(() => writer.Finish());
        writer.Dispose();
    }

    [Fact]
    public void AFailedJobAtTheEndSurfacesFromFinish()
    {
        var failure = new InvalidDataException("job failed on purpose");
        var options = new SevenZipWriterOptions
        {
            JobSize = Job, Workers = 3, Filter = SevenZipFilter.Delta, Lzma = new LzmaOptions { Preset = 1, JobStarting = _ => throw failure },
        };
        var writer = new SevenZipWriter(new MemoryStream(), options);
        writer.WriteEntry(new ArchiveEntry { Name = "a", Size = 100 }, new byte[100]);
        Assert.Same(failure, Assert.Throws<InvalidDataException>(() => writer.Finish()));
        writer.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedJobSurfacesFromDisposeWithoutAFinish(bool async)
    {
        var failure = new InvalidDataException("job failed on purpose");
        var writer = new SevenZipWriter(new MemoryStream(), new SevenZipWriterOptions
        {
            JobSize = Job, Workers = 3, Lzma = new LzmaOptions { Preset = 1, JobStarting = _ => throw failure },
        });
        writer.WriteEntry(new ArchiveEntry { Name = "a", Size = 100 }, new byte[100]);
        Exception? thrown = async ? await Record.ExceptionAsync(async () => await writer.DisposeAsync()) : Record.Exception(writer.Dispose);
        Assert.Same(failure, thrown);
    }

    // The job fails when the archive is closed (a tar this small is one block, compressed at the end), or while it is written.
    [Theory]
    [InlineData(".tar.xz", 100, false)]
    [InlineData(".tar.xz", 100, true)]
    [InlineData(".xz", Job, false)]
    [InlineData(".xz", Job, true)]
    [InlineData(".7z", 100, false)]
    [InlineData(".7z", 100, true)]
    public async Task ArchiveCreateThrowsAndLeavesNoFileWhenAJobFails(string extension, int size, bool async)
    {
        using var tmp = new TempDir();
        string path = tmp.Combine("a" + extension);
        var failure = new InvalidDataException("job failed on purpose");
        void Fail(int job)
        {
            Thread.Sleep(200); // let the writes return first, where there is a job for them to start
            throw failure;
        }

        ArchiveBuilder builder = Archive.Create(path, new ArchiveCreateOptions
        {
            SevenZip = new SevenZipWriterOptions { JobSize = Job, Workers = 2, Lzma = new LzmaOptions { Preset = 1, JobStarting = Fail } },
            Xz = new XzCompressionOptions { Lzma = new LzmaOptions { Preset = 1 }, BlockSize = Job, Workers = 2, JobStarting = Fail },
        }).Add(new ArchiveEntry { Name = "a", Size = size }, new byte[size]);

        Exception? thrown = async
            ? await Record.ExceptionAsync(() => builder.SaveAsync(TestContext.Current.CancellationToken))
            : Record.Exception(() => builder.Save(TestContext.Current.CancellationToken));

        Assert.Same(failure, thrown);
        Assert.False(File.Exists(path));
    }

    // The writer drops errors from closing after a failed write, but a job failure nobody has seen is not one to drop: the
    // caller could have gone on writing and finished what looks like a whole archive.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedWriteDoesNotHideAJobFailureNobodyHasSeen(bool async)
    {
        var failure = new InvalidDataException("job failed on purpose");
        using var release = new ManualResetEventSlim();
        var options = new XzCompressionOptions
        {
            Lzma = new LzmaOptions { Preset = 1 }, BlockSize = Job, Workers = 2,
            JobStarting = _ =>
            {
                release.Wait();
                throw failure;
            },
        };
        var writer = new TarWriter(new XzEncoderStream(new MemoryStream(), options));
        writer.WriteEntry(new ArchiveEntry { Name = "a", Size = Job }, new byte[Job]);
        Assert.Throws<ArgumentException>(() => writer.WriteEntry(new ArchiveEntry { Name = "b", Size = 10 }, new byte[5]));
        release.Set();

        Exception? thrown = async ? await Record.ExceptionAsync(async () => await writer.DisposeAsync()) : Record.Exception(writer.Dispose);

        Assert.Same(failure, thrown);
    }

    [Fact]
    public async Task ACancelledWriteDisposesWithoutFinishing()
    {
        using var cancel = new CancellationTokenSource();
        var output = new MemoryStream();
        var writer = new SevenZipWriter(output, Options(4, "solid"), leaveOpen: true);
        var content = new CancelAfter(SevenZipFixtures.Lcg(2, 20 * Job), 8 * Job, cancel);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await writer.WriteEntryAsync(new ArchiveEntry { Name = "a", Size = content.Length }, content, cancel.Token));
        long written = output.Length;
        await writer.DisposeAsync();
        Assert.Equal(written, output.Length); // the jobs were dropped, not finished
    }

    [Theory]
    [InlineData(".7z")]
    [InlineData(".tar.xz")]
    public void ArchiveCreateReachesTheSettings(string extension)
    {
        using var tmp = new TempDir();
        byte[] data = [.. SevenZipFixtures.Repeat("the quick brown fox\n", 15000), .. SevenZipFixtures.Lcg(11, 3 * Job)];
        var time = new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.Zero);
        byte[] Create(int workers, int? level)
        {
            string path = tmp.Combine($"{workers}-{level}{extension}");
            var options = new ArchiveCreateOptions
            {
                CompressionLevel = level,
                SevenZip = new SevenZipWriterOptions { Level = 1, JobSize = Job, Workers = workers },
                Xz = new XzCompressionOptions { Lzma = new LzmaOptions { Preset = 1 }, BlockSize = Job, Workers = workers },
            };
            Archive.Create(path, options).Add(new ArchiveEntry { Name = "a", Size = data.Length, ModifiedTime = time }, data).Save(TestContext.Current.CancellationToken);
            return File.ReadAllBytes(path);
        }

        foreach (int? level in (int?[])[null, 3])
        {
            byte[] expected = Create(1, level);
            Assert.Equal(expected, Create(4, level));
            AssertReads(expected, new() { ["a"] = data });
        }

        // The layer really was cut: without jobs the bytes differ.
        string whole = tmp.Combine("whole" + extension);
        Archive.Create(whole, new ArchiveCreateOptions { CompressionLevel = 1 })
            .Add(new ArchiveEntry { Name = "a", Size = data.Length, ModifiedTime = time }, data).Save(TestContext.Current.CancellationToken);
        Assert.NotEqual(File.ReadAllBytes(whole), Create(1, null));
    }

    private sealed class CancelAfter(byte[] data, int after, CancellationTokenSource cancel) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position >= after)
            {
                cancel.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }

            return base.ReadAsync(buffer, CancellationToken.None);
        }
    }
}
