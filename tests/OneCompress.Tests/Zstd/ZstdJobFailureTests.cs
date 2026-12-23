using RecursiveAI.OneCompress.Zstd;

namespace RecursiveAI.OneCompress.Tests;

// The threads of a multithreaded frame read the caller's memory, so none may outlive the call, whatever throws.
public class ZstdJobFailureTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AThreadThatCannotStartLeavesNoJobRunning(bool longDistance)
    {
        var encoder = new ZstdEncoder(new ZstdCompressionOptions { JobSize = 1 << 17, Workers = 4, LongDistanceMatching = longDistance });
        var failure = new InvalidOperationException("no thread");
        int entered = 0;
        int left = 0;
        encoder.JobStarting = _ =>
        {
            Interlocked.Increment(ref entered);
            Thread.Sleep(200);
            Interlocked.Increment(ref left);
        };
        encoder.ThreadStarting = t =>
        {
            if (t == 3)
            {
                Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref entered) >= 2, TimeSpan.FromSeconds(30)));
                throw failure;
            }
        };

        byte[] data = new byte[1 << 21];
        byte[] destination = new byte[ZstdEncoder.GetMaxCompressedLength(data.Length)];
        Exception thrown = Assert.ThrowsAny<Exception>(() => encoder.Compress(data, destination, out _, out _, isFinalBlock: true));

        Assert.Same(failure, thrown);
        Assert.Equal(Volatile.Read(ref entered), Volatile.Read(ref left));
    }

    [Fact]
    public void TheFirstErrorIsTheOneTheCallerGets()
    {
        var encoder = new ZstdEncoder(new ZstdCompressionOptions { JobSize = 1 << 17, Workers = 4, LongDistanceMatching = true });
        var first = new InvalidOperationException("job");
        encoder.JobStarting = k =>
        {
            if (k == 1)
            {
                throw first;
            }
        };

        byte[] data = new byte[1 << 21];
        byte[] destination = new byte[ZstdEncoder.GetMaxCompressedLength(data.Length)];
        Assert.Same(first, Assert.ThrowsAny<Exception>(() => encoder.Compress(data, destination, out _, out _, isFinalBlock: true)));
    }
}
