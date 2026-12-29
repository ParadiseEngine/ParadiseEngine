using System.Diagnostics;
using Paradise.WebGPU;

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>The backend's queue of pipelines to build through Dawn's asynchronous creation: the pipelines a submitted
/// stream binds, two at a time, and nothing before a stream binds it.</summary>
/// <remarks>
/// <para>Dawn builds asynchronous requests on two worker threads, first come first served, and nothing handed to it can
/// be reordered or cancelled; closing the device waits for what it is building. So the queue hands Dawn at most
/// <see cref="Lanes"/> requests at a time, those a submitted stream binds (<see cref="Need"/>) in the order it binds them,
/// and keeps the others until a stream binds them. A stream that binds a pipeline not yet built waits for it there
/// (<see cref="Resolve"/>); the waiting thread builds one itself, synchronously, when no lane has taken it, and when its
/// wait has lasted <see cref="HelpAfter"/> while another bound pipeline waits for a lane: a third compile beside Dawn's
/// two.</para>
/// <para>Dawn starts its second worker thread only when a task is posted while another is still waiting, which a
/// caller that posts one request at a time never does. The first time <see cref="PrimingBurst"/> bound pipelines wait
/// for a lane with none taken, all of them go to Dawn at once; the second thread then stays.</para>
/// <para>Reports: a pipeline is reported once built, with the time this thread spent on it. Dawn looks the pipeline
/// cache up on the thread that builds, so lookups are counted from the first build that starts with none running to
/// the moment none runs: a pipeline built alone gets its own outcome, and pipelines built together get theirs when
/// every lookup among them was a hit, or every one a miss, and <see cref="PipelineCacheOutcome.Unknown"/> otherwise.</para>
/// Used from the thread that owns the device only.
/// </remarks>
internal sealed class PipelineBuilder(Instance instance, Func<(long Hits, long Misses)> cacheLookups,
    Action<DeferredPipeline, PipelineCacheOutcome> report)
{
    /// <summary>Requests with Dawn at a time: its worker threads.</summary>
    internal const int Lanes = 2;

    /// <summary>Requests posted at once, one time, to start Dawn's second worker thread.</summary>
    internal const int PrimingBurst = 3;

    /// <summary>How long a wait lasts before the waiting thread builds another bound pipeline no lane has taken.</summary>
    internal static readonly TimeSpan HelpAfter = TimeSpan.FromMilliseconds(50);

    private const ulong WaitSliceNs = 10_000_000UL;

    /// <summary>How long <see cref="ReleaseAbandoned"/> waits for builds a destroyed device no longer runs.</summary>
    private static readonly TimeSpan s_abandonedTimeout = TimeSpan.FromSeconds(5);

    private readonly List<DeferredPipeline> _unbound = [];
    private readonly List<DeferredPipeline> _bound = [];
    private readonly List<DeferredPipeline> _building = [];
    private readonly List<DeferredPipeline> _built = [];
    private bool _primed;
    private TimeSpan _requesting;
    private bool _resolving;
    private bool _batchOpen;
    private int _batchMembers;
    private (long Hits, long Misses) _batchLookups;

    /// <summary>Some pipeline waits for a stream to bind it.</summary>
    public bool HasUnbound => _unbound.Count > 0;

    /// <summary>Some bound pipeline waits for a lane, or Dawn holds a build.</summary>
    public bool IsBusy => _bound.Count > 0 || _building.Count > 0;

    /// <summary>Requests Dawn holds now, for tests.</summary>
    internal int BuildingCount => _building.Count;

    /// <summary>Requests handed to Dawn so far, for tests.</summary>
    internal int Requests { get; private set; }

    /// <summary>Calls to <see cref="Resolve"/> for a pipeline Dawn was building, for tests.</summary>
    internal int WaitsForBuilding { get; private set; }

    /// <summary>Runs where <see cref="Resolve"/> starts to wait for a pipeline Dawn holds, for tests.</summary>
    internal Action? WaitStarting { get; set; }

    /// <summary>Queues a pipeline until a stream binds it.</summary>
    public void Add(DeferredPipeline pipeline)
    {
        pipeline.Queue = this;
        _unbound.Add(pipeline);
    }

    /// <summary>A stream about to be executed binds <paramref name="pipeline"/>: it goes to Dawn before every pipeline
    /// no stream has bound, after those bound before it.</summary>
    /// <returns>Whether it was queued and no stream had bound it before.</returns>
    public bool Need(DeferredPipeline pipeline)
    {
        if (pipeline.Needed || pipeline.State != DeferredPipeline.Stage.Queued) return false;
        pipeline.Needed = true;
        _unbound.Remove(pipeline);
        _bound.Add(pipeline);
        return true;
    }

    /// <summary>Takes a pipeline destroyed while queued out of the queue.</summary>
    public void Drop(DeferredPipeline pipeline)
    {
        if (!_unbound.Remove(pipeline)) _bound.Remove(pipeline);
    }

    /// <summary>Retires what Dawn finished, hands it the next bound pipelines, and reports what was built.</summary>
    public void Pump()
    {
        Retire(0);
        if (!_primed && _building.Count == 0 && _bound.Count >= PrimingBurst)
        {
            _primed = true;
            for (var i = 0; i < PrimingBurst; i++) Start(_bound[0]);
        }
        while (_building.Count < Lanes && _bound.Count > 0) Start(_bound[0]);
        ReportIfIdle();
    }

    /// <summary>Returns once <paramref name="pipeline"/> is built, building it here when no lane has taken it.</summary>
    public void Resolve(DeferredPipeline pipeline)
    {
        var started = Stopwatch.GetTimestamp();
        // Time this thread spent building or requesting pipelines meanwhile, which each of those counts as its own.
        var elsewhere = TimeSpan.Zero;
        var requesting = _requesting;
        if (pipeline.State == DeferredPipeline.Stage.Building)
        {
            WaitsForBuilding++;
            WaitStarting?.Invoke();
        }
        // What is built meanwhile is reported once this wait is added to the pipeline it was for.
        _resolving = true;
        try
        {
            Need(pipeline);
            Pump();
            WaitFor(pipeline, started, ref elsewhere);
        }
        finally
        {
            _resolving = false;
        }
        pipeline.Spent += Stopwatch.GetElapsedTime(started) - elsewhere - (_requesting - requesting);
        ReportIfIdle();
    }

    private void WaitFor(DeferredPipeline pipeline, long started, ref TimeSpan elsewhere)
    {
        while (pipeline.State != DeferredPipeline.Stage.Built)
        {
            switch (pipeline.State)
            {
                case DeferredPipeline.Stage.Queued:
                    _bound.Remove(pipeline);
                    elsewhere += BuildHere(pipeline);
                    break;
                case DeferredPipeline.Stage.Failed:
                    elsewhere += BuildHere(pipeline);
                    break;
                case DeferredPipeline.Stage.Building:
                    if (Stopwatch.GetElapsedTime(started) - elsewhere > HelpAfter && _bound.Count > 0)
                    {
                        var other = _bound[0];
                        _bound.RemoveAt(0);
                        elsewhere += BuildHere(other);
                    }
                    else
                    {
                        Retire(WaitSliceNs);
                    }
                    break;
                default:
                    throw new InvalidOperationException("The pipeline was destroyed before it was built.");
            }
            Pump();
        }
    }

    /// <summary>Drops everything queued, and what Dawn is still building once it ends.</summary>
    /// <remarks>Waits for nothing: destroying the device waits for the builds Dawn has started, and with nothing built
    /// before a stream binds it, those are only builds a stream started and then failed before waiting for.
    /// <see cref="ReleaseAbandoned"/> then releases them.</remarks>
    public void Shutdown()
    {
        Retire(0);
        Abandon(_unbound);
        Abandon(_bound);
        Abandon(_building);
        _unbound.Clear();
        _bound.Clear();
        _built.Clear();
    }

    /// <summary>Releases the pipelines Dawn was still building at <see cref="Shutdown"/>, after the device was destroyed.</summary>
    /// <remarks>Each would otherwise keep the device, and with it the instance, for the life of the process.</remarks>
    public void ReleaseAbandoned()
    {
        var started = Stopwatch.GetTimestamp();
        while (_building.Count > 0 && Stopwatch.GetElapsedTime(started) < s_abandonedTimeout) Retire(WaitSliceNs);
    }

    private static void Abandon(List<DeferredPipeline> pipelines)
    {
        foreach (var pipeline in pipelines)
        {
            // Out of the queue first, so abandoning it leaves the list being walked as it is.
            pipeline.Queue = null;
            pipeline.Abandon();
        }
    }

    private void Start(DeferredPipeline pipeline)
    {
        _bound.Remove(pipeline);
        OpenBatch();
        var started = Stopwatch.GetTimestamp();
        try
        {
            pipeline.Request();
            Requests++;
        }
        finally
        {
            var took = Stopwatch.GetElapsedTime(started);
            pipeline.Spent += took;
            _requesting += took;
        }
        _building.Add(pipeline);
    }

    /// <returns>The time it took.</returns>
    private TimeSpan BuildHere(DeferredPipeline pipeline)
    {
        OpenBatch();
        var started = Stopwatch.GetTimestamp();
        TimeSpan took;
        try
        {
            pipeline.Build();
        }
        finally
        {
            took = Stopwatch.GetElapsedTime(started);
            pipeline.Spent += took;
        }
        _built.Add(pipeline);
        return took;
    }

    /// <summary>Waits up to <paramref name="timeoutNs"/> for any build Dawn holds, then retires every finished one.</summary>
    private void Retire(ulong timeoutNs)
    {
        var count = _building.Count;
        if (count == 0) return;
        Span<FutureWaitInfo> waits = stackalloc FutureWaitInfo[PrimingBurst + Lanes];
        for (var i = 0; i < count; i++) waits[i] = new FutureWaitInfo { Future = _building[i].Future };
        var status = instance.WaitAny(waits[..count], timeoutNs);
        if (status is not (WaitStatus.Success or WaitStatus.TimedOut))
            throw new InvalidOperationException($"Waiting for Dawn's pipeline builds failed: {status}.");
        for (var i = 0; i < _building.Count;)
        {
            var pipeline = _building[i];
            if (!pipeline.TryComplete())
            {
                i++;
                continue;
            }
            _building.RemoveAt(i);
            if (pipeline.State == DeferredPipeline.Stage.Built) _built.Add(pipeline);
        }
    }

    private void OpenBatch()
    {
        if (!_batchOpen)
        {
            _batchOpen = true;
            _batchMembers = 0;
            _batchLookups = cacheLookups();
        }
        _batchMembers++;
    }

    private void ReportIfIdle()
    {
        if (_resolving || !_batchOpen || _building.Count > 0) return;
        var (hits, misses) = cacheLookups();
        hits -= _batchLookups.Hits;
        misses -= _batchLookups.Misses;
        var outcome = (hits, misses) switch
        {
            (0, 0) => PipelineCacheOutcome.Unknown,
            (_, 0) => PipelineCacheOutcome.Hit,
            (0, _) => PipelineCacheOutcome.Miss,
            _ => _batchMembers == 1 ? PipelineCacheOutcome.Partial : PipelineCacheOutcome.Unknown,
        };
        _batchOpen = false;
        foreach (var pipeline in _built)
        {
            if (pipeline.Report is not null) report(pipeline, outcome);
        }
        _built.Clear();
    }
}
