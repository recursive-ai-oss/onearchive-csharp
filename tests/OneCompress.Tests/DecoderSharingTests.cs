using System.Buffers;
using RecursiveAI.OneCompress.Brotli;
using RecursiveAI.OneCompress.Deflate;
using RecursiveAI.OneCompress.Deflate64;
using RecursiveAI.OneCompress.Lz4;
using RecursiveAI.OneCompress.Lzip;
using RecursiveAI.OneCompress.Lzma;
using RecursiveAI.OneCompress.Xz;
using RecursiveAI.OneCompress.Zstd;

namespace RecursiveAI.OneCompress.Tests;

/// <summary>
/// Sharing a decoder between threads is a mistake by the caller. It may get an exception or wrong bytes, but the second call must
/// not get into the decoder: several of them read and write memory without bounds checks on positions held in their fields.
/// </summary>
public class DecoderSharingTests
{
    private delegate OperationStatus Step(ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written);

    public static TheoryData<string> Codecs => new() { "zstd", "lz4", "deflate", "deflate64", "brotli", "lzma", "lzma2", "xz", "lzip" };

    private static (byte[] Compressed, Func<Step> NewDecoder) Codec(string name, byte[] data)
    {
        switch (name)
        {
            case "zstd":
                return (Zstd.Zstd.Compress(data), () => new ZstdDecoder().Decompress);
            case "lz4":
                return (Lz4.Lz4.Compress(data), () => new Lz4Decoder().Decompress);
            case "deflate":
                return (Deflate.Deflate.Compress(data), () => new DeflateDecoder(DeflateFormat.Raw).Decompress);
            case "deflate64":
                return (Deflate64.Deflate64.Compress(data), () => new Deflate64Decoder().Decompress);
            case "brotli":
                return (Brotli.Brotli.Compress(data), () => new BrotliDecoder().Decompress);
            case "lzma":
                return (Lzma.Lzma.Compress(data), () => new LzmaDecoder().Decompress);
            case "lzma2":
                byte[] chunks = Lzma2.Compress(data, out byte property);
                return (chunks, () => new Lzma2Decoder(property).Decompress);
            case "xz":
                return (Xz.Xz.Compress(data), () => new XzDecoder().Decompress);
            default:
                return (Lzip.Lzip.Compress(data), () => new LzipDecoder().Decompress);
        }
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void CallsFromSeveralThreadsEndInTheLibrarysExceptions(string name)
    {
        var random = new Random(1);
        var data = new byte[200_000];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(i % 1000 < 500 ? random.Next(20) : 'a' + (i % 7));
        }

        (byte[] compressed, Func<Step> newDecoder) = Codec(name, data);
        var unexpected = new List<Exception>();
        for (int round = 0; round < 100; round++)
        {
            Step decoder = newDecoder();
            int position = 0;
            var threads = Enumerable.Range(0, 3).Select(t => new Thread(() =>
            {
                var r = new Random((round * 3) + t);
                var output = new byte[20000];
                for (int call = 0; call < 300; call++)
                {
                    try
                    {
                        int at = Math.Clamp(Volatile.Read(ref position), 0, compressed.Length);
                        var source = compressed.AsSpan(at, Math.Min(compressed.Length - at, r.Next(1, 5000)));
                        OperationStatus status = decoder(source, output.AsSpan(0, r.Next(1, output.Length)), out int consumed, out _);
                        Volatile.Write(ref position, at + consumed);
                        if (status == OperationStatus.Done)
                        {
                            break;
                        }
                    }
                    catch (CompressionException)
                    {
                        break;
                    }
                    catch (InvalidOperationException)
                    {
                        // In use, or failed earlier.
                        Thread.Yield();
                    }
                    catch (Exception e)
                    {
                        lock (unexpected)
                        {
                            unexpected.Add(e);
                        }

                        break;
                    }
                }
            })).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => t.Join());
        }

        Assert.Empty(unexpected);
    }

    // Reset moves the positions the unchecked copies trust, so it is refused while a call is running, like a second call.
    [Fact]
    public void ResetDuringACallIsRefused()
    {
        var random = new Random(1);
        var data = new byte[4_000_000];
        random.NextBytes(data);
        byte[] compressed = Zstd.Zstd.Compress(data);
        var decoder = new ZstdDecoder();
        var output = new byte[data.Length];
        bool stop = false;
        bool refused = false;
        var thread = new Thread(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                try
                {
                    decoder.Reset();
                    Thread.SpinWait(200);
                }
                catch (InvalidOperationException)
                {
                    Volatile.Write(ref refused, true);
                }
            }
        });
        thread.Start();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!Volatile.Read(ref refused) && clock.Elapsed < TimeSpan.FromSeconds(30))
        {
            try
            {
                decoder.Decompress(compressed, output, out _, out _);
            }
            catch (InvalidOperationException)
            {
                // A reset was running.
            }
            catch (CompressionException)
            {
            }
        }

        Volatile.Write(ref stop, true);
        thread.Join();
        Assert.True(refused);
    }
}
