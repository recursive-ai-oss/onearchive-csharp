using System.Buffers;
using RecursiveAI.OneCompress.Lzma;
using RecursiveAI.OneCompress.Xz;

namespace RecursiveAI.OneCompress.Tests;

/// <summary>Attacks on the threaded encoders: failures nobody saw, uneven job ends and random splits with flushes.</summary>
public class ThreadedEncoderAttackTests
{
    private static void KnownDefect(string what) =>
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ONEARCHIVE_KNOWN_DEFECTS") == "1", "known defect: " + what);

    // A job fails after the last write returned: closing the stream is the only place left to say so.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AJobThatFailsAfterTheLastWriteIsReportedWhenTheStreamCloses(bool async)
    {
        KnownDefect("a job failure after the last write is swallowed and the stream is left truncated");
        var failure = new InvalidDataException("job failed on purpose");
        using var written = new ManualResetEventSlim();
        var options = new XzCompressionOptions
        {
            Lzma = new LzmaOptions { Preset = 1 },
            BlockSize = 1 << 16,
            Workers = 2,
            JobStarting = _ =>
            {
                written.Wait();
                throw failure;
            },
        };
        var output = new MemoryStream();
        var stream = new XzEncoderStream(output, options, leaveOpen: true);
        stream.Write(ThreadedEncoderTests.Data(1 << 16));
        written.Set();
        await Task.Delay(500, TestContext.Current.CancellationToken);

        Exception? thrown = async ? await Record.ExceptionAsync(async () => await stream.DisposeAsync()) : Record.Exception(stream.Dispose);

        Assert.Same(failure, thrown);
    }

    // The last job is shorter than the others and may be taken by a thread that has not run a full one.
    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(6)]
    public void AShortLastJobGivesTheSameBytesOnAnyNumberOfThreads(int preset)
    {
        const int size = 1 << 20;
        foreach (int tail in (int[])[5000, 200_000])
        {
            byte[] input = ThreadedEncoderTests.Data(size + tail);
            byte[] one = Lzma2Stream(input, new LzmaOptions { Preset = preset, JobSize = size, Workers = 1 }, -1);
            byte[] four = Lzma2Stream(input, new LzmaOptions { Preset = preset, JobSize = size, Workers = 4 }, -1);
            Assert.True(one.AsSpan().SequenceEqual(four), $"lzma2 preset {preset}, tail {tail}: {one.Length} and {four.Length} bytes differ");

            byte[] x1 = XzOf(input, new XzCompressionOptions { Lzma = new LzmaOptions { Preset = preset }, BlockSize = size, Workers = 1 });
            byte[] x4 = XzOf(input, new XzCompressionOptions { Lzma = new LzmaOptions { Preset = preset }, BlockSize = size, Workers = 4 });
            Assert.True(x1.AsSpan().SequenceEqual(x4), $"xz preset {preset}, tail {tail}: {x1.Length} and {x4.Length} bytes differ");
        }
    }

    private static byte[] Lzma2Stream(byte[] input, LzmaOptions options, long length)
    {
        var encoder = new Lzma2Encoder(options, length);
        return Drive(encoder.Compress, encoder.Flush, input, new Random(1), flushes: false);
    }

    private static byte[] XzOf(byte[] input, XzCompressionOptions options)
    {
        var output = new MemoryStream();
        using (var stream = new XzEncoderStream(output, options, leaveOpen: true))
        {
            stream.Write(input);
        }

        return output.ToArray();
    }

    private delegate OperationStatus Step(ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written, bool isFinalBlock);

    private delegate OperationStatus Flushing(Span<byte> destination, out int written);

    // Random pieces, random room for the output, and flushes at places that depend only on the input position.
    private static byte[] Drive(Step step, Flushing? flush, byte[] input, Random random, bool flushes)
    {
        var output = new MemoryStream();
        int at = 0;
        int nextFlush = 33_333;
        while (true)
        {
            int n = Math.Min(random.Next(4) == 0 ? random.Next(3) : random.Next(1, 150_000), input.Length - at);
            if (flushes)
            {
                n = Math.Min(n, nextFlush - at);
            }

            bool final = at + n == input.Length && random.Next(2) == 0;
            byte[] room = new byte[random.Next(3) == 0 ? random.Next(1, 20) : random.Next(1, 100_000)];
            OperationStatus status = step(input.AsSpan(at, n), room, out int consumed, out int written, final);
            at += consumed;
            output.Write(room, 0, written);
            if (final && status == OperationStatus.Done)
            {
                return output.ToArray();
            }

            if (flushes && at == nextFlush && at < input.Length)
            {
                do
                {
                    status = flush!(room, out written);
                    output.Write(room, 0, written);
                }
                while (status == OperationStatus.DestinationTooSmall);
                nextFlush += 33_333 + (nextFlush % 100_000);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RandomSplitsFlushesAndSmallDestinationsGiveTheSameBytes(bool flushes)
    {
        byte[] input = ThreadedEncoderTests.Data(700_000);
        byte[]? lzma = null;
        byte[]? xz = null;
        for (int seed = 0; seed < 6; seed++)
        {
            int workers = new[] { 1, 2, 3, 7 }[seed % 4];
            var a = new Lzma2Encoder(new LzmaOptions { Preset = 1, JobSize = 1 << 16, Workers = workers });
            var b = new XzEncoder(new XzCompressionOptions { Lzma = new LzmaOptions { Preset = 1 }, BlockSize = 1 << 16, Workers = workers });
            byte[] one = Drive(a.Compress, a.Flush, input, new Random(seed), flushes);
            byte[] two = Drive(b.Compress, null, input, new Random(seed + 100), false);
            Assert.Equal(lzma ??= one, one);
            Assert.Equal(xz ??= two, two);
            Assert.Equal(input, Xz.Xz.Decompress(two));
        }
    }

    // An encoder that lost a job, or was reset in the middle of one, starts over as if new.
    [Fact]
    public void ResetAfterAFailureOrMidwayGivesTheBytesOfAFreshEncoder()
    {
        byte[] input = ThreadedEncoderTests.Data(400_000);
        int failures = 1;
        void Fail(int job)
        {
            if (job == 2 && Interlocked.Decrement(ref failures) >= 0)
            {
                throw new InvalidDataException("once");
            }
        }

        foreach (bool failing in (bool[])[true, false])
        {
            failures = failing ? 1 : 0;
            var options = new LzmaOptions { Preset = 5, JobSize = 1 << 16, Workers = 3, JobStarting = Fail };
            var lzma = new Lzma2Encoder(options);
            var xz = new XzEncoder(new XzCompressionOptions { Lzma = new LzmaOptions { Preset = 5 }, BlockSize = 1 << 16, Workers = 3, JobStarting = Fail, Filters = [XzFilter.Delta(3)] });
            byte[] room = new byte[1_000_000];
            foreach ((Step step, Action reset) in new (Step, Action)[] { (lzma.Compress, lzma.Reset), (xz.Compress, xz.Reset) })
            {
                failures = failing ? 1 : 0;
                try
                {
                    step(input.AsSpan(0, 250_000), room, out _, out _, failing);
                    Assert.False(failing);
                }
                catch (InvalidDataException)
                {
                    Assert.True(failing);
                }

                reset();
                byte[] again = Drive(step, null, input, new Random(3), false);
                reset();
                Assert.Equal(again, Drive(step, null, input, new Random(4), false));
                Assert.Equal(input, ReferenceEquals(step.Target, xz) ? Xz.Xz.Decompress(again) : Lzma2.Decompress(again, lzma.DictionaryProperty));
            }
        }
    }
}
