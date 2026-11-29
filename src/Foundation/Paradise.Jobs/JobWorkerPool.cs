using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace Paradise.Jobs;

/// <summary>
/// Persistent worker thread pool for parallel job execution.
/// Maintains a fixed set of background threads that sleep between waves,
/// eliminating per-wave thread startup overhead compared to <see cref="System.Threading.Tasks.Parallel"/>.
/// The main (calling) thread participates in work processing for N+1 total parallelism.
/// On a runtime without threads (<see cref="RuntimeFeature.IsMultithreadingSupported"/> is false:
/// browser-wasm without threading, WASI) the pool starts no workers and the calling thread runs
/// every item, with the same exactly-once and exception guarantees.
/// </summary>
public sealed class JobWorkerPool : IDisposable
{
    /// <summary>Number of work items claimed per atomic operation to reduce contention.</summary>
    private const int BatchSize = 8;

    private const int StateIdle = 0;
    private const int StateRunning = 1;
    private const int StateDisposing = 2;
    private const int StateDisposed = 3;

    // Keep the contended batch counter away from the read-mostly wave fields.
    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct PaddedCounter
    {
        [FieldOffset(64)]
        public int NextWorkIndex;
    }

    private readonly Thread[] _workers;
    private readonly int _workerCount;
    private readonly object _gate = new();
    private readonly Action<int, bool>? _afterBatchClaim;
    private readonly Action? _beforeWorkersJoin;

    // Publication, drainer admission and retirement share one gate. Completing the
    // last item is insufficient: another drainer may still hold an out-of-range
    // claim. No wave state or adapter is reused until every admitted drainer exits.
    private Action<int>? _invoker;
    private int _itemCount;
    private PaddedCounter _counter;
    private ConcurrentQueue<ExceptionDispatchInfo>? _exceptions;
    private long _generation;
    private int _activeDrainers;
    private bool _shutdown;
    private int _state;
    private Thread? _callingThread;
    private Thread? _disposingThread;

    // Cached adapter for zero-allocation item dispatch
    private object? _cachedAdapter;

    /// <summary>The number of worker threads (excludes the main thread); zero on a runtime without threads.</summary>
    public int WorkerCount => _workerCount;

    /// <summary>Initializes a new <see cref="JobWorkerPool"/> with the specified number of worker threads.</summary>
    /// <param name="workerCount">
    /// Number of background worker threads. Defaults to <c>Environment.ProcessorCount - 1</c> (minimum 1).
    /// The value is clamped to at least one; the calling thread adds one more execution lane. Ignored, and
    /// zero, where <see cref="RuntimeFeature.IsMultithreadingSupported"/> is false.
    /// </param>
    public JobWorkerPool(int workerCount = -1) : this(workerCount, null)
    {
    }

    // The hook pauses a claimed batch before its range check in regression tests.
    // Hook failures join item failures in the wave's aggregate; the claimed batch still runs.
    // beforeWorkersJoin is a test-only seam after shutdown publication. Even if it
    // throws, disposal joins workers and releases waiters; recursive disposal is rejected.
    internal JobWorkerPool(int workerCount, Action<int, bool>? afterBatchClaim, Action? beforeWorkersJoin = null)
        : this(workerCount, afterBatchClaim, beforeWorkersJoin, RuntimeFeature.IsMultithreadingSupported)
    {
    }

    // multithreaded is the runtime's answer, injectable so the inline mode is testable on a
    // threaded host.
    internal JobWorkerPool(int workerCount, Action<int, bool>? afterBatchClaim, Action? beforeWorkersJoin, bool multithreaded)
    {
        _afterBatchClaim = afterBatchClaim;
        _beforeWorkersJoin = beforeWorkersJoin;
        _workerCount = !multithreaded ? 0
            : workerCount < 0 ? Math.Max(1, Environment.ProcessorCount - 1)
            : Math.Max(1, workerCount);

        _workers = new Thread[_workerCount];
        for (int i = 0; i < _workerCount; i++)
        {
            var worker = new Thread(WorkerLoop) { IsBackground = true };
            // Coyote names the threads it controls and finds them by that name; renaming one
            // turns it into an uncontrolled thread that each Join then polls for.
            worker.Name ??= $"Paradise.ECS Worker {i}";
            _workers[i] = worker;
            worker.Start();
        }
    }

    /// <summary>
    /// Distributes work items across all threads (workers + main).
    /// Blocks until all items are processed. Each item is processed exactly once.
    /// If any work item throws, all exceptions are captured and rethrown as an <see cref="AggregateException"/>
    /// after all items complete. The pool remains usable after an exception.
    /// </summary>
    /// <typeparam name="T">The work item type implementing <see cref="IWorkItem"/>.</typeparam>
    /// <param name="items">The work items to process.</param>
    /// <exception cref="ObjectDisposedException">The pool has been disposed.</exception>
    /// <exception cref="InvalidOperationException">The pool is already executing work (reentrant call).</exception>
    /// <exception cref="AggregateException">One or more work items threw exceptions.</exception>
    public void ExecuteWork<T>(IReadOnlyList<T> items) where T : IWorkItem
    {
        Enter();
        try
        {
            switch (items.Count)
            {
                case <= 0:
                    return;
                case 1:
                    // Wrap single-item exceptions in AggregateException so the
                    // exception shape is consistent with the multi-item path
                    // (documented in this method's <exception> tag). Otherwise
                    // callers writing `catch (AggregateException)` would silently
                    // miss exceptions thrown from one-item waves.
                    try
                    {
                        items[0].Invoke();
                    }
                    catch (Exception ex)
                    {
                        throw new AggregateException(ex);
                    }
                    return;
            }

            var adapter = _cachedAdapter as ItemsAdapter<T>;
            if (adapter == null)
            {
                adapter = new ItemsAdapter<T>();
                _cachedAdapter = adapter;
            }

            adapter.Items = items;
            try
            {
                DistributeAndProcess(items.Count, adapter.Invoker);
            }
            finally
            {
                adapter.Items = null!;
            }
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Runs <paramref name="body"/> once for every index in [0, <paramref name="count"/>) across the
    /// workers and the calling thread, and returns when all have run.</summary>
    /// <remarks>For work that is not an ECS wave: culling, draw preparation, BVH builds, asset cooking. It
    /// shares the pool's threads and its guarantees: each index runs exactly once, exceptions are collected
    /// into one <see cref="AggregateException"/>, and the pool stays usable. Allocates nothing when
    /// <paramref name="body"/> is a cached delegate.</remarks>
    /// <exception cref="ObjectDisposedException">The pool has been disposed.</exception>
    /// <exception cref="InvalidOperationException">The pool is already executing work (reentrant call).</exception>
    /// <exception cref="AggregateException">One or more invocations threw.</exception>
    public void For(int count, Action<int> body)
    {
        ArgumentNullException.ThrowIfNull(body);
        Enter();
        try
        {
            switch (count)
            {
                case <= 0:
                    return;
                case 1:
                    try
                    {
                        body(0);
                    }
                    catch (Exception ex)
                    {
                        throw new AggregateException(ex);
                    }
                    return;
            }

            DistributeAndProcess(count, body);
        }
        finally
        {
            Exit();
        }
    }

    private void Enter()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_state is StateDisposing or StateDisposed, this);
            if (_state == StateRunning)
            {
                throw new InvalidOperationException("JobWorkerPool.ExecuteWork is not reentrant. A concurrent call is already in progress.");
            }

            _state = StateRunning;
            _callingThread = Thread.CurrentThread;
        }
    }

    private void Exit()
    {
        lock (_gate)
        {
            _callingThread = null;
            _state = StateIdle;
            Monitor.PulseAll(_gate);
        }
    }

    private void DistributeAndProcess(int count, Action<int> invoker)
    {
        if (_workerCount == 0)
        {
            // No thread to share with: the caller drains every batch itself. Nothing waits, so
            // nothing can block a single-threaded runtime.
            _invoker = invoker;
            _itemCount = count;
            _counter.NextWorkIndex = 0;
            _exceptions = null;
            try
            {
                DrainWork(isWorker: false);
            }
            finally
            {
                _invoker = null;
            }

            ThrowIfAnyFailed();
            return;
        }

        lock (_gate)
        {
            _invoker = invoker;
            _itemCount = count;
            _counter.NextWorkIndex = 0;
            _exceptions = null;
            _activeDrainers = 1; // The caller is admitted before any worker can join.
            _generation++;
            Monitor.PulseAll(_gate);
        }

        try
        {
            DrainWork(isWorker: false);
        }
        finally
        {
            CompleteDraining();
            lock (_gate)
            {
                while (_activeDrainers != 0)
                    Monitor.Wait(_gate);
            }
        }

        _invoker = null;

        ThrowIfAnyFailed();
    }

    private void ThrowIfAnyFailed()
    {
        if (_exceptions is { IsEmpty: false })
        {
            throw new AggregateException(_exceptions.Select(e => e.SourceException));
        }
    }

    private void DrainWork(bool isWorker)
    {
        while (true)
        {
            int start = Interlocked.Add(ref _counter.NextWorkIndex, BatchSize) - BatchSize;
            try
            {
                _afterBatchClaim?.Invoke(start, isWorker);
            }
            catch (Exception ex)
            {
                RecordException(ex);
            }
            if (start >= _itemCount)
                return;

            int end = Math.Min(start + BatchSize, _itemCount);
            for (int i = start; i < end; i++)
            {
                try
                {
                    _invoker!(i);
                }
                catch (Exception ex)
                {
                    RecordException(ex);
                }
            }
        }
    }

    private void RecordException(Exception exception)
    {
        var queue = _exceptions;
        if (queue == null)
        {
            Interlocked.CompareExchange(ref _exceptions, new ConcurrentQueue<ExceptionDispatchInfo>(), null);
            queue = _exceptions;
        }
        queue!.Enqueue(ExceptionDispatchInfo.Capture(exception));
    }

    private void CompleteDraining()
    {
        lock (_gate)
        {
            // Closing admission and publishing quiescence are the same operation.
            // A worker that wakes late either joins a still-live wave under this
            // gate or waits for another generation without touching its fields.
            if (--_activeDrainers == 0)
                Monitor.PulseAll(_gate);
        }
    }

    private void WorkerLoop()
    {
        long observedGeneration = 0;
        while (true)
        {
            lock (_gate)
            {
                while (!_shutdown && (_activeDrainers == 0 || observedGeneration == _generation))
                    Monitor.Wait(_gate);

                if (_shutdown)
                    return;

                observedGeneration = _generation;
                _activeDrainers++;
            }

            try
            {
                DrainWork(isWorker: true);
            }
            finally
            {
                CompleteDraining();
            }
        }
    }

    /// <summary>Shuts down all worker threads and releases resources after in-flight work completes.</summary>
    /// <exception cref="InvalidOperationException">Called from this pool's work callback or disposal hook.</exception>
    public void Dispose()
    {
        lock (_gate)
        {
            // Reject direct self-disposal on this pool's caller (including the
            // single-item fast path) or worker before waiting for any state change.
            // Cross-pool cyclic disposal remains unsupported.
            // The disposal hook must not wait for its own disposing thread either.
            if (Thread.CurrentThread == _disposingThread ||
                (_state == StateRunning &&
                    (Thread.CurrentThread == _callingThread || Array.IndexOf(_workers, Thread.CurrentThread) >= 0)))
            {
#pragma warning disable CA1065 // Self-disposal must fail before mutation: waiting would deadlock on this callback.
                throw new InvalidOperationException("JobWorkerPool cannot be disposed from its own callback.");
#pragma warning restore CA1065
            }

            while (_state is StateRunning or StateDisposing)
                Monitor.Wait(_gate);

            if (_state == StateDisposed)
                return;

            _state = StateDisposing;
            _disposingThread = Thread.CurrentThread;
            _shutdown = true;
            Monitor.PulseAll(_gate);
        }

        try
        {
            _beforeWorkersJoin?.Invoke();
        }
        finally
        {
            for (int i = 0; i < _workers.Length; i++)
                _workers[i].Join();

            lock (_gate)
            {
                _disposingThread = null;
                _state = StateDisposed;
                Monitor.PulseAll(_gate);
            }
        }
    }

    private sealed class ItemsAdapter<T> where T : IWorkItem
    {
        public IReadOnlyList<T> Items = null!;
        public readonly Action<int> Invoker;

        public ItemsAdapter()
        {
            Invoker = Invoke;
        }

        private void Invoke(int index) => Items[index].Invoke();
    }
}
