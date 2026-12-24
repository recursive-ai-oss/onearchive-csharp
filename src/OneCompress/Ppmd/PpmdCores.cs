using System.Buffers;

namespace RecursiveAI.OneCompress.Ppmd;

/// <summary>The span-driven encoder loop shared by both variants.</summary>
internal sealed class PpmdEncoderCore
{
    private readonly IPpmdModel _model;
    private readonly bool _endMarker;
    private bool _started;
    private bool _finished;

    internal PpmdEncoderCore(IPpmdModel model, bool endMarker)
    {
        _model = model;
        _endMarker = endMarker;
    }

    /// <summary>Gets a value indicating whether the stream has been finished (the final block was fully written).</summary>
    internal bool IsFinished => _finished;

    private const int MaxPendingOutput = 4096;

    private bool Drain(Span<byte> destination, ref int written)
    {
        ReadOnlySpan<byte> pending = _model.PendingOutput;
        int n = Math.Min(pending.Length, destination.Length - written);
        pending[..n].CopyTo(destination[written..]);
        written += n;
        _model.ConsumeOutput(n);
        return n == pending.Length;
    }

    internal OperationStatus Compress(ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written, bool isFinalBlock)
    {
        consumed = 0;
        written = 0;
        if (_finished)
        {
            return Drain(destination, ref written) ? OperationStatus.Done : OperationStatus.DestinationTooSmall;
        }

        if (!_started)
        {
            _model.StartEncoding();
            _started = true;
        }

        while (true)
        {
            if (!Drain(destination, ref written))
            {
                return OperationStatus.DestinationTooSmall;
            }

            if (consumed == source.Length)
            {
                break;
            }

            // A run of symbols between drains: one call per chunk instead of three interface calls per byte.
            consumed += _model.EncodeBlock(source[consumed..], MaxPendingOutput);
        }

        if (!isFinalBlock)
        {
            return OperationStatus.Done;
        }

        if (_endMarker)
        {
            _model.EncodeSymbol(-1);
        }

        _model.FinishEncoding();
        _finished = true;
        return Drain(destination, ref written) ? OperationStatus.Done : OperationStatus.DestinationTooSmall;
    }
}

/// <summary>The span-driven decoder loop shared by both variants.</summary>
internal sealed class PpmdDecoderCore
{
    private readonly IPpmdModel _model;
    private readonly string _format;
    private readonly int _headerLength;
    private readonly long _outputSize;
    private readonly long _maxOutputSize;
    private bool _started;
    private bool _done;
    private bool _markerRead;
    // Who may touch the model. It reads its memory without bounds checks and relies on that memory being as it left it, so it must
    // not be entered twice at once, after its memory was given away, or after a call that stopped in the middle of a symbol.
    private const int Idle = 0;
    private const int InCall = 1;
    private const int Released = 2;
    private const int Failed = 3;
    private int _use;
    private Action<byte[]>? _giveBack;
    private long _inputOffset;
    private long _produced;

    internal PpmdDecoderCore(IPpmdModel model, string format, int headerLength, long outputSize, long maxOutputSize)
    {
        _model = model;
        _format = format;
        _headerLength = headerLength;
        _outputSize = outputSize;
        _maxOutputSize = maxOutputSize;
    }

    internal long TotalProduced => _produced;

    /// <summary>Asks for the model's memory to be handed to <paramref name="giveBack"/> on <see cref="Release"/>.</summary>
    internal void ReturnMemoryTo(Action<byte[]> giveBack) => _giveBack = giveBack;

    /// <summary>
    /// Ends the use of the model: its memory, zeroed, goes to whoever asked for it, once. Afterwards a stream that had reached its end
    /// still says so; anything that would need the model throws. Does nothing when nobody asked.
    /// </summary>
    internal void Release()
    {
        // A call still running on another thread keeps the model: its memory is then left to the garbage collector.
        if (_giveBack is { } giveBack
            && (Interlocked.CompareExchange(ref _use, Released, Idle) == Idle || Interlocked.CompareExchange(ref _use, Released, Failed) == Failed))
        {
            _giveBack = null;
            giveBack(_model.DetachMemory());
        }
    }

    private void Enter()
    {
        switch (Interlocked.CompareExchange(ref _use, InCall, Idle))
        {
            case Idle:
                return;
            case Released:
                throw new ObjectDisposedException(GetType().FullName);
            case Failed:
                throw new CompressionFormatException(_format, _inputOffset, "no more calls after decoding failed");
            default:
                throw new InvalidOperationException("The decoder is in use by another call.");
        }
    }

    /// <summary>Reads the end marker that follows the last byte of a stream whose size was given. Call it after <see cref="Decompress"/> reported Done.</summary>
    internal OperationStatus ReadEndMarker(ReadOnlySpan<byte> source, out int consumed)
    {
        consumed = 0;
        if (!_done)
        {
            throw new InvalidOperationException("The end marker follows the last byte of output.");
        }

        if (_markerRead)
        {
            return OperationStatus.Done;
        }

        Enter();
        int after = Failed;
        try
        {
            OperationStatus status = ReadEndMarkerCore(source, out consumed);
            after = status == OperationStatus.InvalidData ? Failed : Idle;
            return status;
        }
        finally
        {
            Volatile.Write(ref _use, after);
        }
    }

    private OperationStatus ReadEndMarkerCore(ReadOnlySpan<byte> source, out int consumed)
    {
        consumed = 0;
        int pos = 0;
        int sym = _model.DecodeSymbol(source, ref pos);
        if (sym == -3)
        {
            return OperationStatus.NeedMoreData;
        }

        if (sym != -1)
        {
            return OperationStatus.InvalidData;
        }

        _markerRead = true;
        consumed = pos;
        _inputOffset += pos;
        return OperationStatus.Done;
    }

    internal bool IsDone => _done;

    internal OperationStatus Decompress(ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written, bool isFinalBlock)
    {
        consumed = 0;
        written = 0;
        if (_done)
        {
            return OperationStatus.Done;
        }

        Enter();
        int after = Failed;
        try
        {
            OperationStatus status = DecompressCore(source, destination, out consumed, out written, isFinalBlock);
            after = Idle;
            return status;
        }
        finally
        {
            Volatile.Write(ref _use, after);
        }
    }

    private OperationStatus DecompressCore(ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written, bool isFinalBlock)
    {
        consumed = 0;
        written = 0;
        int pos = 0;
        if (!_started)
        {
            if (source.Length < _headerLength)
            {
                if (isFinalBlock)
                {
                    throw new CompressionFormatException(_format, _inputOffset + source.Length, "the range coder header", isTruncated: true);
                }

                return OperationStatus.NeedMoreData;
            }

            if (!_model.StartDecoding(source, ref pos))
            {
                throw new CompressionFormatException(_format, _inputOffset, "a valid range coder header");
            }

            _started = true;
        }

        OperationStatus status;
        while (true)
        {
            if (_outputSize >= 0 && _produced >= _outputSize)
            {
                _done = true;
                status = OperationStatus.Done;
                break;
            }

            // At the limit, with no size to stop at, the end marker may still follow: the output is then complete, not too large.
            if (_outputSize < 0 && _produced >= _maxOutputSize)
            {
                int next = _model.DecodeSymbol(source, ref pos);
                if (next == -3)
                {
                    if (isFinalBlock)
                    {
                        throw new CompressionFormatException(_format, _inputOffset + source.Length, "more compressed data", isTruncated: true);
                    }

                    status = OperationStatus.NeedMoreData;
                    break;
                }

                if (next == -2)
                {
                    throw new CompressionFormatException(_format, _inputOffset + pos, "a symbol that fits the model's frequency table");
                }

                if (next != -1)
                {
                    throw new CompressionLimitException(_format, "MaxOutputSize", _maxOutputSize, _produced + 1);
                }

                _done = true;
                status = OperationStatus.Done;
                break;
            }

            if (written == destination.Length)
            {
                status = OperationStatus.DestinationTooSmall;
                break;
            }

            if (_produced >= _maxOutputSize)
            {
                throw new CompressionLimitException(_format, "MaxOutputSize", _maxOutputSize, _produced + 1);
            }

            long room = destination.Length - written;
            if (_outputSize >= 0)
            {
                room = Math.Min(room, _outputSize - _produced);
            }

            room = Math.Min(room, _maxOutputSize - _produced);
            int sym = _model.DecodeBlock(source, ref pos, destination.Slice(written, (int)room), out int n);
            written += n;
            _produced += n;
            if (sym == 0)
            {
                continue;
            }

            if (sym == -3)
            {
                // The model is unchanged and pos is where the symbol began: the caller presents these bytes again with more after them.
                if (isFinalBlock)
                {
                    throw new CompressionFormatException(_format, _inputOffset + source.Length, "more compressed data", isTruncated: true);
                }

                status = OperationStatus.NeedMoreData;
                break;
            }

            long at = _inputOffset + pos;
            if (sym == -2)
            {
                throw new CompressionFormatException(_format, at, "a symbol that fits the model's frequency table");
            }

            if (_outputSize >= 0)
            {
                throw new CompressionFormatException(_format, at, $"{_outputSize} decoded bytes but the end marker came after {_produced}");
            }

            _done = true;
            status = OperationStatus.Done;
            break;
        }

        consumed = pos;
        _inputOffset += pos;
        return status;
    }
}
