namespace RecursiveAI.OneCompress;

/// <summary>
/// Keeps a second thread out of a decoder while a call is running. A decoder is for one thread at a time, and several of them
/// read and write memory without bounds checks on positions they trust their own fields for, so a second call is refused.
/// A mutable field of the decoder; never readonly.
/// </summary>
internal struct DecoderGuard
{
    private int _held;

    public void Enter()
    {
        if (Interlocked.CompareExchange(ref _held, 1, 0) != 0)
        {
            throw new InvalidOperationException("The decoder is in use by another call.");
        }
    }

    public void Exit() => Volatile.Write(ref _held, 0);
}
