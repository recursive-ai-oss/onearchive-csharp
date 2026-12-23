using System.Numerics;
using System.Runtime.ExceptionServices;

namespace RecursiveAI.OneCompress.Lzma;

/// <summary>The rules for the job size and thread count options of the LZMA2 and xz encoders.</summary>
internal static class LzmaJobs
{
    public const int Auto = -1;
    public const int MinJobSize = 1 << 12;
    public const int MaxJobSize = 1 << 30;

    // Three dictionaries and at least 1 MiB, the block size the xz tool's manual documents for its threaded mode.
    public static int AutoSize(uint dictionarySize) => (int)Math.Min(Math.Max(1L << 20, 3L * dictionarySize), MaxJobSize);

    // The job size in bytes an LZMA2 stream is cut into, or 0 for none.
    public static int ResolveSize(int jobSize, int workers, uint dictionarySize, string sizeName, string workersName)
    {
        CheckWorkers(workers, jobSize, sizeName, workersName);
        ArgumentOutOfRangeException.ThrowIfLessThan(jobSize, Auto, sizeName);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(jobSize, MaxJobSize, sizeName);
        return jobSize == Auto ? AutoSize(dictionarySize) : jobSize == 0 ? 0 : Math.Max(jobSize, MinJobSize);
    }

    // Asking for threads without saying how to cut the input would either do nothing or change what one thread writes.
    public static void CheckWorkers(int workers, long jobSize, string sizeName, string workersName)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(workers, workersName);
        if (workers != 1 && jobSize == 0)
        {
            throw new ArgumentException(
                $"{workersName} has an effect only when the input is cut into jobs: set {sizeName} as well ({sizeName} = -1 picks the size). The job size decides the bytes written; {workersName} never does.");
        }
    }

    // The threads to use. This changes speed and memory only. A browser has one thread. An explicit count is taken as given;
    // "one per processor" is also held to what memory allows. The GC's figure respects container and heap limits.
    public static int Threads(int workers, long jobSize, in LzmaEncoderSettings settings) =>
        OperatingSystem.IsBrowser() ? 1
        : workers != 0 ? workers
        : ThreadsWithin(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes, Environment.ProcessorCount, jobSize, settings);

    // The most threads, at least one and at most one per processor, for which MemoryBound stays within half of what is available.
    public static int ThreadsWithin(long availableBytes, int processors, long jobSize, in LzmaEncoderSettings settings)
    {
        long fixedPart = 2 * jobSize;
        long perThread = MemoryBound(1, jobSize, settings) - fixedPart;
        return (int)Math.Clamp(((availableBytes / 2) - fixedPart) / perThread, 1, processors);
    }

    // The documented bound, T x (2J + W + M) + 2J: a job's input and output, the window and the match finder for each thread,
    // and the job being filled with the output waiting for the caller.
    public static long MemoryBound(int threads, long jobSize, in LzmaEncoderSettings settings)
    {
        long dictionary = Math.Min(settings.DictionarySize, Math.Max(jobSize, LzmaProperties.MinimumDictionarySize));
        long window = Math.Min(jobSize, dictionary + Math.Min(dictionary, 1 << 23));
        long heads = Math.Clamp((long)BitOperations.RoundUpToPowerOf2((ulong)dictionary), 1 << 16, 1 << 24);
        long perByte = settings.MatchFinder >= LzmaMatchFinderKind.BinaryTree2 ? 8 : 4;
        long finder = (perByte * dictionary) + (4 * heads);
        return (threads * ((2 * jobSize) + window + finder)) + (2 * jobSize);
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

/// <summary>Encodes one job at a time, keeping its output until it is collected.</summary>
internal interface IJobWorker
{
    void Run(ReadOnlySpan<byte> input, JobStop stop);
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
    private readonly JobStop _stop = new();
    private Job? _filling;
    private ExceptionDispatchInfo? _failure;
    private int _index;

    /// <param name="jobSize">The bytes in every job but the last.</param>
    /// <param name="workers">The most jobs encoded at once.</param>
    /// <param name="create">Makes a worker able to encode jobs of up to the given length.</param>
    /// <param name="collect">Takes a finished job's output, on the calling thread, in job order.</param>
    /// <param name="starting">Called with the job's number as it starts, for tests.</param>
    public ParallelJobs(int jobSize, int workers, Func<int, TWorker> create, Action<TWorker> collect, Action<int>? starting)
    {
        _jobSize = jobSize;
        _workers = workers;
        _create = create;
        _collect = collect;
        _starting = starting;
    }

    public bool IsFaulted => Volatile.Read(ref _failure) is not null;

    // How many job buffers were ever made, and how many jobs are running: the two things memory depends on.
    public int BuffersCreated { get; private set; }

    public int Running => _running.Count;

    // Copies input into the job being filled; returns 0 when it is full and Pump must run.
    public int Append(ReadOnlySpan<byte> source)
    {
        ThrowIfFailed();
        if (source.IsEmpty)
        {
            return 0;
        }

        Job job = _filling ??= Take();
        int n = Math.Min(source.Length, _jobSize - job.Length);
        if (n > 0)
        {
            int needed = job.Length + n;
            if (job.Input.Length < needed)
            {
                int grown = (int)Math.Min(_jobSize, Math.Max(1 << 16, 2L * job.Input.Length));
                Array.Resize(ref job.Input, Math.Max(needed, grown));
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
        if (_filling is { Length: > 0 } job && (drain || job.Length == _jobSize))
        {
            if (_running.Count == _workers)
            {
                Collect();
            }

            _filling = null;
            job.Index = _index++;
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
        _index = 0;
    }

    private Job Take()
    {
        if (_spare.TryPop(out Job? job))
        {
            return job;
        }

        BuffersCreated++;
        return new Job();
    }

    private void Recycle(Job job)
    {
        job.Length = 0;
        job.Task = null;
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
                job.Worker = null;
                job.Worker = _create(job.Length);
                job.Capacity = job.Length;
            }

            job.Worker.Run(job.Input.AsSpan(0, job.Length), _stop);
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
            failure.Throw();
        }
    }

    private sealed class Job
    {
        public byte[] Input = [];
        public int Length;
        public int Index;
        public int Capacity;
        public TWorker? Worker;
        public Task? Task;
    }
}

/// <summary>Encodes one job of an LZMA2 stream: chunks that start with a dictionary reset, with no end byte.</summary>
internal sealed class Lzma2JobWorker(Lzma2Chunker chunker) : IJobWorker
{
    public OutputQueue Output { get; } = new();

    public void Run(ReadOnlySpan<byte> input, JobStop stop)
    {
        chunker.Reset();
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
