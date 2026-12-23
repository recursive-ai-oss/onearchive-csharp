using System.Buffers;
using System.Diagnostics;
using RecursiveAI.OneCompress.Lzma;
using RecursiveAI.OneCompress.Xz;

namespace RecursiveAI.OneCompress.Tests;

/// <summary>
/// LZMA2 and xz compression cut into jobs: the bytes depend on the job size and never on the thread count or on how the input
/// arrives, memory is bounded by the thread count, and a failing job surfaces its own exception.
/// </summary>
public class ThreadedEncoderTests
{
    private const int Job = 1 << 16;

    // Runs of text-like and random bytes, so jobs hold both compressed and stored chunks.
    internal static byte[] Data(int length)
    {
        var random = new Random(length + 1);
        byte[] data = new byte[length];
        string[] words = ["alpha ", "bravo ", "charlie ", "delta ", "echo ", "foxtrot ", "golf\n"];
        int at = 0;
        while (at < length)
        {
            if (random.Next(20) == 0)
            {
                int n = Math.Min(length - at, random.Next(1, 3000));
                random.NextBytes(data.AsSpan(at, n));
                at += n;
            }
            else
            {
                foreach (char c in words[random.Next(words.Length)])
                {
                    if (at < length)
                    {
                        data[at++] = (byte)c;
                    }
                }
            }
        }

        return data;
    }

    private delegate OperationStatus Step(ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written, bool isFinalBlock);

    private static byte[] Feed(Step step, byte[] input, int piece, int outputSize = 4096, Action? afterCall = null)
    {
        var output = new MemoryStream();
        byte[] buffer = new byte[outputSize];
        int at = 0;
        while (true)
        {
            int n = Math.Min(piece, input.Length - at);
            bool final = at + n == input.Length;
            OperationStatus status = step(input.AsSpan(at, n), buffer, out int consumed, out int written, final);
            at += consumed;
            output.Write(buffer, 0, written);
            afterCall?.Invoke();
            if (status == OperationStatus.Done)
            {
                return output.ToArray();
            }
        }
    }

    private static LzmaOptions Lzma(int workers, int job = Job) => new() { Preset = 1, JobSize = job, Workers = workers };

    private static XzCompressionOptions Blocks(int workers, XzCheck check = XzCheck.Crc64, XzFilter[]? filters = null) =>
        new() { Lzma = new LzmaOptions { Preset = 1 }, BlockSize = Job, Workers = workers, Check = check, Filters = filters };

    public static TheoryData<int> Lengths => [0, 100, Job, Job + 1, (7 * Job) + 123];

    [Theory]
    [MemberData(nameof(Lengths))]
    public void Lzma2BytesDoNotDependOnThreadsOrWriteSplits(int length)
    {
        byte[] input = Data(length);
        byte[] expected = Lzma2.Compress(input, out byte property, Lzma(1));
        Assert.Equal(input, Lzma2.Decompress(expected, property));
        foreach (int workers in (int[])[1, 2, 3, 8, 0])
        {
            Assert.Equal(expected, Lzma2.Compress(input, out _, Lzma(workers)));
            foreach (int piece in (int[])[1009, Job, 70001])
            {
                // Without the input length, as a stream has it.
                var encoder = new Lzma2Encoder(Lzma(workers));
                Assert.Equal(expected, Feed(encoder.Compress, input, piece));
            }
        }
    }

    [Theory]
    [MemberData(nameof(Lengths))]
    public void XzBytesDoNotDependOnThreadsOrWriteSplits(int length)
    {
        byte[] input = Data(length);
        foreach ((XzCheck check, XzFilter[]? filters) in ((XzCheck, XzFilter[]?)[])[(XzCheck.Crc64, null), (XzCheck.Sha256, [XzFilter.Delta(4)])])
        {
            // One thread is the block writer that has been there all along.
            byte[] expected = Xz.Xz.Compress(input, Blocks(1, check, filters));
            Assert.Equal(input, Xz.Xz.Decompress(expected));
            foreach (int workers in (int[])[2, 3, 8, 0])
            {
                Assert.Equal(expected, Xz.Xz.Compress(input, Blocks(workers, check, filters)));
                foreach (int piece in (int[])[1009, 70001])
                {
                    var encoder = new XzEncoder(Blocks(workers, check, filters));
                    Assert.Equal(expected, Feed(encoder.Compress, input, piece));
                }
            }
        }
    }

    [Fact]
    public void AJobLargerThanTheInputGivesTheSameBytesWithOrWithoutTheLength()
    {
        // Preset 1 has a 1 MiB dictionary: the length hint cuts the window below it, on one thread or several.
        byte[] input = Data(200_000);
        byte[] expected = Lzma2.Compress(input, out _, Lzma(1, 1 << 22));
        foreach (int workers in (int[])[1, 4])
        {
            Assert.Equal(expected, Lzma2.Compress(input, out _, Lzma(workers, 1 << 22)));
            Assert.Equal(expected, Feed(new Lzma2Encoder(Lzma(workers, 1 << 22)).Compress, input, 3001));
        }
    }

    [Fact]
    public void AutomaticSizesAreThreeDictionaries()
    {
        byte[] input = Data((3 << 20) + 5);
        byte[] auto = Lzma2.Compress(input, out _, Lzma(2, LzmaOptions.AutoJobSize));
        Assert.Equal(Lzma2.Compress(input, out _, Lzma(1, 3 << 20)), auto); // preset 1 has a 1 MiB dictionary
        var lzma = new LzmaOptions { Preset = 1 };
        Assert.Equal(
            Xz.Xz.Compress(input, new XzCompressionOptions { Lzma = lzma, BlockSize = 3 << 20 }),
            Xz.Xz.Compress(input, new XzCompressionOptions { Lzma = lzma, BlockSize = XzCompressionOptions.AutoBlockSize, Workers = 2 }));
    }

    [Fact]
    public void AFlushEndsTheJobAndGivesTheSameBytesOnAnyNumberOfThreads()
    {
        byte[] input = Data(300_000);
        byte[] Write(int workers)
        {
            var encoder = new Lzma2Encoder(Lzma(workers));
            var output = new MemoryStream();
            byte[] buffer = new byte[1 << 20];
            int at = 0;
            foreach (int upTo in (int[])[10, 10, 100_000, 300_000])
            {
                Assert.Equal(OperationStatus.NeedMoreData, encoder.Compress(input.AsSpan(at, upTo - at), buffer, out int consumed, out int written, false));
                output.Write(buffer, 0, written);
                at += consumed;
                Assert.Equal(upTo, at);
                Assert.Equal(OperationStatus.Done, encoder.Flush(buffer, out written));
                output.Write(buffer, 0, written);
            }

            Assert.Equal(OperationStatus.Done, encoder.Compress([], buffer, out _, out int last, true));
            output.Write(buffer, 0, last);
            return output.ToArray();
        }

        byte[] expected = Write(1);
        Assert.Equal(input, Lzma2.Decompress(expected, new Lzma2Encoder(Lzma(1)).DictionaryProperty));
        Assert.Equal(expected, Write(3));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void ResetStartsTheSameStreamAgain(int workers)
    {
        byte[] input = Data(5 * Job);
        var encoder = new Lzma2Encoder(Lzma(workers));
        byte[] buffer = new byte[64];
        encoder.Compress(input, buffer, out _, out _, false);
        encoder.Reset();
        Assert.Equal(Lzma2.Compress(input, out _, Lzma(1)), Feed(encoder.Compress, input, 5000));

        var xz = new XzEncoder(Blocks(workers));
        xz.Compress(input, buffer, out _, out _, false);
        xz.Reset();
        Assert.Equal(Xz.Xz.Compress(input, Blocks(1)), Feed(xz.Compress, input, 5000));
    }

    [Fact]
    public void MemoryInFlightIsBoundedByTheThreadCount()
    {
        const int Workers = 3;
        byte[] input = Data(40 * Job);
        var encoder = new Lzma2Encoder(Lzma(Workers));
        ParallelJobs<Lzma2JobWorker> jobs = encoder.Jobs!;
        int taken = 0;
        int given = 0;
        byte[] small = new byte[1000];
        while (true)
        {
            OperationStatus status = encoder.Compress(input.AsSpan(taken), small, out int consumed, out int written, true);
            taken += consumed;
            given += written;
            Assert.InRange(jobs.BuffersCreated, 1, Workers + 1);
            Assert.InRange(jobs.Running, 0, Workers);
            Assert.InRange(encoder.QueuedBytes, 0, Job + 1024); // never more than one job's output waiting
            if (status == OperationStatus.Done)
            {
                break;
            }

            // While output is waiting, no input is taken, however often the caller asks.
            if (encoder.QueuedBytes > 0 && taken < input.Length)
            {
                Assert.Equal(OperationStatus.DestinationTooSmall, encoder.Compress(input.AsSpan(taken), [], out consumed, out _, true));
                Assert.Equal(0, consumed);
            }
        }

        Assert.Equal(input.Length, taken);
        Assert.True(given > 0);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public void AFailedJobSurfacesItsExceptionAndStopsTheOthers(int failing)
    {
        var failure = new InvalidDataException("job failed on purpose");
        void Fail(int job)
        {
            if (job == failing)
            {
                throw failure;
            }
        }

        byte[] input = Data(12 * Job);
        var lzma = new Lzma2Encoder(new LzmaOptions { Preset = 1, JobSize = Job, Workers = 3, JobStarting = Fail });
        var xz = new XzEncoder(new XzCompressionOptions { Lzma = new LzmaOptions { Preset = 1 }, BlockSize = Job, Workers = 3, JobStarting = Fail });
        foreach (Step step in (Step[])[lzma.Compress, xz.Compress])
        {
            Assert.Same(failure, Assert.Throws<InvalidDataException>(() => Feed(step, input, 30_000)));
            Assert.Same(failure, Assert.Throws<InvalidDataException>(() => Feed(step, input, 30_000)));
        }

        Assert.Equal(0, lzma.Jobs!.Running);
        Assert.Equal(0, xz.Jobs!.Running);

        lzma.Reset();
        xz.Reset();
        Assert.False(lzma.Jobs.IsFaulted);
    }

    [Fact]
    public void DisposingAStreamAfterAFailedJobDoesNotThrowAgain()
    {
        var failure = new InvalidDataException("job failed on purpose");
        var options = new XzCompressionOptions { Lzma = new LzmaOptions { Preset = 1 }, BlockSize = Job, Workers = 2, JobStarting = _ => throw failure };
        var output = new MemoryStream();
        var stream = new XzEncoderStream(output, options, leaveOpen: true);
        Assert.Same(failure, Assert.Throws<InvalidDataException>(() => stream.Write(Data(10 * Job))));
        stream.Dispose();
    }

    [Fact]
    public async Task ACancelledOrBrokenStreamDisposesWithoutLeavingJobs()
    {
        var output = new MemoryStream();
        var stream = new XzEncoderStream(output, Blocks(3), leaveOpen: true);
        await stream.WriteAsync(Data(2 * Job), TestContext.Current.CancellationToken);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await stream.WriteAsync(Data(10), cancelled.Token));
        await stream.DisposeAsync();
        Assert.Equal(Data(2 * Job), Xz.Xz.Decompress(output.ToArray()));

        // The target fails while jobs are running: its exception comes out, of the write and of the dispose.
        var broken = new XzEncoderStream(new FullDisk(), Blocks(3));
        Assert.Throws<IOException>(() => broken.Write(Data(20 * Job)));
        Assert.Throws<IOException>(broken.Dispose);
    }

    [Fact]
    public void AbandoningStopsTheJobsAndDropsTheRest()
    {
        var encoder = new Lzma2Encoder(Lzma(4));
        byte[] buffer = new byte[64];
        encoder.Compress(Data(3 * Job), buffer, out _, out _, false);
        encoder.Abandon();
        Assert.Equal(0, encoder.Jobs!.Running);
        Assert.Equal(OperationStatus.Done, encoder.Compress(Data(100), buffer, out int consumed, out int written, true));
        Assert.Equal((100, 0), (consumed, written));
    }

    [Fact]
    public void WorkersAloneTakesTheAutomaticSize()
    {
        // Preset 0: a 256 KiB dictionary, so the automatic size is the 1 MiB floor.
        byte[] input = Data((3 << 20) + 5);
        var lzma = new LzmaOptions { Preset = 0 };
        byte[] unsplit = Lzma2.Compress(input, out _, lzma);
        byte[] split = Lzma2.Compress(input, out _, new LzmaOptions { Preset = 0, JobSize = LzmaOptions.AutoJobSize });
        Assert.NotEqual(unsplit, split);
        byte[] xzSplit = Xz.Xz.Compress(input, new XzCompressionOptions { Lzma = lzma, BlockSize = XzCompressionOptions.AutoBlockSize });
        Assert.NotEqual(Xz.Xz.Compress(input, new XzCompressionOptions { Lzma = lzma }), xzSplit);
        Assert.Equal(input, Xz.Xz.Decompress(xzSplit));
        foreach (int workers in (int[])[0, 2, 8])
        {
            Assert.Equal(split, Lzma2.Compress(input, out _, new LzmaOptions { Preset = 0, Workers = workers }));
            Assert.Equal(xzSplit, Xz.Xz.Compress(input, new XzCompressionOptions { Lzma = lzma, Workers = workers }));
        }
    }

    [Theory]
    [InlineData(1, 4096)]
    [InlineData(1, 30_001)]
    [InlineData(1, Job)]
    [InlineData(6, 30_001)]
    public void OverlappingJobsDecodeAndDoNotDependOnThreadsOrWriteSplits(int preset, int overlap)
    {
        // The data repeats every 40000 bytes, so matches into the job before are worth having.
        byte[] input = new byte[(7 * Job) + 123];
        byte[] unit = Data(40_000);
        for (int at = 0; at < input.Length; at += unit.Length)
        {
            unit.AsSpan(0, Math.Min(unit.Length, input.Length - at)).CopyTo(input.AsSpan(at));
        }

        LzmaOptions Options(int workers, int lap) => new() { Preset = preset, JobSize = Job + 5, Workers = workers, JobOverlap = lap };
        byte[] expected = Lzma2.Compress(input, out byte property, Options(1, overlap));
        Assert.Equal(input, Lzma2.Decompress(expected, property));
        if (overlap >= 30_000)
        {
            Assert.True(expected.Length < Lzma2.Compress(input, out _, Options(1, 0)).Length);
        }

        foreach (int workers in (int[])[1, 3, 8])
        {
            foreach (int piece in (int[])[1009, 70001])
            {
                Assert.Equal(expected, Feed(new Lzma2Encoder(Options(workers, overlap)).Compress, input, piece));
            }
        }

        // Flushes end jobs at odd places; the position bits must still agree with the decoder's.
        byte[] Flushed(int workers)
        {
            var encoder = new Lzma2Encoder(Options(workers, overlap));
            var output = new MemoryStream();
            byte[] buffer = new byte[1 << 20];
            int at = 0;
            foreach (int upTo in (int[])[7, 10, 5001, 100_003, 100_004, input.Length])
            {
                encoder.Compress(input.AsSpan(at, upTo - at), buffer, out int consumed, out int written, false);
                output.Write(buffer, 0, written);
                at += consumed;
                Assert.Equal(upTo, at);
                Assert.Equal(OperationStatus.Done, encoder.Flush(buffer, out written));
                output.Write(buffer, 0, written);
            }

            Assert.Equal(OperationStatus.Done, encoder.Compress([], buffer, out _, out int last, true));
            output.Write(buffer, 0, last);
            return output.ToArray();
        }

        byte[] flushed = Flushed(1);
        Assert.Equal(input, Lzma2.Decompress(flushed, property));
        Assert.Equal(flushed, Flushed(3));
    }

    [Fact]
    public void JobSettingsOutOfRangeAreRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Lzma2Encoder(Lzma(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Lzma2Encoder(Lzma(1, -2)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new XzEncoder(new XzCompressionOptions { Workers = -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new XzEncoder(new XzCompressionOptions { BlockSize = -2 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new XzEncoder(new XzCompressionOptions { BlockSize = 2L << 30, Workers = 2 }));
    }

    [Fact]
    public void OnePerProcessorIsHeldToHalfTheAvailableMemory()
    {
        LzmaEncoderSettings settings = new LzmaOptions { Preset = 5, DictionarySize = 32 << 20 }.Resolve(); // 7z level 5
        const long Size = 96L << 20;
        const long GiB = 1L << 30;
        Assert.Equal((552L + 192) << 20, LzmaJobs.MemoryBound(1, Size, settings));
        foreach (long available in (long[])[2 * GiB, 4 * GiB, 16 * GiB, 64 * GiB])
        {
            int threads = LzmaJobs.ThreadsWithin(available, 32, Size, settings);
            Assert.True(threads == 1 || LzmaJobs.MemoryBound(threads, Size, settings) <= available / 2);
            Assert.True(threads == 32 || LzmaJobs.MemoryBound(threads + 1, Size, settings) > available / 2);
        }

        Assert.Equal(14, LzmaJobs.ThreadsWithin(16 * GiB, 32, Size, settings));
        Assert.Equal(4, LzmaJobs.ThreadsWithin(1024 * GiB, 4, Size, settings));
        Assert.Equal(1, LzmaJobs.ThreadsWithin(100 << 20, 32, Size, settings));
        Assert.Equal(1, LzmaJobs.ThreadsWithin(0, 32, Size, settings));
        if (!OperatingSystem.IsBrowser())
        {
            Assert.Equal(1000, LzmaJobs.Threads(1000, Size, settings)); // an explicit count is taken as given
        }
    }

    [Fact]
    public void OtherEncodersRefuseJobSettings()
    {
        Assert.Throws<ArgumentException>(() => new LzmaEncoder(new LzmaOptions { JobSize = Job }));
        Assert.Throws<ArgumentException>(() => new LzmaEncoder(new LzmaOptions { Workers = 2 }));
        Assert.Throws<ArgumentException>(() => new XzEncoder(new XzCompressionOptions { Lzma = Lzma(2) }));
    }

    [Fact]
    [Trait("Category", "Interop")]
    public void XzReadsTheBlocks()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ONEARCHIVE_INTEROP") == "1", "set ONEARCHIVE_INTEROP=1 to run interop tests");
        byte[] input = Data(9 * Job + 7);
        string path = Path.Combine(Path.GetTempPath(), $"onearchive-{Guid.NewGuid():N}.xz");
        try
        {
            File.WriteAllBytes(path, Xz.Xz.Compress(input, Blocks(4, XzCheck.Crc64, [XzFilter.Branch(Filters.BranchArchitecture.X86)])));
            var start = new ProcessStartInfo("xz", ["-dc", path]) { RedirectStandardOutput = true };
            using Process xz = Process.Start(start)!;
            var decoded = new MemoryStream();
            xz.StandardOutput.BaseStream.CopyTo(decoded);
            xz.WaitForExit();
            Assert.Equal(0, xz.ExitCode);
            Assert.Equal(input, decoded.ToArray());
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class FullDisk : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("the disk is full");

        public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException("the disk is full");
    }
}
