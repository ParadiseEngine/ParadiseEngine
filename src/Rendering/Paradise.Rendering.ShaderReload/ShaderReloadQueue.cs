namespace Paradise.Rendering.ShaderReload;

/// <summary>Hands keyed work from the threads that notice changes to compile workers, and their results to the frame
/// thread.</summary>
/// <remarks>Each key runs on at most one worker at a time. A key enqueued while it runs is run again once that run
/// ends, and the run it superseded hands nothing over, so the last result handed over for a key always started after
/// its last enqueue. Untaken results keep only each key's newest; <see cref="Forget"/> drops a key's. After
/// <see cref="Close"/> nothing runs or is handed over. The work runs outside the lock; <c>Paradise.Rendering.ShaderReload.CoyoteTest</c> explores the interleavings.</remarks>
internal sealed class ShaderReloadQueue<TResult> : IDisposable where TResult : class
{
    private readonly object _gate = new();
    private readonly Func<int, CancellationToken, TResult?> _run;
    private readonly int _maxWorkers;
    private readonly List<int> _pending = [];
    private readonly HashSet<int> _running = [];
    private readonly HashSet<int> _rerun = [];
    private readonly HashSet<int> _forgotten = [];
    private readonly Dictionary<int, TResult> _finished = [];
    private readonly List<int> _finishedOrder = [];
    private readonly List<Task> _workers = [];
    private readonly CancellationTokenSource _closing = new();
    private int _activeWorkers;
    private bool _closed;

    /// <param name="run">The work for a key, on a worker thread; null hands nothing over. It must not throw.</param>
    /// <param name="maxWorkers">How many keys run at once.</param>
    public ShaderReloadQueue(Func<int, CancellationToken, TResult?> run, int maxWorkers)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxWorkers, 1);
        _run = run;
        _maxWorkers = maxWorkers;
    }

    /// <summary>Keys queued or running.</summary>
    public int Outstanding
    {
        get
        {
            lock (_gate) return _pending.Count + _running.Count;
        }
    }

    /// <summary>Runs <paramref name="key"/> on a worker, again if it is running now.</summary>
    public void Enqueue(int key)
    {
        lock (_gate)
        {
            if (_closed) return;
            if (_running.Contains(key))
            {
                _rerun.Add(key);
                return;
            }

            if (!_pending.Contains(key)) _pending.Add(key);
            if (_activeWorkers == _maxWorkers) return;
            _activeWorkers++;
            _workers.RemoveAll(static worker => worker.IsCompleted);
            _workers.Add(Task.Run(Work));
        }
    }

    /// <summary>Drops <paramref name="key"/>'s queued run and untaken result; a run of it in progress hands nothing
    /// over. An enqueue after this runs it again as usual.</summary>
    public void Forget(int key)
    {
        lock (_gate)
        {
            _pending.Remove(key);
            _rerun.Remove(key);
            if (_finished.Remove(key)) _finishedOrder.Remove(key);
            if (_running.Contains(key)) _forgotten.Add(key);
        }
    }

    /// <summary>Moves every result handed over since the last take into <paramref name="results"/>, in the order their
    /// keys first finished; never waits for a worker.</summary>
    public void TakeFinished(List<TResult> results)
    {
        lock (_gate)
        {
            foreach (var key in _finishedOrder) results.Add(_finished[key]);
            _finished.Clear();
            _finishedOrder.Clear();
        }
    }

    /// <summary>Drops what is queued and what is finished, cancels what runs, and takes nothing more.</summary>
    public void Close()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _pending.Clear();
            _rerun.Clear();
            _forgotten.Clear();
            _finished.Clear();
            _finishedOrder.Clear();
        }

        // Outside the lock: cancellation runs the work's registrations (stopping a compiler) synchronously.
        _closing.Cancel();
    }

    /// <summary>Waits until no worker is left: every one ran out of work or saw the close.</summary>
    public void WaitForWorkers()
    {
        Task[] workers;
        lock (_gate) workers = [.. _workers];
        Task.WaitAll(workers);
    }

    public void Dispose()
    {
        Close();
        WaitForWorkers();
        _closing.Dispose();
    }

    private void Work()
    {
        while (true)
        {
            int key;
            lock (_gate)
            {
                if (_closed || _pending.Count == 0)
                {
                    _activeWorkers--;
                    return;
                }

                key = _pending[0];
                _pending.RemoveAt(0);
                _running.Add(key);
            }

            TResult? result = null;
            try
            {
                result = _run(key, _closing.Token);
            }
            catch (OperationCanceledException) when (_closing.IsCancellationRequested)
            {
            }
            finally
            {
                lock (_gate) Finish(key, result);
            }
        }
    }

    private void Finish(int key, TResult? result)
    {
        _running.Remove(key);
        var forgotten = _forgotten.Remove(key);
        if (_closed) return;
        if (_rerun.Remove(key))
        {
            if (!_pending.Contains(key)) _pending.Add(key);
            return;
        }

        if (forgotten || result is null) return;
        if (!_finished.ContainsKey(key)) _finishedOrder.Add(key);
        _finished[key] = result;
    }
}
