namespace RecursiveAI.OneCompress.Tests;

/// <summary>What a decompression stream makes of an input must not depend on how the input arrives.</summary>
internal static class StreamSplit
{
    /// <summary>
    /// Reads <paramref name="file"/> whole, then split in two at every position and one byte at a time, and requires the same
    /// output or the same error every time, with both a small and a large read buffer and through both read paths.
    /// Returns that outcome: the output in hex, or the error.
    /// </summary>
    public static string Outcome(Func<Stream, Stream> open, byte[] file)
    {
        string whole = Read(open, new Chunks(file, file.Length, file.Length), 4096, false);
        for (int split = 0; split <= file.Length; split++)
        {
            foreach (int size in new[] { 1, 4096 })
            {
                foreach (bool async in new[] { false, true })
                {
                    string got = Read(open, new Chunks(file, split, file.Length), size, async);
                    Assert.True(whole == got, $"split at {split} of {file.Length}, reads of {size}, async {async}: {got}; whole: {whole}");
                }
            }
        }

        Assert.Equal(whole, Read(open, new Chunks(file, 1, 1), 4096, false));
        return whole;
    }

    private static string Read(Func<Stream, Stream> open, Stream source, int size, bool async)
    {
        var output = new MemoryStream();
        var buffer = new byte[size];
        try
        {
            using Stream stream = open(source);
            while (true)
            {
                int n = async ? stream.ReadAsync(buffer.AsMemory()).AsTask().GetAwaiter().GetResult() : stream.Read(buffer);
                if (n == 0)
                {
                    return Convert.ToHexString(output.ToArray());
                }

                output.Write(buffer, 0, n);
            }
        }
        catch (CompressionException e)
        {
            return e.GetType().Name + ": " + e.Message;
        }
    }

    // Hands out at most `first` bytes before the split, then at most `later` bytes a read.
    private sealed class Chunks(byte[] data, int first, int later) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int limit = _position < first ? first - _position : later;
            int n = Math.Min(Math.Min(count, limit), data.Length - _position);
            data.AsSpan(_position, n).CopyTo(buffer.AsSpan(offset));
            _position += n;
            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
