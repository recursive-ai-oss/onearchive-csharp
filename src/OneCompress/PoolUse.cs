using System.Buffers;

namespace RecursiveAI.OneCompress;

/// <summary>
/// Tracks the calls that are using an object's pooled buffers. A call that is still running when the object is disposed (an
/// asynchronous read or write that has not completed, or a call on another thread) goes on using them, so they must not go back to
/// the pool, where someone else would get them: they are left to the garbage collector. A mutable field; never readonly.
/// </summary>
internal struct PoolUse
{
    private const int Retired = int.MinValue;
    private int _state;

    /// <summary>Marks a call on <paramref name="owner"/> as running until the returned value is disposed.</summary>
    /// <exception cref="ObjectDisposedException">The owner was disposed.</exception>
    public static Call<T> Hold<T>(T owner)
        where T : class, IPoolUser
    {
        if (Interlocked.Increment(ref owner.Pool._state) < 0)
        {
            Interlocked.Decrement(ref owner.Pool._state);
            throw new ObjectDisposedException(owner.GetType().FullName);
        }

        return new Call<T>(owner);
    }

    /// <summary>
    /// Refuses further calls. True when no call is running and this is the first time: the caller then has the buffers to itself,
    /// may finish what is in them and may return them to the pool.
    /// </summary>
    public bool Retire()
    {
        if (Interlocked.CompareExchange(ref _state, Retired, 0) == 0)
        {
            return true;
        }

        Interlocked.Or(ref _state, Retired);
        return false;
    }

    /// <summary>Clears <paramref name="buffer"/>, returning it to the pool only if <paramref name="alone"/> says nobody else has it.</summary>
    /// <returns>True when there was a buffer to clear.</returns>
    public static bool Drop(ref byte[]? buffer, bool alone)
    {
        byte[]? taken = Interlocked.Exchange(ref buffer, null);
        if (taken is null)
        {
            return false;
        }

        if (alone)
        {
            ArrayPool<byte>.Shared.Return(taken);
        }

        return true;
    }

    /// <summary>One running call.</summary>
    public readonly struct Call<T>(T owner) : IDisposable
        where T : class, IPoolUser
    {
        // The default value holds nothing.
        public void Dispose()
        {
            if (owner is not null)
            {
                Interlocked.Decrement(ref owner.Pool._state);
            }
        }
    }
}

/// <summary>An object that rents buffers from the pool and returns them when it is disposed.</summary>
internal interface IPoolUser
{
    ref PoolUse Pool { get; }
}
