using System.Numerics;
using System.Runtime.ExceptionServices;

namespace RecursiveAI.OneCompress.Lzma;

/// <summary>The rules for the job size and thread count options of the LZMA2 and xz encoders.</summary>
internal static class LzmaJobs
{
    public const int Auto = -1;
    public const int MinJobSize = 1 << 12;
    public const int MaxJobSize = 1 << 30;

    // LZMA2 jobs: small enough that tens of megabytes keep several threads busy. A job matches into the one before it, so a
    // small job costs little; dictionaries of up to 1 MiB lose next to nothing with the smaller one.
    public static int AutoJobSize(uint dictionarySize) => dictionarySize <= 1 << 20 ? 4 << 20 : 12 << 20;

    // xz blocks are independent: three dictionaries and at least 1 MiB, the block size the xz tool's manual documents for its
    // threaded mode, and at most 48 MiB so that the large dictionaries still give several threads something to do.
    public static int AutoBlockSize(uint dictionarySize) => (int)Math.Clamp(3L * dictionarySize, 1 << 20, 48 << 20);

    // The job size in bytes an LZMA2 stream is cut into, or 0 for none. Asking for any number of threads but one without
    // naming a size takes the automatic one, whatever the machine can then run, so the bytes depend on the options alone.
    public static int ResolveSize(int jobSize, int workers, uint dictionarySize, string sizeName, string workersName)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(workers, workersName);
        jobSize = jobSize == 0 && workers != 1 ? Auto : jobSize;
        ArgumentOutOfRangeException.ThrowIfLessThan(jobSize, Auto, sizeName);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(jobSize, MaxJobSize, sizeName);
        return jobSize == Auto ? AutoJobSize(dictionarySize) : jobSize == 0 ? 0 : Math.Max(jobSize, MinJobSize);
    }

    // How many bytes before an LZMA2 job it may match into: a quarter of the job, and no more than the dictionary reaches.
    public static int Overlap(int jobSize, uint dictionarySize) => (int)Math.Min(jobSize / 4, dictionarySize);

    // The threads to use. This changes speed and memory only. A browser has one thread. An explicit count is taken as given;
    // "one per processor" is also held to what memory allows. The GC's figure respects container and heap limits.
    public static int Threads(int workers, long jobSize, in LzmaEncoderSettings settings, int overlap = 0) =>
        OperatingSystem.IsBrowser() ? 1
        : workers != 0 ? workers
        : ThreadsWithin(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes, Environment.ProcessorCount, jobSize, settings, overlap);

    // The most threads, at least one and at most one per processor, for which MemoryBound stays within half of what is available.
    public static int ThreadsWithin(long availableBytes, int processors, long jobSize, in LzmaEncoderSettings settings, int overlap = 0)
    {
        long fixedPart = (2 * jobSize) + (3L * overlap);
        long perThread = MemoryBound(1, jobSize, settings, overlap) - fixedPart;
        return (int)Math.Clamp(((availableBytes / 2) - fixedPart) / perThread, 1, processors);
    }

    // The documented bound, T x (2J + O + W + M) + 2J + 3O: for each thread a job's input (with its overlap O) and output, the
    // window and the match finder; then the job being filled, the output waiting for the caller and the last bytes of the stream,
    // kept (in up to 2O) to prime the next job.
    public static long MemoryBound(int threads, long jobSize, in LzmaEncoderSettings settings, int overlap = 0)
    {
        long unit = jobSize + overlap;
        long dictionary = Math.Min(settings.DictionarySize, Math.Max(unit, LzmaProperties.MinimumDictionarySize));
        long window = Math.Min(unit, dictionary + Math.Min(dictionary, 1 << 23));
        long heads = Math.Clamp((long)BitOperations.RoundUpToPowerOf2((ulong)dictionary), 1 << 16, 1 << 24);
        long perByte = settings.MatchFinder >= LzmaMatchFinderKind.BinaryTree2 ? 8 : 4;
        long finder = (perByte * dictionary) + (4 * heads);
        return (threads * ((2 * jobSize) + overlap + window + finder)) + (2 * jobSize) + (3L * overlap);
    }
}

/// <summary>Set to make running jobs return early.</summary>
internal sealed class JobStop
{
    private volatile bool _requested;

    public bool Requested
    {
        get => _requested;
        set => _requested = value;
    }
}

/// <summary>
/// The last bytes of the stream, kept so that a job can be primed with them. Jobs run on threads and jobs run in place both ask
/// this for their history, so they are primed with the same bytes.
/// </summary>
internal sealed class JobHistory(int overlap)
{
    private byte[] _data = [];
    private int _length;
    private long _total;

    public int Capacity => _data.Length;

    public void Add(ReadOnlySpan<byte> data)
    {
        if (overlap == 0 || data.IsEmpty)
        {
            return;
        }

        _total += data.Length;
        if (data.Length >= overlap)
        {
            data = data[^overlap..];
            _length = 0;
        }

        if (_data.Length - _length < data.Length)
        {
            int keep = Math.Min(_length, overlap - data.Length);
            byte[] to = _data.Length >= 2L * overlap ? _data : new byte[(int)Math.Min(2L * overlap, Math.Max(2L * _data.Length, (long)keep + data.Length))];
            _data.AsSpan(_length - keep, keep).CopyTo(to);
            _data = to;
            _length = keep;
        }

        data.CopyTo(_data.AsSpan(_length));
        _length += data.Length;
    }

    // The history of the next job, valid until the next Add. The LZMA position bits count from the last dictionary reset, so the
    // history is shortened until what precedes it is a multiple of 16 bytes: then positions counted from its start agree.
    public ReadOnlySpan<byte> Next()
    {
        int length = Math.Min(_length, overlap);
        length -= (int)((length - _total) & 15);
        return length <= 0 ? [] : _data.AsSpan(_length - length, length);
    }

    public void Clear()
    {
        _length = 0;
        _total = 0;
    }
}

/// <summary>Encodes one job at a time, keeping its output until it is collected.</summary>
internal interface IJobWorker
{
    // The first `history` bytes of input precede the job and are not encoded.
    void Run(ReadOnlySpan<byte> input, int history, JobStop stop);
}

/// <summary>
/// Cuts input into jobs of a fixed size, encodes up to <c>workers</c> of them at once, each on a thread of its own, and hands the
/// results over in input order. Memory is bounded by the thread count whatever the input size: at most <c>workers + 1</c> input
/// buffers, <c>workers</c> running jobs, and no more input is taken while the caller has output to collect. The threads never
/// wait for anything, so an instance that is simply dropped leaves nothing blocked.
/// </summary>
internal sealed class ParallelJobs<TWorker>
    where TWorker : class, IJobWorker
{
    private readonly int _jobSize;
    private readonly int _workers;
    private readonly Func<int, TWorker> _create;
    private readonly Action<TWorker> _collect;
    private readonly Action<int>? _starting;
    private readonly Queue<Job> _running = new();
    private readonly Stack<Job> _spare = new();
    private readonly Stack<(TWorker Worker, int Capacity)> _idle = new();
    private int _workersHeld;
    private int _largestInput;
    private readonly JobStop _stop = new();
    private readonly JobHistory _history;
    private readonly int _overlap;
    private Job? _filling;
    private ExceptionDispatchInfo? _failure;
    private bool _reported;
    private int _index;

    /// <param name="jobSize">The bytes in every job but the last.</param>
    /// <param name="workers">The most jobs encoded at once.</param>
    /// <param name="create">Makes a worker able to encode jobs of up to the given length.</param>
    /// <param name="collect">Takes a finished job's output, on the calling thread, in job order.</param>
    /// <param name="starting">Called with the job's number as it starts, for tests.</param>
    /// <param name="overlap">How many bytes of the stream before a job it is given to match into.</param>
    public ParallelJobs(int jobSize, int workers, Func<int, TWorker> create, Action<TWorker> collect, Action<int>? starting, int overlap = 0)
    {
        _overlap = overlap;
        _history = new JobHistory(overlap);
        _jobSize = jobSize;
        _workers = workers;
        _create = create;
        _collect = collect;
        _starting = starting;
    }

    public bool IsFaulted => Volatile.Read(ref _failure) is not null;

    // True once the caller has been given the failure. Until then, closing a stream has to throw it.
    public bool FailureReported => _reported;

    // How many job buffers were ever made, and how many jobs are running: the two things memory depends on.
    public int BuffersCreated { get; private set; }

    public int Running => _running.Count;

    // How many workers were made (each holds a window and a match finder), the longest input buffer and the history buffer.
    public int WorkersCreated => Volatile.Read(ref _workersHeld);

    public int LargestInput => _largestInput;

    public int HistoryCapacity => _history.Capacity;

    // Copies input into the job being filled; returns 0 when it is full and Pump must run.
    public int Append(ReadOnlySpan<byte> source)
    {
        ThrowIfFailed();
        if (source.IsEmpty)
        {
            return 0;
        }

        Job job = _filling ??= Take();
        int n = Math.Min(source.Length, _jobSize - (job.Length - job.Prefix));
        if (n > 0)
        {
            int needed = job.Length + n;
            if (job.Input.Length < needed)
            {
                int grown = (int)Math.Min((long)_jobSize + _overlap, Math.Max(1 << 16, 2L * job.Input.Length));
                Array.Resize(ref job.Input, Math.Max(needed, grown));
                _largestInput = Math.Max(_largestInput, job.Input.Length);
            }

            source[..n].CopyTo(job.Input.AsSpan(job.Length));
            job.Length = needed;
        }

        return n;
    }

    // Starts the job being filled when it is full, or at the end of the input; collects the oldest job when no thread is free
    // or there is nothing else left to do. Returns true while it did something.
    public bool Pump(bool drain)
    {
        ThrowIfFailed();
        if (_filling is { } job && job.Length > job.Prefix && (drain || job.Length - job.Prefix == _jobSize))
        {
            if (_running.Count == _workers)
            {
                Collect();
            }

            _filling = null;
            job.Index = _index++;
            _history.Add(job.Input.AsSpan(job.Prefix, job.Length - job.Prefix));
            if (_idle.TryPop(out (TWorker Worker, int Capacity) idle))
            {
                (job.Worker, job.Capacity) = idle;
            }

            if (drain && _running.Count == 0)
            {
                // Nothing to run beside it, so no thread is needed.
                Run(job);
                ThrowIfFailed();
                Hand(job);
            }
            else
            {
                Start(job);
            }

            return true;
        }

        if (drain && _running.Count > 0)
        {
            Collect();
            return true;
        }

        return false;
    }

    // Stops the running jobs, waits for their threads and drops what was buffered.
    public void Abandon()
    {
        _stop.Requested = true;
        Join();
        _filling = null;
        _spare.Clear();
    }

    // Ready for a new stream; keeps the workers and buffers.
    public void Reset()
    {
        _stop.Requested = true;
        Join();
        if (_filling is { } job)
        {
            Recycle(job);
            _filling = null;
        }

        _stop.Requested = false;
        _failure = null;
        _reported = false;
        _index = 0;
        _history.Clear();
    }

    private Job Take()
    {
        if (!_spare.TryPop(out Job? job))
        {
            BuffersCreated++;
            job = new Job();
        }

        ReadOnlySpan<byte> history = _history.Next();
        if (job.Input.Length < history.Length)
        {
            job.Input = new byte[history.Length];
            _largestInput = Math.Max(_largestInput, job.Input.Length);
        }

        history.CopyTo(job.Input);
        job.Prefix = job.Length = history.Length;
        return job;
    }

    private void Recycle(Job job)
    {
        job.Length = 0;
        job.Task = null;
        if (job.Worker is { } worker)
        {
            _idle.Push((worker, job.Capacity));
            job.Worker = null;
        }

        _spare.Push(job);
    }

    private void Start(Job job)
    {
        try
        {
            job.Task = Task.Factory.StartNew(() => Run(job), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch (Exception e)
        {
            Fail(e);
            ThrowIfFailed();
        }

        _running.Enqueue(job);
    }

    // Runs on the job's thread; a failure is kept for the calling thread and stops the other jobs.
    private void Run(Job job)
    {
        try
        {
            _starting?.Invoke(job.Index);
            if (job.Worker is null || job.Capacity < job.Length)
            {
                if (job.Worker is null)
                {
                    Interlocked.Increment(ref _workersHeld);
                }

                job.Worker = null;
                // A full job is sized for the overlap too, which the first one does not have but the next ones will.
                int capacity = job.Length - job.Prefix == _jobSize ? _jobSize + _overlap : job.Length;
                job.Worker = _create(capacity);
                job.Capacity = capacity;
            }

            job.Worker.Run(job.Input.AsSpan(0, job.Length), job.Prefix, _stop);
        }
        catch (Exception e)
        {
            Fail(e);
        }
    }

    private void Fail(Exception e)
    {
        Interlocked.CompareExchange(ref _failure, ExceptionDispatchInfo.Capture(e), null);
        _stop.Requested = true;
        JobFailures.Add(e);
    }

    private void Collect()
    {
        Job job = _running.Dequeue();
        job.Task!.GetAwaiter().GetResult();
        ThrowIfFailed();
        Hand(job);
    }

    private void Hand(Job job)
    {
        try
        {
            _collect(job.Worker!);
        }
        catch (Exception e)
        {
            Fail(e);
            ThrowIfFailed();
        }

        Recycle(job);
    }

    private void Join()
    {
        while (_running.TryDequeue(out Job? job))
        {
            job.Task!.GetAwaiter().GetResult();
            Recycle(job);
        }
    }

    // The first failure of any job is the one reported, now and on every later call.
    private void ThrowIfFailed()
    {
        if (Volatile.Read(ref _failure) is { } failure)
        {
            Join();
            _reported = true;
            failure.Throw();
        }
    }

    private sealed class Job
    {
        public byte[] Input = [];
        public int Length;
        public int Prefix;
        public int Index;
        public int Capacity;
        public TWorker? Worker;
        public Task? Task;
    }
}

/// <summary>
/// Encodes one job of an LZMA2 stream, with no end byte. A job with a history starts with new properties and state and matches
/// into it; one without starts with a dictionary reset.
/// </summary>
internal sealed class Lzma2JobWorker(Lzma2Chunker chunker) : IJobWorker
{
    public OutputQueue Output { get; } = new();

    public void Run(ReadOnlySpan<byte> input, int history, JobStop stop)
    {
        if (history == 0)
        {
            chunker.Reset();
        }
        else
        {
            chunker.Continue(input[..history]);
            input = input[history..];
        }

        Output.Clear();
        while (!input.IsEmpty)
        {
            int taken = chunker.Append(input);
            input = input[taken..];
            if (input.IsEmpty)
            {
                break;
            }

            if (stop.Requested)
            {
                return;
            }

            if (chunker.WriteChunks(Output, false, maxChunks: 8) == 0 && taken == 0)
            {
                throw new InvalidOperationException("The encoder window is full but nothing can be encoded.");
            }
        }

        // One chunk at a time so a request to stop is seen soon; where the drain starts does not change the bytes.
        while (!stop.Requested && chunker.WriteChunks(Output, false, maxChunks: 1) > 0)
        {
        }

        if (!stop.Requested)
        {
            chunker.WriteChunks(Output, true);
        }
    }
}
