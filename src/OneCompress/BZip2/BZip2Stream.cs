using System.Buffers;

namespace RecursiveAI.OneCompress.BZip2;

/// <summary>
/// A read-only stream that decompresses bzip2 data from another stream. Streams that follow each other in the input (as
/// <c>cat a.bz2 b.bz2</c> or a parallel compressor writes them) are decoded in a row, as the bzip2 tool does.
/// </summary>
/// <remarks>
/// <para>Input is read from the inner stream in chunks of <see cref="InputBufferSize"/> bytes into a pooled buffer. The stream reports
/// the end of the data only after a complete stream: an inner stream that ends inside a stream, or that is empty, raises
/// <see cref="CompressionFormatException"/> with <see cref="CompressionFormatException.IsTruncated"/> set. Bytes after the last stream that do
/// not start another one raise <see cref="CompressionFormatException"/> unless <see cref="BZip2DecompressionOptions.AllowTrailingData"/> is set.</para>
/// <para>Compressing (the constructor that takes <see cref="BZip2Options"/>): bytes written are collected into a block, which is sorted and written to the inner stream
/// when it is full or the stream is disposed, so output appears in steps of up to a block (about <c>level × 100 000</c> input bytes). <see cref="Flush()"/> passes on what is already coded
/// and does not end the block, because a bzip2 block cannot be ended early without changing the output; disposing finishes the stream. Output depends only on the bytes written and the level.</para>
/// </remarks>
public sealed class BZip2Stream : Stream, IPoolUser
{
    private PoolUse _pool;

    ref PoolUse IPoolUser.Pool => ref _pool;

    /// <summary>The size of the buffer that holds compressed bytes read from the inner stream.</summary>
    public const int InputBufferSize = 64 * 1024;

    private readonly Stream _inner;
    private readonly bool _leaveOpen;
    private readonly BZip2Decoder _decoder;
    private readonly BZip2DecompressionOptions _options;
    private readonly BZip2Encoder? _encoder;
    private byte[]? _input;
    private int _inputStart;
    private int _inputEnd;
    private bool _innerEnded;
    private long _padding;
    private bool _sawStream;
    private bool _finished;

    /// <summary>Creates a stream that decompresses <paramref name="stream"/>.</summary>
    /// <param name="stream">A readable stream of compressed data.</param>
    /// <param name="options">Limits and checks; <see langword="null"/> for the defaults.</param>
    /// <param name="leaveOpen">True to leave <paramref name="stream"/> open when this stream is disposed.</param>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be read.</exception>
    public BZip2Stream(Stream stream, BZip2DecompressionOptions? options = null, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead)
        {
            throw new ArgumentException("The stream must be readable.", nameof(stream));
        }

        _options = options ?? BZip2DecompressionOptions.Default;
        _decoder = new BZip2Decoder(_options);
        _inner = stream;
        _leaveOpen = leaveOpen;
        _input = ArrayPool<byte>.Shared.Rent(InputBufferSize);
    }

    /// <summary>Creates a stream that compresses to <paramref name="stream"/>.</summary>
    /// <param name="stream">A writable stream that receives the compressed data.</param>
    /// <param name="options">The level; <see langword="null"/> for <see cref="BZip2Options.Default"/>.</param>
    /// <param name="leaveOpen">True to leave <paramref name="stream"/> open when this stream is disposed.</param>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be written.</exception>
    public BZip2Stream(Stream stream, BZip2Options? options, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanWrite)
        {
            throw new ArgumentException("The stream must be writable.", nameof(stream));
        }

        _options = BZip2DecompressionOptions.Default;
        _decoder = new BZip2Decoder(_options);
        _encoder = new BZip2Encoder(options);
        _inner = stream;
        _leaveOpen = leaveOpen;
        _input = ArrayPool<byte>.Shared.Rent(InputBufferSize);
    }

    /// <summary>Set by the archive readers: zero bytes after the last stream are padding, not an error.</summary>
    internal bool AllowZeroPadding { get; init; }

    /// <inheritdoc />
    public override bool CanRead => _input is not null && _encoder is null;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => _input is not null && _encoder is not null;

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc />
    public override void Flush()
    {
        if (_encoder is null || _input is null || _finished)
        {
            return;
        }

        byte[] output = _input;
        using var hold = PoolUse.Hold(this);
        OperationStatus status;
        do
        {
            status = _encoder.Flush(output, out int written);
            _inner.Write(output, 0, written);
        }
        while (status == OperationStatus.DestinationTooSmall);
        _inner.Flush();
    }

    /// <inheritdoc cref="Flush()" />
    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        if (_encoder is null || _input is null || _finished)
        {
            return;
        }

        byte[] output = _input;
        using var hold = PoolUse.Hold(this);
        OperationStatus status;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            status = _encoder.Flush(output, out int written);
            await _inner.WriteAsync(output.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
        }
        while (status == OperationStatus.DestinationTooSmall);
        await _inner.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        Write(buffer.AsSpan(offset, count));
    }

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">The stream decompresses.</exception>
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        byte[] output = GetInput();
        using var hold = PoolUse.Hold(this);
        if (_encoder is null)
        {
            throw new NotSupportedException();
        }

        while (true)
        {
            OperationStatus status = _encoder.Compress(buffer, output, out int consumed, out int written);
            buffer = buffer[consumed..];
            if (written > 0)
            {
                _inner.Write(output, 0, written);
            }

            if (status != OperationStatus.DestinationTooSmall && buffer.IsEmpty)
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
    /// <exception cref="NotSupportedException">The stream decompresses.</exception>
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        byte[] output = GetInput();
        using var hold = PoolUse.Hold(this);
        if (_encoder is null)
        {
            throw new NotSupportedException();
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OperationStatus status = _encoder.Compress(buffer.Span, output, out int consumed, out int written);
            buffer = buffer[consumed..];
            if (written > 0)
            {
                await _inner.WriteAsync(output.AsMemory(0, written), cancellationToken).ConfigureAwait(false);
            }

            if (status != OperationStatus.DestinationTooSmall && buffer.IsEmpty)
            {
                return;
            }
        }
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    /// <inheritdoc />
    /// <exception cref="CompressionException">The data is invalid or exceeds a limit (see <see cref="BZip2Decoder.Decompress"/>).</exception>
    public override int Read(Span<byte> buffer)
    {
        byte[] input = GetInput();
        using var hold = PoolUse.Hold(this);
        if (_encoder is not null)
        {
            throw new NotSupportedException();
        }

        if (buffer.IsEmpty)
        {
            return 0;
        }

        while (true)
        {
            if (TryDecode(input, buffer, out int written))
            {
                return written;
            }

            int kept = KeepUnread(input);
            OnInputRead(kept, _inner.Read(input, kept, input.Length - kept));
        }
    }

    /// <inheritdoc />
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    /// <inheritdoc />
    /// <exception cref="CompressionException">The data is invalid or exceeds a limit (see <see cref="BZip2Decoder.Decompress"/>).</exception>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        byte[] input = GetInput();
        using var hold = PoolUse.Hold(this);
        if (_encoder is not null)
        {
            throw new NotSupportedException();
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty)
        {
            return 0;
        }

        while (true)
        {
            if (TryDecode(input, buffer.Span, out int written))
            {
                return written;
            }

            int kept = KeepUnread(input);
            OnInputRead(kept, await _inner.ReadAsync(input.AsMemory(kept), cancellationToken).ConfigureAwait(false));
        }
    }

    // Decodes what the buffered input allows. Returns false when more input is needed from the inner stream; true with
    // written == 0 means the end of the data.
    private bool TryDecode(byte[] input, Span<byte> buffer, out int written)
    {
        written = 0;
        while (true)
        {
            if (_finished)
            {
                return true;
            }

            // Allowed trailing bytes may arrive in a later read than the end of the stream, and are judged the same way.
            if (_options.AllowTrailingData && _sawStream && _padding == 0 && _inputStart < _inputEnd && _decoder.IsAtFrameBoundary)
            {
                ReadOnlySpan<byte> rest = input.AsSpan(_inputStart, _inputEnd - _inputStart);
                if (!BZip2.MoreStreams(rest, _options))
                {
                    _finished = true;
                    return true;
                }

                // "B" or "BZ" can start another stream or other data: the bytes after it, or the end, tell.
                if (rest.Length < 3 && !_innerEnded)
                {
                    return written > 0;
                }
            }

            if (_padding > 0 || (AllowZeroPadding && _sawStream && _inputStart < _inputEnd && input[_inputStart] == 0 && _decoder.IsAtFrameBoundary))
            {
                _padding = ZeroPadding.Skip(input.AsSpan(_inputStart, _inputEnd - _inputStart), _padding, "bzip2", _decoder.TotalConsumed);
                _inputStart = _inputEnd;
                return written > 0 || _innerEnded;
            }

            if (_innerEnded && _inputStart == _inputEnd && _decoder.IsAtFrameBoundary)
            {
                if (!_sawStream)
                {
                    throw new CompressionFormatException("bzip2", 0, "a bzip2 stream", isTruncated: true);
                }

                return true;
            }

            OperationStatus status = _decoder.Decompress(input.AsSpan(_inputStart, _inputEnd - _inputStart), buffer[written..], out int consumed, out int w);
            _inputStart += consumed;
            written += w;
            if (status == OperationStatus.Done)
            {
                _sawStream = true;
                if (_inputStart < _inputEnd && !BZip2.MoreStreams(input.AsSpan(_inputStart, _inputEnd - _inputStart), _options))
                {
                    _finished = true;
                    return true;
                }
            }

            if (written > 0 && (status == OperationStatus.DestinationTooSmall || written == buffer.Length))
            {
                return true;
            }

            switch (status)
            {
                case OperationStatus.NeedMoreData:
                    if (_innerEnded)
                    {
                        _decoder.ThrowIfIncomplete();
                        if (written > 0)
                        {
                            return true;
                        }

                        continue;
                    }

                    return written > 0;
                case OperationStatus.DestinationTooSmall:
                    return true;
                default: // Done: the next stream, or the end
                    if (written > 0 && _inputStart == _inputEnd)
                    {
                        return true;
                    }

                    break;
            }
        }
    }

    // Moves input the decoder has not taken (at most the two bytes above) to the front, so the next read goes behind it.
    private int KeepUnread(byte[] input)
    {
        int kept = _inputEnd - _inputStart;
        input.AsSpan(_inputStart, kept).CopyTo(input);
        return kept;
    }

    private void OnInputRead(int kept, int read)
    {
        _inputStart = 0;
        _inputEnd = kept + read;
        if (read == 0)
        {
            _innerEnded = true;
        }
    }

    private byte[] GetInput()
    {
        ObjectDisposedException.ThrowIf(_input is null, this);
        return _input;
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && _input is not null)
        {
            bool alone = _pool.Retire();
            try
            {
                if (alone)
                {
                    FinishEncoding();
                }
            }
            finally
            {
                if (PoolUse.Drop(ref _input, alone) && !_leaveOpen)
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
        if (_input is not null)
        {
            bool alone = _pool.Retire();
            try
            {
                if (alone)
                {
                    await FinishEncodingAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                if (PoolUse.Drop(ref _input, alone) && !_leaveOpen)
                {
                    await _inner.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }

    // Compressing: end the stream (the last block, the end marker) and pass it on.
    private void FinishEncoding()
    {
        if (_encoder is null || _input is null || _finished)
        {
            return;
        }

        _finished = true;
        byte[] output = _input!;
        OperationStatus status;
        do
        {
            status = _encoder.Compress(default, output, out _, out int written, isFinalBlock: true);
            _inner.Write(output, 0, written);
        }
        while (status == OperationStatus.DestinationTooSmall);
    }

    private async ValueTask FinishEncodingAsync()
    {
        if (_encoder is null || _input is null || _finished)
        {
            return;
        }

        _finished = true;
        byte[] output = _input!;
        OperationStatus status;
        do
        {
            status = _encoder.Compress(default, output, out _, out int written, isFinalBlock: true);
            await _inner.WriteAsync(output.AsMemory(0, written)).ConfigureAwait(false);
        }
        while (status == OperationStatus.DestinationTooSmall);
    }
}
