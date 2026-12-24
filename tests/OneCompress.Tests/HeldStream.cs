using System.Buffers;
using System.Runtime.InteropServices;

namespace RecursiveAI.OneCompress.Tests;

/// <summary>An inner stream whose calls stay pending until released, and which remembers the array it was given.</summary>
internal sealed class HeldStream : Stream
{
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ManualResetEventSlim _entered = new();
    private byte[]? _seen;

    public bool Hold { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether the first synchronous call blocks too.</summary>
    public bool BlockCalls { get; set; }

    public int Writes { get; private set; }

    public override bool CanRead => true;

    public override bool CanWrite => true;

    public override bool CanSeek => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public void Release() => _release.TrySetResult();

    public void WaitForCall() => Assert.True(_entered.Wait(TimeSpan.FromSeconds(30)));

    // The pool hands an array back to the thread that returned it, so renting here shows whether it was returned.
    public void AssertNotInPool()
    {
        Assert.NotNull(_seen);
        byte[] rented = ArrayPool<byte>.Shared.Rent(_seen.Length);
        Assert.NotSame(_seen, rented);
        ArrayPool<byte>.Shared.Return(rented);
    }

    public void AssertInPool()
    {
        Assert.NotNull(_seen);
        byte[] rented = ArrayPool<byte>.Shared.Rent(_seen.Length);
        Assert.Same(_seen, rented);
        ArrayPool<byte>.Shared.Return(rented);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Seen(buffer);
        if (Hold)
        {
            await _release.Task;
        }

        return 0;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        _seen = buffer;
        Block();
        return 0;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Seen(buffer);
        Writes++;
        if (Hold)
        {
            await _release.Task;
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        _seen = buffer;
        Writes++;
        Block();
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    private void Seen(ReadOnlyMemory<byte> buffer)
    {
        Assert.True(MemoryMarshal.TryGetArray(buffer, out ArraySegment<byte> segment));
        _seen = segment.Array;
    }

    private void Block()
    {
        if (BlockCalls && !_entered.IsSet)
        {
            _entered.Set();
            _release.Task.Wait();
        }
    }
}
