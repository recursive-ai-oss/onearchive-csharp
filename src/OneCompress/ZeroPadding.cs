namespace RecursiveAI.OneCompress;

/// <summary>
/// Zero bytes after the last member, frame or stream, as archivers leave when they pad piped output to a whole record. gzip
/// accepts them always; the other decompression streams refuse them unless their internal AllowZeroPadding is set, which the
/// archive readers do.
/// </summary>
internal static class ZeroPadding
{
    /// <summary>Checks that <paramref name="rest"/> is all zero and returns the number of padding bytes seen so far.</summary>
    public static long Skip(ReadOnlySpan<byte> rest, long skipped, string format, long dataLength)
    {
        int at = rest.IndexOfAnyExcept((byte)0);
        if (at >= 0)
        {
            throw new CompressionFormatException(format, dataLength + skipped + at, "only zero bytes after the zero padding that follows the data");
        }

        return skipped + rest.Length;
    }
}
