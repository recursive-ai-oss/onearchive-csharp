using RecursiveAI.OneCompress.Brotli;
using RecursiveAI.OneCompress.BZip2;
using RecursiveAI.OneCompress.Deflate;
using RecursiveAI.OneCompress.Deflate64;
using RecursiveAI.OneCompress.Lz4;
using RecursiveAI.OneCompress.Lzip;
using RecursiveAI.OneCompress.Lzma;
using RecursiveAI.OneCompress.Ppmd;
using RecursiveAI.OneCompress.Xz;
using RecursiveAI.OneCompress.Zstd;

namespace RecursiveAI.OneCompress.Tests;

/// <summary>
/// Disposing a stream while a call on it is still running is a mistake by the caller. The call goes on using the stream's pooled
/// buffer, so the buffer must not go back to the pool, where someone else would get it.
/// </summary>
public class PooledBufferTests
{
    public static TheoryData<string> Codecs => new() { "zstd", "lz4", "deflate", "deflate64", "brotli", "lzma", "xz", "lzip", "bzip2", "ppmd" };

    private static Stream Reader(string codec, Stream inner) => codec switch
    {
        "zstd" => new ZstdStream(inner),
        "lz4" => new Lz4Stream(inner),
        "deflate" => new DeflateCodecStream(inner, DeflateFormat.Raw),
        "deflate64" => new Deflate64Stream(inner),
        "brotli" => new BrotliStream(inner),
        "lzma" => new LzmaStream(inner),
        "xz" => new XzStream(inner),
        "lzip" => new LzipStream(inner),
        "bzip2" => new BZip2Stream(inner),
        _ => new PpmdStream(inner, new PpmdHDecompressionOptions()),
    };

    private static Stream Writer(string codec, Stream inner) => codec switch
    {
        "zstd" => new ZstdStream(inner, new ZstdCompressionOptions()),
        "lz4" => new Lz4Stream(inner, new Lz4CompressionOptions()),
        "deflate" => new DeflateEncoderStream(inner, DeflateFormat.Raw),
        "deflate64" => new Deflate64Stream(inner, new Deflate64Options()),
        "brotli" => new BrotliStream(inner, new BrotliOptions { Quality = 1 }),
        "lzma" => new LzmaEncoderStream(inner, new LzmaOptions { Preset = 0 }),
        "xz" => new XzEncoderStream(inner, new XzCompressionOptions()),
        "lzip" => new LzipEncoderStream(inner, new LzipOptions()),
        "bzip2" => new BZip2Stream(inner, new BZip2Options()),
        _ => new PpmdStream(inner, new PpmdHOptions()),
    };

    [Theory]
    [MemberData(nameof(Codecs))]
    public async Task DisposeWithAReadPendingKeepsTheBufferOutOfThePool(string codec)
    {
        var inner = new HeldStream();
        Stream stream = Reader(codec, inner);
        Task<int> read = stream.ReadAsync(new byte[100], TestContext.Current.CancellationToken).AsTask();
        stream.Dispose();
        inner.AssertNotInPool();
        inner.Release();
        await Record.ExceptionAsync(() => read);
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public async Task DisposeAsyncWithAReadPendingKeepsTheBufferOutOfThePool(string codec)
    {
        var inner = new HeldStream();
        Stream stream = Reader(codec, inner);
        Task<int> read = stream.ReadAsync(new byte[100], TestContext.Current.CancellationToken).AsTask();
        ValueTask disposed = stream.DisposeAsync();
        Assert.True(disposed.IsCompleted);
        inner.AssertNotInPool();
        inner.Release();
        await Record.ExceptionAsync(() => read);
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void DisposeWhileAnotherThreadReadsKeepsTheBufferOutOfThePool(string codec)
    {
        var inner = new HeldStream { BlockCalls = true };
        Stream stream = Reader(codec, inner);
        var thread = new Thread(() => Record.Exception(() => stream.ReadByte()));
        thread.Start();
        inner.WaitForCall();
        stream.Dispose();
        inner.AssertNotInPool();
        inner.Release();
        thread.Join();
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public async Task DisposeWithAWritePendingKeepsTheBufferOutOfThePoolAndDoesNotFinish(string codec)
    {
        var inner = new HeldStream();
        Stream stream = Writer(codec, inner);
        byte[] data = new byte[12 << 20];
        new Random(1).NextBytes(data);
        Task write = stream.WriteAsync(data, TestContext.Current.CancellationToken).AsTask();
        Assert.False(write.IsCompleted);
        stream.Dispose();
        Assert.Equal(1, inner.Writes);
        inner.AssertNotInPool();
        inner.Release();
        await Record.ExceptionAsync(() => write);
    }

    // The ordinary case: with no call running the buffer is returned, so that the next stream does not allocate one.
    [Theory]
    [MemberData(nameof(Codecs))]
    public void DisposeWithNoCallRunningReturnsTheBuffer(string codec)
    {
        var inner = new HeldStream { Hold = false };
        Stream stream = Reader(codec, inner);
        Record.Exception(() => stream.ReadByte());
        stream.Dispose();
        inner.AssertInPool();
        Assert.Throws<ObjectDisposedException>(() => stream.ReadByte());

        var sink = new HeldStream { Hold = false };
        using (Stream writer = Writer(codec, sink))
        {
            writer.Write(new byte[100]);
        }

        sink.AssertInPool();
    }
}
