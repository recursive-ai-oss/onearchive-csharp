using System.Buffers;

namespace RecursiveAI.OneCompress.Deflate;

/// <summary>
/// A write-only stream that compresses what is written to it as raw Deflate, zlib or gzip and passes the result to another stream.
/// Disposing the stream finishes the compressed stream (final block and trailer).
/// </summary>
/// <remarks>
/// <para>Compressed bytes reach the inner stream when the encoder has a block ready, on <see cref="Flush()"/> and on disposal.
/// <see cref="Flush()"/> is a sync flush (see <see cref="DeflateFlush.Sync"/>), like the BCL's streams, so calling it often costs ratio;
/// <see cref="Flush(DeflateFlush)"/> chooses the mode.</para>
/// <para>The output is the same as <see cref="DeflateEncoder"/> gives for the same writes and flushes.</para>
/// </remarks>
public sealed class DeflateEncoderStream : Stream, IPoolUser
{
    private PoolUse _pool;

    ref PoolUse IPoolUser.Pool => ref _pool;

    private const int OutputBufferSize = 64 * 1024;

    private readonly Stream _inner;
    private readonly bool _leaveOpen;
    private readonly DeflateEncoder _encoder;
    private byte[]? _output;
    private bool _finished;

    /// <summary>Creates a stream that compresses into <paramref name="stream"/>.</summary>
    /// <param name="stream">A writable stream that receives the compressed bytes.</param>
    /// <param name="format">The wrapper to write.</param>
    /// <param name="options">The level, strategy, dictionary and gzip header fields; <see langword="null"/> for the defaults.</param>
    /// <param name="leaveOpen">True to leave <paramref name="stream"/> open when this stream is disposed.</param>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be written, or an option is invalid.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="format"/> or an option is out of range.</exception>
    public DeflateEncoderStream(Stream stream, DeflateFormat format, DeflateOptions? options = null, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanWrite)
        {
            throw new ArgumentException("The stream must be writable.", nameof(stream));
        }

        _encoder = new DeflateEncoder(format, options);
        _inner = stream;
        _leaveOpen = leaveOpen;
        _output = ArrayPool<byte>.Shared.Rent(OutputBufferSize);
    }

    // Writes through an encoder the caller owns and reuses: it is reset here, and left alone (not finished again) when the stream is
    // disposed. Resetting restores the state a new encoder has, so the output is the same as with a fresh one.
    internal DeflateEncoderStream(Stream stream, DeflateEncoder encoder, bool leaveOpen)
    {
        encoder.Reset();
        _encoder = encoder;
        _inner = stream;
        _leaveOpen = leaveOpen;
        _output = ArrayPool<byte>.Shared.Rent(OutputBufferSize);
    }

    /// <inheritdoc />
    public override bool CanRead => false;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => _output is not null;

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        Write(buffer.AsSpan(offset, count));
    }

    /// <inheritdoc />
    /// <exception cref="ObjectDisposedException">The stream is disposed.</exception>
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        byte[] output = GetOutput();
        using var hold = PoolUse.Hold(this);
        while (true)
        {
            OperationStatus status = _encoder.Compress(buffer, output, out int consumed, out int written, DeflateFlush.None);
            if (written > 0)
            {
                _inner.Write(output, 0, written);
            }

            buffer = buffer.Slice(consumed);
            if (buffer.IsEmpty && status != OperationStatus.DestinationTooSmall)
            {
                return;
            }
        }
    }

    /// <inheritdoc />
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    /// <inheritdoc />
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[] output = GetOutput();
        using var hold = PoolUse.Hold(this);
        while (true)
        {
            OperationStatus status = _encoder.Compress(buffer.Span, output, out int consumed, out int written, DeflateFlush.None);
            if (written > 0)
            {
                await _inner.WriteAsync(output.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
            }

            buffer = buffer.Slice(consumed);
            if (buffer.IsEmpty && status != OperationStatus.DestinationTooSmall)
            {
                return;
            }
        }
    }

    /// <summary>Writes out everything given so far and flushes the inner stream, as <see cref="Flush(DeflateFlush)"/> with <see cref="DeflateFlush.Sync"/>.</summary>
    public override void Flush() => Flush(DeflateFlush.Sync);

    /// <summary>Forces out what was written so far.</summary>
    /// <param name="mode">How much to force; <see cref="DeflateFlush.None"/> only flushes the inner stream, and <see cref="DeflateFlush.Finish"/> ends the compressed stream (the stream then takes no more writes).</param>
    /// <exception cref="ObjectDisposedException">The stream is disposed.</exception>
    public void Flush(DeflateFlush mode)
    {
        byte[]? output = _output;
        if (output is null)
        {
            return;
        }

        using var hold = PoolUse.Hold(this);
        FlushCore(mode, output);
    }

    private void FlushCore(DeflateFlush mode, byte[] output)
    {
        if (mode != DeflateFlush.None && !_finished)
        {
            while (true)
            {
                OperationStatus status = _encoder.Compress([], output, out _, out int written, mode);
                if (written > 0)
                {
                    _inner.Write(output, 0, written);
                }

                if (status == OperationStatus.Done)
                {
                    break;
                }
            }

            _finished = mode == DeflateFlush.Finish;
        }

        _inner.Flush();
    }

    /// <inheritdoc />
    public override Task FlushAsync(CancellationToken cancellationToken) => FlushAsync(DeflateFlush.Sync, cancellationToken);

    /// <summary>Forces out what was written so far (see <see cref="Flush(DeflateFlush)"/>).</summary>
    /// <param name="mode">How much to force.</param>
    /// <param name="cancellationToken">A token that cancels the write to the inner stream.</param>
    /// <returns>A task that completes when the data reached the inner stream.</returns>
    public Task FlushAsync(DeflateFlush mode, CancellationToken cancellationToken)
    {
        byte[]? output = _output;
        return output is null ? Task.CompletedTask : FlushCoreAsync(mode, output, hold: true, cancellationToken);
    }

    // Disposal calls this without a hold: it has already retired the buffer.
    private async Task FlushCoreAsync(DeflateFlush mode, byte[] output, bool hold, CancellationToken cancellationToken)
    {
        using var call = hold ? PoolUse.Hold(this) : default;
        if (mode != DeflateFlush.None && !_finished)
        {
            while (true)
            {
                OperationStatus status = _encoder.Compress([], output, out _, out int written, mode);
                if (written > 0)
                {
                    await _inner.WriteAsync(output.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
                }

                if (status == OperationStatus.Done)
                {
                    break;
                }
            }

            _finished = mode == DeflateFlush.Finish;
        }

        await _inner.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && _output is { } output)
        {
            bool alone = _pool.Retire();
            try
            {
                if (alone)
                {
                    FlushCore(DeflateFlush.Finish, output);
                }
            }
            finally
            {
                PoolUse.Drop(ref _output, alone);
                if (!_leaveOpen)
                {
                    _inner.Dispose();
                }
            }
        }

        base.Dispose(disposing);
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        if (_output is { } output)
        {
            bool alone = _pool.Retire();
            try
            {
                if (alone)
                {
                    await FlushCoreAsync(DeflateFlush.Finish, output, hold: false, CancellationToken.None).ConfigureAwait(false);
                }
            }
            finally
            {
                PoolUse.Drop(ref _output, alone);
                if (!_leaveOpen)
                {
                    await _inner.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }

    private byte[] GetOutput()
    {
        ObjectDisposedException.ThrowIf(_output is null, this);
        if (_finished)
        {
            throw new InvalidOperationException("The compressed stream was finished by Flush(DeflateFlush.Finish).");
        }

        return _output;
    }
}
