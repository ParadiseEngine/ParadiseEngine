using Paradise.Rendering.Benchmarking;

namespace Paradise.Rendering.Test;

/// <summary>The continuous mode's arithmetic and bookkeeping against a scripted GPU (#526).</summary>
public class ContinuousRunTests
{
    [Test]
    public async Task percentiles_are_nearest_rank_values_that_happened()
    {
        var hundred = Enumerable.Range(1, 100).Select(v => (double)v).ToArray();

        await Assert.That(FrameStatistics.Percentile(hundred, 50)).IsEqualTo(50d);
        await Assert.That(FrameStatistics.Percentile(hundred, 95)).IsEqualTo(95d);
        await Assert.That(FrameStatistics.Percentile(hundred, 99)).IsEqualTo(99d);
        await Assert.That(FrameStatistics.Percentile(hundred, 100)).IsEqualTo(100d);
        // Twenty frames: the 95th percentile is the 19th, and below 100 frames the 99th is the slowest.
        var twenty = hundred[..20];
        await Assert.That(FrameStatistics.Percentile(twenty, 95)).IsEqualTo(19d);
        await Assert.That(FrameStatistics.Percentile(twenty, 99)).IsEqualTo(20d);
        await Assert.That(FrameStatistics.Percentile([4d, 7d, 9d], 50)).IsEqualTo(7d);
        await Assert.That(FrameStatistics.Percentile([4d, 7d], 50)).IsEqualTo(4d);
        await Assert.That(FrameStatistics.Percentile([3d], 99)).IsEqualTo(3d);
    }

    [Test]
    public async Task a_percentile_of_nothing_or_out_of_range_throws()
    {
        await Assert.That(() => FrameStatistics.Percentile([], 50)).Throws<ArgumentException>();
        await Assert.That(() => FrameStatistics.Percentile([1d], 0)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => FrameStatistics.Percentile([1d], 101)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task stalls_are_the_intervals_above_the_median_times_the_factor()
    {
        double[] intervals = [10, 10, 30, 20, 10, 25, 20.000001];

        await Assert.That(FrameStatistics.Stalls(intervals, 10, 2)).IsEquivalentTo([2, 5, 6], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(FrameStatistics.Stalls(intervals, 10, 3)).IsEmpty();
        await Assert.That(() => FrameStatistics.Stalls(intervals, 10, 1)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task every_frame_is_numbered_finished_and_read_with_frames_in_flight()
    {
        var gpu = new ScriptedGpu(framesInFlight: 2);
        var clock = 0L;
        var summary = ContinuousRun.Execute(gpu, new ContinuousSettings(Warmup: 3, Frames: 10, Observe: true, ReadTimings: true), 2,
            (index, cpu) =>
            {
                clock += 10;
                gpu.Submit();
                cpu[0] = index;
                cpu[1] = 1;
            }, () => clock, 1000);

        await Assert.That(summary.Frames).IsEqualTo(10);
        await Assert.That(summary.FirstFrame).IsEqualTo(4UL);
        await Assert.That(summary.LastFrame).IsEqualTo(13UL);
        await Assert.That(summary.TimingsRead).IsEqualTo(10);
        await Assert.That(summary.TimingsMissed + summary.Unfinished + summary.Unsubmitted).IsEqualTo(0);
        await Assert.That(summary.MaxInFlight).IsEqualTo(2UL);
        // Frames were read by their own IDs, each once, and none was read before it finished.
        await Assert.That(gpu.Read).IsEquivalentTo(Enumerable.Range(4, 10).Select(i => (ulong)i), TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(gpu.ReadEarly).IsEqualTo(0);
        await Assert.That(summary.PassSumP50).IsEqualTo(3d);
        await Assert.That(summary.GpuFrameP50).IsEqualTo(2.5d);
        // Measured frames are indices 3 to 12, whose median by nearest rank is the fifth.
        await Assert.That(summary.CpuP50[0]).IsEqualTo(7d);
        await Assert.That(summary.CpuP95[1]).IsEqualTo(1d);
    }

    [Test]
    public async Task intervals_run_from_one_frame_s_start_to_the_next_s_and_stalls_carry_their_frame()
    {
        // Ticks of 1 µs: frames of 10 ms, but the fifth measured one takes 50.
        var gpu = new ScriptedGpu(framesInFlight: 1);
        var clock = 0L;
        var summary = ContinuousRun.Execute(gpu, new ContinuousSettings(Warmup: 2, Frames: 8, Observe: true, ReadTimings: false), 1,
            (index, cpu) =>
            {
                var ms = index == 6 ? 50 : 10;
                clock += ms * 1000;
                cpu[0] = ms;
                gpu.Submit();
            }, () => clock, 1_000_000);

        await Assert.That(summary.Seconds).IsEqualTo(0.12).Within(1e-9);
        await Assert.That(summary.FramesPerSecond).IsEqualTo(8 / 0.12).Within(1e-6);
        await Assert.That(summary.Interval.P50).IsEqualTo(10d).Within(1e-9);
        await Assert.That(summary.Interval.Max).IsEqualTo(50d).Within(1e-9);
        await Assert.That(summary.Interval.P99).IsEqualTo(50d).Within(1e-9);
        await Assert.That(summary.StallThreshold).IsEqualTo(20d).Within(1e-9);
        await Assert.That(summary.Stalls.Length).IsEqualTo(1);
        await Assert.That(summary.Stalls[0].Frame).IsEqualTo(7UL);
        await Assert.That(summary.Stalls[0].CpuPhases[0]).IsEqualTo(50d);
        // Without timings nothing is counted as a missed sample, and nothing was read.
        await Assert.That(summary.TimingsMissed).IsEqualTo(0);
        await Assert.That(summary.PassSumP50).IsNull();
        await Assert.That(gpu.Read).IsEmpty();
    }

    [Test]
    public async Task samples_the_backend_no_longer_has_are_counted_missed()
    {
        var gpu = new ScriptedGpu(framesInFlight: 2) { MissedFrames = { 2, 5 } };
        var summary = ContinuousRun.Execute(gpu, new ContinuousSettings(Warmup: 0, Frames: 6, Observe: true, ReadTimings: true), 0,
            (_, _) => gpu.Submit());

        await Assert.That(summary.TimingsRead).IsEqualTo(4);
        await Assert.That(summary.TimingsMissed).IsEqualTo(2);
        await Assert.That(summary.Unfinished).IsEqualTo(0);
    }

    [Test]
    public async Task an_iteration_that_submits_nothing_is_counted_and_the_rest_still_finish()
    {
        var gpu = new ScriptedGpu(framesInFlight: 2);
        var summary = ContinuousRun.Execute(gpu, new ContinuousSettings(Warmup: 1, Frames: 5, Observe: true, ReadTimings: true), 0,
            (index, _) =>
            {
                if (index != 3) gpu.Submit();
            });

        await Assert.That(summary.Unsubmitted).IsEqualTo(1);
        await Assert.That(summary.TimingsRead).IsEqualTo(4);
        await Assert.That(summary.FirstFrame).IsEqualTo(2UL);
        await Assert.That(summary.LastFrame).IsEqualTo(5UL);
    }

    [Test]
    public async Task the_control_run_reads_nothing_between_frames_and_still_sees_every_frame_finish()
    {
        var gpu = new ScriptedGpu(framesInFlight: 2);
        var summary = ContinuousRun.Execute(gpu, new ContinuousSettings(Warmup: 2, Frames: 6, Observe: false, ReadTimings: false), 0,
            (_, _) =>
            {
                gpu.Submit();
                gpu.PollsDuringFrames = gpu.Polls;
            });

        // The polls before the last frame went out belong to the drain, after the timed loop.
        await Assert.That(gpu.PollsDuringFrames).IsEqualTo(0);
        await Assert.That(summary.Unfinished).IsEqualTo(0);
        await Assert.That(summary.MaxInFlight).IsEqualTo(0UL);
        await Assert.That(gpu.Read).IsEmpty();
    }

    [Test]
    public async Task frames_the_gpu_never_finishes_are_counted_unfinished_after_the_drain()
    {
        var gpu = new ScriptedGpu(framesInFlight: 2) { StopAfter = 3 };
        var summary = ContinuousRun.Execute(gpu, new ContinuousSettings(Warmup: 0, Frames: 5, Observe: true, ReadTimings: true)
        {
            DrainTimeout = TimeSpan.FromMilliseconds(50),
        }, 0, (_, _) => gpu.Submit());

        await Assert.That(summary.TimingsRead).IsEqualTo(3);
        await Assert.That(summary.Unfinished).IsEqualTo(2);
    }

    /// <summary>A GPU that runs frames in order, finishing a frame once the frame <c>framesInFlight</c> after it is
    /// submitted (as pacing would wait for it) or once its completion has been polled twice.</summary>
    private sealed class ScriptedGpu(int framesInFlight) : IFrameSignals
    {
        private ulong _completed;
        private int _pollsSinceSubmit;

        public ulong SubmittedFrames { get; private set; }

        public HashSet<ulong> MissedFrames { get; } = [];

        /// <summary>The GPU finishes no frame after this one.</summary>
        public ulong StopAfter { get; init; } = ulong.MaxValue;

        public List<ulong> Read { get; } = [];

        public int ReadEarly { get; private set; }

        public int Polls { get; private set; }

        public int PollsDuringFrames { get; set; }

        public ulong CompletedFrames
        {
            get
            {
                Polls++;
                if (++_pollsSinceSubmit >= 2) Finish(SubmittedFrames);
                return _completed;
            }
        }

        public void Submit()
        {
            if (SubmittedFrames >= (ulong)framesInFlight) Finish(SubmittedFrames + 1 - (ulong)framesInFlight);
            SubmittedFrames++;
            _pollsSinceSubmit = 0;
        }

        public FrameTimingStatus TryReadPassTimings(ulong frame, out FramePassTimings timings)
        {
            timings = default;
            if (frame > _completed)
            {
                ReadEarly++;
                return FrameTimingStatus.Pending;
            }
            if (MissedFrames.Contains(frame)) return FrameTimingStatus.Missed;
            Read.Add(frame);
            timings = new FramePassTimings([1, 2], 2.5);
            return FrameTimingStatus.Read;
        }

        private void Finish(ulong frame) => _completed = Math.Max(_completed, Math.Min(frame, StopAfter));
    }
}
