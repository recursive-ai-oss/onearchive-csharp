namespace RecursiveAI.OneArchive.Internal;

/// <summary>
/// Arrays a reader keeps between entries, so that entries read one after another can decode in the same memory instead of each
/// allocating its own. An array is out of here while a decoder has it, so no two decoders ever share one, and a decoder gives it back
/// ready for the next one (PPMd: zeroed). It keeps at most <paramref name="capacity"/> arrays: the most that one entry's decoders
/// can hold at once.
/// </summary>
internal sealed class SpareMemory(int capacity = 1)
{
    private readonly List<byte[]> _spares = [];

    /// <summary>
    /// Returns the smallest kept array of at least <paramref name="length"/> bytes, or a new, zeroed one. A new array that replaces a
    /// kept one that was too small is also at least twice that one's length (up to <paramref name="maxLength"/>), so that a run of
    /// slowly growing requests does not allocate each time.
    /// </summary>
    public byte[] Take(int length, long maxLength)
    {
        byte[]? outgrown = null;
        lock (_spares)
        {
            int fit = -1;
            int small = -1;
            for (int i = 0; i < _spares.Count; i++)
            {
                int has = _spares[i].Length;
                if (has >= length)
                {
                    fit = fit < 0 || has < _spares[fit].Length ? i : fit;
                }
                else
                {
                    small = small < 0 || has > _spares[small].Length ? i : small;
                }
            }

            if (fit >= 0)
            {
                return Remove(fit);
            }

            if (small >= 0)
            {
                outgrown = Remove(small);
            }
        }

        return new byte[outgrown is null ? length : (int)Math.Max(length, Math.Min(2L * outgrown.Length, maxLength))];
    }

    /// <summary>Keeps <paramref name="memory"/>. When full, the smallest of the kept arrays and this one is let go.</summary>
    public void Give(byte[] memory)
    {
        lock (_spares)
        {
            if (_spares.Count < capacity)
            {
                _spares.Add(memory);
                return;
            }

            int smallest = 0;
            for (int i = 1; i < _spares.Count; i++)
            {
                smallest = _spares[i].Length < _spares[smallest].Length ? i : smallest;
            }

            if (_spares.Count > 0 && _spares[smallest].Length < memory.Length)
            {
                _spares[smallest] = memory;
            }
        }
    }

    private byte[] Remove(int i)
    {
        byte[] found = _spares[i];
        _spares.RemoveAt(i);
        return found;
    }
}
