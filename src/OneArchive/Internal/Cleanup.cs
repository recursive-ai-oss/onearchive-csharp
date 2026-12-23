using RecursiveAI.OneCompress;

namespace RecursiveAI.OneArchive.Internal;

/// <summary>How writers close the stream they write to.</summary>
internal static class Cleanup
{
    // After a failed write the caller already has, or is about to get, the exception that matters. Closing a compressor or a
    // file then often fails too, and in a using block that second error would replace the first, so it is dropped. A failed
    // compression job is not such an echo: it is the only report that the output is incomplete, so it is always thrown.
    public static void Close(Stream stream, bool failed)
    {
        try
        {
            stream.Dispose();
        }
        catch (Exception e) when (failed && !JobFailures.Contains(e))
        {
        }
    }

    public static async ValueTask CloseAsync(Stream stream, bool failed)
    {
        try
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (failed && !JobFailures.Contains(e))
        {
        }
    }
}
