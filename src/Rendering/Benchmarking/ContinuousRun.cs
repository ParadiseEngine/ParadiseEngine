using System.Diagnostics;

namespace Paradise.Rendering.Benchmarking;

/// <summary>The renderer's frame counters and per-frame timings, which a continuous run polls between frames.</summary>
/// <remarks>The members of <see cref="IReadbackRenderer"/> that never wait; an interface of its own so the run's
/// bookkeeping can be tested against a scripted GPU.</remarks>
internal interface IFrameSignals
{
    ulong SubmittedFrames { get; }

    ulong CompletedFrames { get; }

    FrameTimingStatus TryReadPassTimings(ulong frame, out FramePassTimings timings);
}

/// <summary>A renderer's frame signals.</summary>
internal sealed class RendererSignals(IReadbackRenderer renderer) : IFrameSignals
{
    public ulong SubmittedFrames => renderer.SubmittedFrames;

    public ulong CompletedFrames => renderer.CompletedFrames;

    public FrameTimingStatus TryReadPassTimings(ulong frame, out FramePassTimings timings) => renderer.TryReadPassTimings(frame, out timings);
}

/// <summary>How a continuous run goes.</summary>
/// <param name="Warmup">Frames rendered first and not measured, in flight like the rest.</param>
/// <param name="Frames">Frames measured.</param>
/// <param name="Observe">Poll completion and read pass timings between frames; off for the control run, which only
/// times the loop.</param>
/// <param name="ReadTimings">Read each measured frame's pass timings, which the frames must have recorded.</param>
/// <param name="StallFactor">An interval longer than this many medians is a stall.</param>
internal sealed record ContinuousSettings(int Warmup, int Frames, bool Observe, bool ReadTimings, double StallFactor = 2.0)
{
    /// <summary>How long the run waits after its last frame for every measured frame to finish and be read.</summary>
    public TimeSpan DrainTimeout { get; init; } = TimeSpan.FromSeconds(60);
}

/// <summary>The frame counts continuous mode uses where the command line names none, in both tools.</summary>
internal static class ContinuousDefaults
{
    /// <summary>Measured frames: tail percentiles need more than a median does, and the p99 of 600 rests on six.</summary>
    public const int Frames = 600;

    /// <summary>Warm-up frames. The JIT keeps compiling a frame's code for its first few dozen frames: on the
    /// RX 6900 XT, after 10 warm-up frames the first measured frames stalled with 14-31 ms of graph compile, and after 60
    /// they did not.</summary>
    public const int Warmup = 60;

    /// <summary>The frames and warm-up a continuous run uses: <paramref name="frames"/> and <paramref name="warmup"/>
    /// where <paramref name="args"/> (<c>--name value</c> pairs) give <c>--frames</c> and <c>--warmup</c>, the
    /// defaults where they do not.</summary>
    public static (int Frames, int Warmup) Apply(string[] args, int frames, int warmup) =>
        (Names(args, "--frames") ? frames : Frames, Names(args, "--warmup") ? warmup : Warmup);

    private static bool Names(string[] args, string option)
    {
        for (var i = 0; i < args.Length; i += 2)
            if (args[i] == option) return true;
        return false;
    }
}

/// <summary>Renders frame <paramref name="index"/> (warm-up included) and writes what each CPU phase took into
/// <paramref name="cpuPhases"/>, which starts zeroed.</summary>
internal delegate void ContinuousFrame(int index, Span<double> cpuPhases);

/// <summary>A frame whose interval was a stall.</summary>
/// <param name="Frame">The renderer's ID for it.</param>
/// <param name="Interval">Milliseconds from its start to the next frame's.</param>
/// <param name="CpuPhases">Its CPU phases, in the order the run was given them.</param>
internal sealed record FrameStall(ulong Frame, double Interval, double[] CpuPhases);

/// <summary>What a continuous run measured. Times are milliseconds.</summary>
/// <param name="Frames">Measured frames.</param>
/// <param name="FirstFrame">The renderer's ID of the first measured frame; zero when none was submitted.</param>
/// <param name="LastFrame">The ID of the last measured frame.</param>
/// <param name="Seconds">From the first measured frame's start to the end of the last one's loop iteration.</param>
/// <param name="FramesPerSecond">Measured frames over <paramref name="Seconds"/>.</param>
/// <param name="Interval">The p50, p95 and p99 of the frame interval, and its largest.</param>
/// <param name="StallThreshold">The interval above which a frame stalled.</param>
/// <param name="CpuP50">Each CPU phase's median.</param>
/// <param name="CpuP95">Each CPU phase's 95th percentile.</param>
/// <param name="PassSumP50">The median over the frames read of their passes' intervals added up; null when none was.</param>
/// <param name="GpuFrameP50">The median GPU frame time of the frames whose backend gave one; null when none did.</param>
/// <param name="TimingsRead">Measured frames whose pass timings were read.</param>
/// <param name="TimingsMissed">Measured frames whose pass timings the backend no longer had, or never recorded.</param>
/// <param name="Unsubmitted">Measured iterations that submitted no frame.</param>
/// <param name="Unfinished">Measured frames not seen to finish, or whose timings stayed pending, by the end of the drain.</param>
/// <param name="MaxInFlight">The most frames submitted and not yet seen finished just after a frame went out; zero when
/// the run did not observe.</param>
internal sealed record ContinuousSummary(
    int Frames, ulong FirstFrame, ulong LastFrame, double Seconds, double FramesPerSecond,
    (double P50, double P95, double P99, double Max) Interval, double StallThreshold, FrameStall[] Stalls,
    double[] CpuP50, double[] CpuP95, double? PassSumP50, double? GpuFrameP50,
    int TimingsRead, int TimingsMissed, int Unsubmitted, int Unfinished, ulong MaxInFlight);

/// <summary>Renders frames back to back, as many in flight as the renderer allows, and observes each one finish
/// without stalling the next (#526).</summary>
/// <remarks>Each measured frame is known by the ID the renderer gave it. Between frames the run polls which frames
/// finished and reads the pass timings of those that did; nothing waits for the GPU until every frame has been
/// rendered. The frame interval is from one frame's start to the next's, as a game measures its delta time: with a
/// bounded number in flight it is the GPU's pace when the GPU is the slower, and the CPU's otherwise.</remarks>
internal sealed class ContinuousRun
{
    private readonly IFrameSignals _signals;
    private readonly ContinuousSettings _settings;
    private readonly int _phases;
    private readonly Func<long> _now;
    private readonly double _ticksPerMs;
    private readonly ulong[] _ids;
    private readonly long[] _starts;
    private readonly double[] _cpu;
    private readonly bool[] _finished;
    private readonly double[] _passSums;
    private readonly double[] _gpuFrames;
    private readonly FrameTimingStatus[] _timing;
    private int _submitted;
    private int _nextFinish;
    private int _nextTiming;
    private ulong _lastId;
    private ulong _maxInFlight;
    private long _end;

    private ContinuousRun(IFrameSignals signals, ContinuousSettings settings, int phases, Func<long> now, long ticksPerSecond)
    {
        if (settings.Frames < 1) throw new ArgumentOutOfRangeException(nameof(settings), "A run measures at least one frame.");
        _signals = signals;
        _settings = settings;
        _phases = phases;
        _now = now;
        _ticksPerMs = ticksPerSecond / 1000.0;
        _ids = new ulong[settings.Frames];
        _starts = new long[settings.Frames];
        _cpu = new double[settings.Frames * phases];
        _finished = new bool[settings.Frames];
        _passSums = new double[settings.Frames];
        _gpuFrames = new double[settings.Frames];
        _timing = new FrameTimingStatus[settings.Frames];
        _gpuFrames.AsSpan().Fill(double.NaN);
    }

    /// <summary>Runs <paramref name="settings"/>' frames through <paramref name="frame"/> and summarizes them.</summary>
    /// <param name="phases">How many CPU phases <paramref name="frame"/> reports.</param>
    /// <param name="now">The clock, in ticks of <paramref name="ticksPerSecond"/>; <see cref="Stopwatch"/>'s by default.</param>
    public static ContinuousSummary Execute(IFrameSignals signals, ContinuousSettings settings, int phases, ContinuousFrame frame,
        Func<long>? now = null, long ticksPerSecond = 0)
    {
        if (now is not null && ticksPerSecond <= 0)
            throw new ArgumentOutOfRangeException(nameof(ticksPerSecond), ticksPerSecond, "A clock of its own needs its tick rate.");
        var run = new ContinuousRun(signals, settings, phases, now ?? Stopwatch.GetTimestamp, now is null ? Stopwatch.Frequency : ticksPerSecond);
        var cpu = new double[phases];
        for (var i = 0; i < settings.Warmup + settings.Frames; i++)
        {
            var measured = i - settings.Warmup;
            var start = run._now();
            var before = signals.SubmittedFrames;
            Array.Clear(cpu);
            frame(i, cpu);
            if (measured >= 0) run.Record(measured, start, signals.SubmittedFrames, before, cpu);
            if (settings.Observe) run.Observe();
        }
        run._end = run._now();
        run.Drain();
        return run.Summarize();
    }

    private void Record(int index, long start, ulong id, ulong before, ReadOnlySpan<double> cpu)
    {
        _starts[index] = start;
        _ids[index] = id > before ? id : 0;
        cpu.CopyTo(_cpu.AsSpan(index * _phases, _phases));
        _submitted = index + 1;
        if (id > before) _lastId = id;
    }

    /// <summary>Notes which measured frames finished and reads the timings of those that did, without waiting.</summary>
    /// <returns>True when every measured frame submitted so far is accounted for.</returns>
    private bool Observe()
    {
        var completed = _signals.CompletedFrames;
        if (_lastId > completed) _maxInFlight = Math.Max(_maxInFlight, _lastId - completed);
        while (_nextFinish < _submitted && (_ids[_nextFinish] == 0 || _ids[_nextFinish] <= completed))
        {
            _finished[_nextFinish] = _ids[_nextFinish] != 0;
            _nextFinish++;
        }
        while (_nextTiming < _nextFinish)
        {
            var id = _ids[_nextTiming];
            if (id == 0 || !_settings.ReadTimings)
            {
                _timing[_nextTiming++] = FrameTimingStatus.Missed;
                continue;
            }
            var status = _signals.TryReadPassTimings(id, out var timings);
            if (status == FrameTimingStatus.Pending) break;
            _timing[_nextTiming] = status;
            if (status == FrameTimingStatus.Read)
            {
                _passSums[_nextTiming] = timings.Passes.Sum();
                if (timings.Frame is { } gpu) _gpuFrames[_nextTiming] = gpu;
            }
            _nextTiming++;
        }
        return _nextTiming == _submitted;
    }

    private void Drain()
    {
        var clock = Stopwatch.StartNew();
        while (!Observe() && clock.Elapsed < _settings.DrainTimeout) Thread.Yield();
    }

    private ContinuousSummary Summarize()
    {
        var frames = _settings.Frames;
        var intervals = new double[frames];
        for (var i = 0; i < frames; i++)
            intervals[i] = ((i + 1 < frames ? _starts[i + 1] : _end) - _starts[i]) / _ticksPerMs;
        var sorted = FrameStatistics.Sorted(intervals);
        var p50 = FrameStatistics.Percentile(sorted, 50);
        var stalls = FrameStatistics.Stalls(intervals, p50, _settings.StallFactor)
            .Select(i => new FrameStall(_ids[i], intervals[i], _cpu.AsSpan(i * _phases, _phases).ToArray()))
            .ToArray();

        var cpuP50 = new double[_phases];
        var cpuP95 = new double[_phases];
        var phase = new double[frames];
        for (var p = 0; p < _phases; p++)
        {
            for (var i = 0; i < frames; i++) phase[i] = _cpu[i * _phases + p];
            var sortedPhase = FrameStatistics.Sorted(phase);
            cpuP50[p] = FrameStatistics.Percentile(sortedPhase, 50);
            cpuP95[p] = FrameStatistics.Percentile(sortedPhase, 95);
        }

        var read = new List<double>();
        var gpu = new List<double>();
        var timingsRead = 0;
        var missed = 0;
        var unfinished = 0;
        var unsubmitted = 0;
        for (var i = 0; i < frames; i++)
        {
            if (_ids[i] == 0) unsubmitted++;
            else if (!_finished[i] || i >= _nextTiming) unfinished++;
            else if (_settings.ReadTimings && _timing[i] == FrameTimingStatus.Missed) missed++;
            if (i >= _nextTiming || _timing[i] != FrameTimingStatus.Read) continue;
            timingsRead++;
            read.Add(_passSums[i]);
            if (!double.IsNaN(_gpuFrames[i])) gpu.Add(_gpuFrames[i]);
        }

        var seconds = (_end - _starts[0]) / _ticksPerMs / 1000.0;
        return new ContinuousSummary(
            frames, FirstId(), _lastId, seconds, seconds > 0 ? frames / seconds : double.PositiveInfinity,
            (p50, FrameStatistics.Percentile(sorted, 95), FrameStatistics.Percentile(sorted, 99), sorted[^1]),
            p50 * _settings.StallFactor, stalls, cpuP50, cpuP95,
            read.Count > 0 ? FrameStatistics.Percentile(FrameStatistics.Sorted([.. read]), 50) : null,
            gpu.Count > 0 ? FrameStatistics.Percentile(FrameStatistics.Sorted([.. gpu]), 50) : null,
            timingsRead, missed, unsubmitted, unfinished, _settings.Observe ? _maxInFlight : 0);
    }

    private ulong FirstId()
    {
        foreach (var id in _ids)
            if (id != 0) return id;
        return 0;
    }
}
