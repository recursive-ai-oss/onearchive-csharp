using System.Buffers;
using RecursiveAI.OneCompress.Lz4;
using RecursiveAI.OneCompress.Zstd;

namespace RecursiveAI.OneCompress.Tests;

/// <summary>The ways callers end a frame, run on one encoder, with the bytes each call writes.</summary>
internal static class FinishingPatterns
{
    public const int Length = 200;

    private delegate OperationStatus Call(ReadOnlySpan<byte> source, Span<byte> destination, out int written, bool final);

    private delegate OperationStatus Drain(Span<byte> destination, out int written);

    /// <summary>One line a pattern: its name, then the hex of each call's output, "-" for a call that writes nothing.</summary>
    public static IEnumerable<string> Run()
    {
        foreach (bool declared in new[] { false, true })
        {
            long? size = declared ? Length : null;
            string tag = declared ? "sized" : "unsized";
            foreach (string line in Patterns($"zstd {tag}", () => Zstd(new ZstdCompressionOptions { ContentSize = size })))
            {
                yield return line;
            }

            foreach (string line in Patterns($"zstd jobs {tag}", () => Zstd(new ZstdCompressionOptions { ContentSize = size, JobSize = 1 << 20 })))
            {
                yield return line;
            }

            foreach (string line in Patterns($"lz4 {tag}", () => Lz4(new Lz4CompressionOptions { ContentSize = size })))
            {
                yield return line;
            }
        }

        foreach (long? size in new long?[] { null, 0 })
        {
            string tag = size is null ? "unsized" : "sized";
            yield return Line($"zstd empty {tag}", Zstd(new ZstdCompressionOptions { ContentSize = size }), "E E e E");
            yield return Line($"lz4 empty {tag}", Lz4(new Lz4CompressionOptions { ContentSize = size }), "E E e E");
        }
    }

    // D: all the data, not final; H and T: its two halves, T final; F: all the data, final;
    // e: nothing, not final; E: nothing, final; X: flush.
    private static IEnumerable<string> Patterns(string codec, Func<(Call, Drain)> create)
    {
        foreach (string steps in new[] { "F", "F E E", "F e E", "F X E", "D E", "D E E", "D X E", "H X T", "H X T E" })
        {
            yield return Line($"{codec} {steps}", create(), steps);
        }
    }

    private static string Line(string name, (Call Compress, Drain Flush) encoder, string steps)
    {
        byte[] data = new byte[Length];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)"finish "[i % 7];
        }

        byte[] buffer = new byte[1 << 18];
        var line = new System.Text.StringBuilder(name).Append(':');
        foreach (string step in steps.Split(' '))
        {
            int written;
            OperationStatus status = step switch
            {
                "X" => encoder.Flush(buffer, out written),
                "D" => encoder.Compress(data, buffer, out written, false),
                "H" => encoder.Compress(data.AsSpan(0, Length / 2), buffer, out written, false),
                "T" => encoder.Compress(data.AsSpan(Length / 2), buffer, out written, true),
                "F" => encoder.Compress(data, buffer, out written, true),
                "e" => encoder.Compress([], buffer, out written, false),
                _ => encoder.Compress([], buffer, out written, true),
            };
            line.Append(' ').Append(status == OperationStatus.Done ? "" : status.ToString());
            line.Append(written == 0 ? "-" : Convert.ToHexString(buffer, 0, written));
        }

        return line.ToString();
    }

    private static (Call, Drain) Zstd(ZstdCompressionOptions options)
    {
        var encoder = new ZstdEncoder(options);
        return ((ReadOnlySpan<byte> source, Span<byte> destination, out int written, bool final) =>
            encoder.Compress(source, destination, out _, out written, final), encoder.Flush);
    }

    private static (Call, Drain) Lz4(Lz4CompressionOptions options)
    {
        var encoder = new Lz4Encoder(options);
        return ((ReadOnlySpan<byte> source, Span<byte> destination, out int written, bool final) =>
            encoder.Compress(source, destination, out _, out written, final), encoder.Flush);
    }
}
