namespace RecursiveAI.OneArchive.Internal;

/// <summary>
/// One array a reader keeps between entries, so that entries read one after another can decode in the same memory instead of each
/// allocating its own. An array is out of here while a decoder has it, so no two decoders ever share one, and a decoder gives it back
/// only zeroed.
/// </summary>
internal sealed class SpareMemory
{
    private byte[]? _spare;

    /// <summary>
    /// Returns a zeroed array of at least <paramref name="length"/> bytes. When the spare one is too small, the new one is also at least
    /// twice its length (up to <paramref name="maxLength"/>), so that a run of slowly growing requests does not allocate each time.
    /// </summary>
    public byte[] Take(int length, long maxLength)
    {
        byte[]? spare = Interlocked.Exchange(ref _spare, null);
        if (spare is null)
        {
            return new byte[length];
        }

        return spare.Length >= length ? spare : new byte[(int)Math.Max(length, Math.Min(2L * spare.Length, maxLength))];
    }

    /// <summary>Keeps <paramref name="memory"/>, which must be zeroed, unless a larger one is already kept.</summary>
    public void Give(byte[] memory)
    {
        byte[]? kept = Volatile.Read(ref _spare);
        while (kept is null || kept.Length < memory.Length)
        {
            byte[]? found = Interlocked.CompareExchange(ref _spare, memory, kept);
            if (found == kept)
            {
                return;
            }

            kept = found;
        }
    }
}
