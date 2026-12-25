using System.Diagnostics;
using TUnit.Core;

namespace Paradise.Rendering.WebGPU.Test;

/// <summary>Frames in flight on a headless target, numbered and seen to finish without a blocking readback (#526).</summary>
[NotInParallel]
public class FrameTrackingTests
{
    [Test]
    public async Task frames_are_numbered_kept_within_the_bound_and_seen_to_finish_without_waiting()
    {
        using var renderer = CreateOrSkip(new WebGpuRendererOptions { HeadlessFramesInFlight = 2 });
        if (renderer is null) return;
        var frame = new ClearFrame(new ColorRgba(0, 0, 1, 1));

        await Assert.That(renderer.SubmittedFrames).IsEqualTo(0UL);
        await Assert.That(renderer.CompletedFrames).IsEqualTo(0UL);
        for (var i = 1UL; i <= 12; i++)
        {
            renderer.Submit(frame.Record());
            await Assert.That(renderer.SubmittedFrames).IsEqualTo(i);
            var completed = renderer.CompletedFrames;
            // Pacing waited for the frame two back before this one went out.
            await Assert.That(completed).IsLessThanOrEqualTo(i);
            await Assert.That(completed + 2).IsGreaterThanOrEqualTo(i);
        }

        await Assert.That(PollUntilCompleted(renderer, 12)).IsTrue();
    }

    [Test]
    public async Task one_frame_in_flight_stays_the_default()
    {
        using var renderer = CreateOrSkip(new WebGpuRendererOptions());
        if (renderer is null) return;
        var frame = new ClearFrame(new ColorRgba(0, 0, 1, 1));

        for (var i = 1UL; i <= 4; i++)
        {
            renderer.Submit(frame.Record());
            await Assert.That(renderer.CompletedFrames + 1).IsGreaterThanOrEqualTo(i);
        }
    }

    [Test]
    public async Task pass_timings_are_read_by_frame_after_the_frame_finishes()
    {
        using var renderer = CreateOrSkip(new WebGpuRendererOptions { HeadlessFramesInFlight = 2 });
        if (renderer is null) return;
        var frame = new ClearFrame(new ColorRgba(0, 0, 1, 1));
        renderer.Submit(frame.Record());
        // Untimed frames, and every frame of a build without profiling, are missed rather than pending forever.
        await Assert.That(renderer.TryReadPassTimings(1, out _)).IsEqualTo(FrameTimingStatus.Missed);
        if (!renderer.SupportsPassTiming)
        {
            Skip.Test("Requires timestamp queries and -p:ParadiseProfiling=true.");
            return;
        }

        renderer.PassTimingEnabled = true;
        for (var i = 0; i < 3; i++) renderer.Submit(frame.Record());
        renderer.PassTimingEnabled = false;
        for (var id = 2UL; id <= 4; id++)
        {
            var read = ReadWhenFinished(renderer, id, out var timings);
            await Assert.That(read).IsEqualTo(FrameTimingStatus.Read);
            await Assert.That(timings.Passes.Length).IsEqualTo(1);
            await Assert.That(timings.Passes[0]).IsGreaterThanOrEqualTo(0d);
            await Assert.That(timings.Frame).IsNull();
        }
        // The last timed frame is also what the blocking read gives.
        await Assert.That(renderer.ReadPassTimings().Length).IsEqualTo(1);
    }

    [Test]
    public async Task timings_left_unread_for_more_than_eight_timed_frames_are_missed()
    {
        using var renderer = CreateOrSkip(new WebGpuRendererOptions());
        if (renderer is null) return;
        if (!renderer.SupportsPassTiming)
        {
            Skip.Test("Requires timestamp queries and -p:ParadiseProfiling=true.");
            return;
        }
        var frame = new ClearFrame(new ColorRgba(0, 0, 1, 1));
        renderer.PassTimingEnabled = true;
        for (var i = 0; i < 10; i++) renderer.Submit(frame.Record());

        await Assert.That(renderer.TryReadPassTimings(1, out _)).IsEqualTo(FrameTimingStatus.Missed);
        await Assert.That(ReadWhenFinished(renderer, 10, out _)).IsEqualTo(FrameTimingStatus.Read);
    }

    [Test]
    public async Task asking_for_a_frame_not_yet_submitted_throws()
    {
        using var renderer = CreateOrSkip(new WebGpuRendererOptions());
        if (renderer is null) return;
        renderer.Submit(new ClearFrame(new ColorRgba(0, 0, 0, 1)).Record());

        await Assert.That(() => renderer.TryReadPassTimings(0, out _)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => renderer.TryReadPassTimings(2, out _)).Throws<ArgumentOutOfRangeException>();
    }

    /// <summary>The shape of #287's handle regression, for observing frames: every frame's completion polled and its
    /// timings read, with two frames in flight.</summary>
    [Test]
    public async Task observing_every_frame_keeps_native_handles_bounded()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("This regression measures Windows native handles.");
            return;
        }
        using var renderer = CreateOrSkip(new WebGpuRendererOptions { HeadlessFramesInFlight = 2 });
        if (renderer is null) return;
        renderer.PassTimingEnabled = renderer.SupportsPassTiming;
        var clear = new ClearFrame(new ColorRgba(0, 0, 0, 1));
        var unread = new Queue<ulong>();
        void Frame()
        {
            renderer.Submit(clear.Record());
            unread.Enqueue(renderer.SubmittedFrames);
            var completed = renderer.CompletedFrames;
            while (unread.TryPeek(out var id) && id <= completed)
            {
                if (renderer.TryReadPassTimings(id, out _) == FrameTimingStatus.Pending) break;
                unread.Dequeue();
            }
        }
        for (var i = 0; i < 250; i++) Frame();
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        var before = process.HandleCount;
        for (var i = 0; i < 2000; i++) Frame();
        process.Refresh();
        await Assert.That(process.HandleCount - before).IsLessThan(128);
    }

    private static bool PollUntilCompleted(IReadbackRenderer renderer, ulong frame)
    {
        var clock = Stopwatch.StartNew();
        while (renderer.CompletedFrames < frame)
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(60)) return false;
            Thread.Yield();
        }
        return true;
    }

    private static FrameTimingStatus ReadWhenFinished(IReadbackRenderer renderer, ulong frame, out FramePassTimings timings)
    {
        var clock = Stopwatch.StartNew();
        FrameTimingStatus status;
        while ((status = renderer.TryReadPassTimings(frame, out timings)) == FrameTimingStatus.Pending && clock.Elapsed < TimeSpan.FromSeconds(60))
            Thread.Yield();
        return status;
    }

    private static WebGpuRenderer? CreateOrSkip(WebGpuRendererOptions options)
    {
        try
        {
            return GpuRequirement.Accept(WebGpuRenderer.CreateHeadless(options with { PipelineCache = null }, 16, 16));
        }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip(error.Message);
            return null;
        }
    }
}
