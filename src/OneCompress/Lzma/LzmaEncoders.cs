using System.Buffers;

namespace RecursiveAI.OneCompress.Lzma;

/// <summary>
/// Compresses data to a raw LZMA2 stream (the form stored inside xz, 7z and zip): chunks that end with a zero control byte, without
/// any header. The container needs <see cref="DictionaryProperty"/>.
/// </summary>
/// <remarks>
/// <para>Shaped like <c>BrotliEncoder</c>: call <see cref="Compress"/> with the input and a destination until it returns
/// <see cref="OperationStatus.Done"/>; pass <c>isFinalBlock</c> with the last input. <see cref="Flush"/> ends the current chunk so a
/// decoder can read everything given so far; it costs ratio. An instance holds the window and match finder (several times the dictionary
/// size) and is reused with <see cref="Reset"/>. It is not thread-safe.</para>
/// <para>Output depends only on the input, the options and where flushes fall.</para>
/// </remarks>
public sealed class Lzma2Encoder : IQueuedEncoder
{
    private readonly OutputQueue _queue = new();
    private readonly LzmaEncoderSettings _settings;
    private readonly long _inputLength;
    private readonly int _jobSize;
    private readonly int _overlap;
    private readonly JobHistory _history;
    private readonly ParallelJobs<Lzma2JobWorker>? _jobs;
    private Lzma2Chunker? _chunker;
    private int _jobFill;
    private bool _jobEnded;
    private bool _abandoned;
    private bool _finished;

    OutputQueue IQueuedEncoder.Queue => _queue;

    bool IQueuedEncoder.IsDone => _finished;

    /// <summary>Creates an encoder.</summary>
    /// <param name="options">The options; <see langword="null"/> for the defaults. <c>Lc + Lp</c> must be at most 4.
    /// With <see cref="LzmaOptions.Workers"/> other than 1, or <see cref="LzmaOptions.JobSize"/> set, the input is cut into jobs
    /// that the threads compress; the output is the same for every such number of threads and every way of splitting the input
    /// into calls.</param>
    /// <param name="inputLength">The total input length when known, or -1. It only sizes memory.</param>
    /// <exception cref="ArgumentOutOfRangeException">An option is out of range.</exception>
    public Lzma2Encoder(LzmaOptions? options = null, long inputLength = -1)
    {
        options ??= LzmaOptions.Default;
        _settings = options.Resolve();
        _inputLength = inputLength;
        _jobSize = LzmaJobs.ResolveSize(options.JobSize, options.Workers, _settings.DictionarySize, nameof(LzmaOptions.JobSize), nameof(LzmaOptions.Workers));
        DictionaryProperty = Lzma2Chunker.GetDictionaryProperty(_settings.DictionarySize);
        _overlap = LzmaJobs.Overlap(_jobSize, _settings.DictionarySize);
        _history = new JobHistory(_overlap);
        int threads = _jobSize == 0 ? 1 : LzmaJobs.Threads(options.Workers, _jobSize, _settings, _overlap);
        if (threads > 1)
        {
            if (_settings.Lc + _settings.Lp > 4)
            {
                throw new ArgumentOutOfRangeException(nameof(options), "LZMA2 requires lc + lp to be at most 4.");
            }

            _jobs = new ParallelJobs<Lzma2JobWorker>(
                _jobSize, threads, length => new Lzma2JobWorker(NewChunker(length)), w => _queue.Write(w.Output.Pending), options.JobStarting, _overlap);
        }
        else
        {
            _chunker = NewChunker((int)Math.Min((long)_jobSize + _overlap, int.MaxValue));
        }
    }

    /// <summary>Gets the dictionary size byte for the container.</summary>
    public byte DictionaryProperty { get; }

    /// <summary>Gets the chunker, for callers that compose the raw parts themselves.</summary>
    /// <exception cref="InvalidOperationException">The encoder compresses jobs on several threads, so it has no single chunker.</exception>
    public Lzma2Chunker Chunker => _chunker ?? throw new InvalidOperationException("The encoder compresses jobs on several threads and has no single chunker.");

    internal ParallelJobs<Lzma2JobWorker>? Jobs => _jobs;

    internal int QueuedBytes => _queue.Count;

    bool IQueuedEncoder.IsFailureReported => _jobs?.FailureReported ?? false;

    // A chunker for one stream, or for jobs of up to jobLength bytes. A job's dictionary never reaches past the job and its
    // overlap.
    private Lzma2Chunker NewChunker(int jobLength)
    {
        long hint = _inputLength;
        long unit = (long)_jobSize + _overlap;
        if (_jobSize > 0)
        {
            // The window has to take the overlap even if the announced length is too small.
            hint = hint < 0 ? jobLength : Math.Max(Math.Min(hint, unit), _overlap);
        }

        return new Lzma2Chunker(_settings, hint, unit);
    }

    // Stops jobs on other threads and drops what has not been written; later input is ignored.
    internal void Abandon()
    {
        if (_jobs is not null)
        {
            _abandoned = true;
            _jobs.Abandon();
            _queue.Clear();
        }
    }

    void IQueuedEncoder.Abandon() => Abandon();

    /// <summary>Gets a value indicating whether the final block was given and all output (including the end byte) has been produced.</summary>
    public bool IsFinished => _finished;

    /// <summary>Compresses input.</summary>
    /// <param name="source">The next input.</param>
    /// <param name="destination">Receives compressed bytes.</param>
    /// <param name="consumed">The number of input bytes taken. Input not taken must be passed again.</param>
    /// <param name="written">The number of bytes written.</param>
    /// <param name="isFinalBlock">True when <paramref name="source"/> is the last input.</param>
    /// <returns><see cref="OperationStatus.Done"/> when the stream is complete; <see cref="OperationStatus.DestinationTooSmall"/> when more output is waiting; <see cref="OperationStatus.NeedMoreData"/> when all input was taken and the stream is not final.</returns>
    /// <exception cref="InvalidOperationException">Input was passed after the final block.</exception>
    public OperationStatus Compress(ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written, bool isFinalBlock) =>
        EncodeLoop.Compress(this, source, destination, out consumed, out written, isFinalBlock);

    /// <summary>Encodes everything given so far into complete chunks, without ending the stream.</summary>
    /// <param name="destination">Receives compressed bytes.</param>
    /// <param name="written">The number of bytes written.</param>
    /// <returns><see cref="OperationStatus.Done"/> when all output was written; <see cref="OperationStatus.DestinationTooSmall"/> when more is waiting (call again).</returns>
    public OperationStatus Flush(Span<byte> destination, out int written)
    {
        // With jobs, a flush ends the current job, and the next one is counted from there.
        if (_jobSize > 0)
        {
            return EncodeLoop.Flush(this, destination, out written);
        }

        // More input may follow, so the match finder must not record positions whose comparisons the end of the data cut short.
        _chunker!.InputContinues = true;
        try
        {
            return EncodeLoop.Flush(this, destination, out written);
        }
        finally
        {
            _chunker.InputContinues = false;
        }
    }

    /// <summary>Starts a new stream, keeping the allocated window and tables.</summary>
    public void Reset()
    {
        _jobs?.Reset();
        _chunker?.Reset();
        _jobFill = 0;
        _jobEnded = false;
        _history.Clear();
        _abandoned = false;
        _queue.Clear();
        _finished = false;
    }

    int IQueuedEncoder.Accept(ReadOnlySpan<byte> source)
    {
        if (_abandoned)
        {
            return source.Length;
        }

        if (_jobs is not null)
        {
            return _jobs.Append(source);
        }

        if (_jobSize == 0)
        {
            return _chunker!.Append(source);
        }

        int room = Math.Min(source.Length, _jobSize - _jobFill);
        if (room == 0)
        {
            return 0;
        }

        if (_jobEnded)
        {
            ReadOnlySpan<byte> history = _history.Next();
            if (history.IsEmpty)
            {
                _chunker!.Reset();
            }
            else
            {
                _chunker!.Continue(history);
            }

            _jobEnded = false;
        }

        int taken = _chunker!.Append(source[..room]);
        _history.Add(source[..taken]);
        _jobFill += taken;
        return taken;
    }

    bool IQueuedEncoder.Pump(bool drain)
    {
        if (_abandoned)
        {
            return false;
        }

        if (_jobs is not null)
        {
            return _jobs.Pump(drain);
        }

        if (_jobSize > 0 && _jobFill > 0 && (drain || _jobFill == _jobSize))
        {
            // The end of a job: the same calls a job on a thread of its own makes, so the bytes are the same.
            _chunker!.WriteChunks(_queue, true);
            _jobFill = 0;
            _jobEnded = true;
            return true;
        }

        if (_jobEnded)
        {
            return false;
        }

        return _chunker!.WriteChunks(_queue, drain, maxChunks: 8) > 0;
    }

    void IQueuedEncoder.Finish()
    {
        if (!_abandoned)
        {
            if (_chunker is { } chunker)
            {
                chunker.WriteEnd(_queue);
            }
            else
            {
                _queue.WriteByte(0); // the LZMA2 end of stream
            }
        }

        _finished = true;
    }
}

/// <summary>
/// Compresses data to the <c>.lzma</c> format ("LZMA alone"): a 13-byte header with the properties, the dictionary size and the
/// uncompressed size, followed by one range-coded stream.
/// </summary>
/// <remarks>
/// If <c>inputLength</c> is given the header declares it and the end marker is written only when <see cref="LzmaOptions.WriteEndMarker"/>
/// is set; the caller must then supply exactly that many bytes. Without it the header says "unknown" and an end marker always follows.
/// Shaped like <see cref="Lzma2Encoder"/>.
/// </remarks>
public sealed class LzmaEncoder : IQueuedEncoder
{
    private readonly LzmaEncoderCore _core;
    private readonly OutputQueue _queue = new();
    private bool _finished;

    OutputQueue IQueuedEncoder.Queue => _queue;

    bool IQueuedEncoder.IsDone => _finished;
    private readonly long _declaredLength;
    private readonly bool _endMarker;
    private bool _headerWritten;
    private long _total;

    /// <summary>Creates an encoder.</summary>
    /// <param name="options">The options; <see langword="null"/> for the defaults.</param>
    /// <param name="inputLength">The total input length when known, or -1.</param>
    /// <exception cref="ArgumentOutOfRangeException">An option is out of range, or <paramref name="inputLength"/> is below -1.</exception>
    public LzmaEncoder(LzmaOptions? options = null, long inputLength = -1)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(inputLength, -1);
        if (options is { HasJobSettings: true })
        {
            throw new ArgumentException("The .lzma format is one range-coded stream and cannot be cut into jobs; leave JobSize 0 and Workers 1, or use LZMA2 or xz.", nameof(options));
        }

        LzmaEncoderSettings settings = (options ?? LzmaOptions.Default).Resolve();
        _core = new LzmaEncoderCore(settings, inputLength);
        _declaredLength = inputLength;
        _endMarker = inputLength < 0 || settings.WriteEndMarker;
    }

    /// <summary>Gets the stream properties written to the header.</summary>
    public LzmaProperties Properties => _core.Properties;

    /// <summary>Gets a value indicating whether the final block was given and all output has been produced.</summary>
    public bool IsFinished => _finished;

    /// <summary>Compresses input.</summary>
    /// <param name="source">The next input.</param>
    /// <param name="destination">Receives compressed bytes.</param>
    /// <param name="consumed">The number of input bytes taken. Input not taken must be passed again.</param>
    /// <param name="written">The number of bytes written.</param>
    /// <param name="isFinalBlock">True when <paramref name="source"/> is the last input.</param>
    /// <returns><see cref="OperationStatus.Done"/> when the stream is complete; <see cref="OperationStatus.DestinationTooSmall"/> when more output is waiting; <see cref="OperationStatus.NeedMoreData"/> when all input was taken and the stream is not final.</returns>
    /// <exception cref="InvalidOperationException">The total input differs from <c>inputLength</c>, or input was passed after the final block.</exception>
    public OperationStatus Compress(ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written, bool isFinalBlock) =>
        EncodeLoop.Compress(this, source, destination, out consumed, out written, isFinalBlock);

    /// <summary>Starts a new stream, keeping the allocated window and tables.</summary>
    public void Reset()
    {
        _core.Reset();
        _queue.Clear();
        _finished = false;
        _headerWritten = false;
        _total = 0;
    }

    private void WriteHeader()
    {
        if (_headerWritten)
        {
            return;
        }

        _headerWritten = true;
        Span<byte> h = _queue.GetSpan(13);
        h[0] = _core.Properties.PropertiesByte;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(h[1..], _core.Properties.DictionarySize);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(h[5..], _declaredLength < 0 ? ulong.MaxValue : (ulong)_declaredLength);
        _queue.Advance(13);
    }

    int IQueuedEncoder.Accept(ReadOnlySpan<byte> source)
    {
        WriteHeader();
        if (_declaredLength >= 0 && _core.Position + _core.Buffered + source.Length > _declaredLength)
        {
            throw new InvalidOperationException("More input was given than the declared input length.");
        }

        return _core.Append(source);
    }

    bool IQueuedEncoder.Pump(bool drain)
    {
        WriteHeader();
        int n = _core.Encode(drain, _core.PumpLimit);
        _total += n;
        LzmaRangeEncoder rc = _core.RangeEncoder;
        if (rc.WrittenLength > 0)
        {
            _queue.Write(rc.WrittenSpan);
            rc.ClearWritten();
        }

        return n > 0;
    }

    void IQueuedEncoder.Finish()
    {
        if (_declaredLength >= 0 && _total != _declaredLength)
        {
            throw new InvalidOperationException("Less input was given than the declared input length.");
        }

        if (_endMarker)
        {
            _core.EncodeEndMarker();
        }

        LzmaRangeEncoder rc = _core.RangeEncoder;
        rc.Flush();
        _queue.Write(rc.WrittenSpan);
        rc.ClearWritten();
        _finished = true;
    }
}
