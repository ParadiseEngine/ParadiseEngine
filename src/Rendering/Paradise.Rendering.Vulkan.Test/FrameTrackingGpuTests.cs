using System.Buffers;
using System.Diagnostics;

namespace Paradise.Rendering.Vulkan.Test;

/// <summary>Frames in flight on a headless target, numbered and seen to finish from the timeline semaphore, and their
/// timings read by frame without waiting (#526).</summary>
public class FrameTrackingGpuTests
{
    [Test]
    public async Task frames_are_numbered_kept_within_the_bound_and_seen_to_finish_without_waiting()
    {
        using var renderer = VulkanTest.CreateOrSkip(16, 16, new VulkanRendererOptions { HeadlessFramesInFlight = 2 });
        if (renderer is null) return;
        var frame = new ClearFrame(new ColorRgba(0, 0, 1, 1));

        await Assert.That(renderer.SubmittedFrames).IsEqualTo(0UL);
        await Assert.That(renderer.CompletedFrames).IsEqualTo(0UL);
        for (var i = 1UL; i <= 12; i++)
        {
            renderer.Submit(frame.Record());
            await Assert.That(renderer.SubmittedFrames).IsEqualTo(i);
            var completed = renderer.CompletedFrames;
            await Assert.That(completed).IsLessThanOrEqualTo(i);
            await Assert.That(completed + 2).IsGreaterThanOrEqualTo(i);
        }

        var clock = Stopwatch.StartNew();
        while (renderer.CompletedFrames < 12 && clock.Elapsed < TimeSpan.FromSeconds(60)) Thread.Yield();
        await Assert.That(renderer.CompletedFrames).IsEqualTo(12UL);
    }

    [Test]
    public async Task a_readback_between_frames_does_not_count_as_a_frame()
    {
        using var renderer = VulkanTest.CreateOrSkip(16, 16);
        if (renderer is null) return;

        renderer.Submit(new ClearFrame(new ColorRgba(1, 0, 0, 1)).Record());
        renderer.ReadbackColor(out _, out _);

        await Assert.That(renderer.SubmittedFrames).IsEqualTo(1UL);
        await Assert.That(renderer.CompletedFrames).IsEqualTo(1UL);
    }

    [Test]
    public async Task a_frame_s_time_spans_its_passes_and_its_timings_are_read_by_id()
    {
        using var renderer = VulkanTest.CreateOrSkip(512, 512, new VulkanRendererOptions { HeadlessFramesInFlight = 2 });
        if (renderer is null) return;
        if (!renderer.SupportsPassTiming)
        {
            GpuRequirement.Skip("This Vulkan device has no timestamps.");
            return;
        }

        var program = VulkanTest.Load("timedPasses");
        var heavy = renderer.CreatePipeline(program, renderer.ColorFormat, fragmentEntryPoint: "fsHeavy");
        var light = renderer.CreatePipeline(program, renderer.ColorFormat, fragmentEntryPoint: "fsLight");
        try
        {
            var stream = TwoPasses(heavy, light, out var writer);
            renderer.Submit(in stream);
            await Assert.That(renderer.TryReadPassTimings(1, out _)).IsEqualTo(FrameTimingStatus.Missed);

            renderer.PassTimingEnabled = true;
            renderer.Submit(in stream);
            renderer.Submit(in stream);
            renderer.PassTimingEnabled = false;
            GC.KeepAlive(writer);

            foreach (var id in new[] { 2UL, 3UL })
            {
                var clock = Stopwatch.StartNew();
                FrameTimingStatus status;
                FramePassTimings timings;
                while ((status = renderer.TryReadPassTimings(id, out timings)) == FrameTimingStatus.Pending && clock.Elapsed < TimeSpan.FromSeconds(60))
                    Thread.Yield();
                await Assert.That(status).IsEqualTo(FrameTimingStatus.Read);
                await Assert.That(timings.Passes.Length).IsEqualTo(2);
                // One queue, and each pass's interval begins when the one before it ended: the frame holds both.
                await Assert.That(timings.Frame).IsNotNull();
                await Assert.That(timings.Frame!.Value).IsGreaterThanOrEqualTo((timings.Passes[0] + timings.Passes[1]) * 0.999);
            }
            await Assert.That(renderer.ReadPassTimings().Length).IsEqualTo(2);
        }
        finally
        {
            renderer.DestroyPipeline(heavy);
            renderer.DestroyPipeline(light);
        }
    }

    [Test]
    public async Task timings_left_unread_for_more_than_eight_timed_frames_are_missed()
    {
        using var renderer = VulkanTest.CreateOrSkip(16, 16);
        if (renderer is null) return;
        if (!renderer.SupportsPassTiming)
        {
            GpuRequirement.Skip("This Vulkan device has no timestamps.");
            return;
        }
        var frame = new ClearFrame(new ColorRgba(0, 0, 1, 1));
        renderer.PassTimingEnabled = true;
        for (var i = 0; i < 10; i++) renderer.Submit(frame.Record());
        renderer.ReadbackColor(out _, out _);

        await Assert.That(renderer.TryReadPassTimings(1, out _)).IsEqualTo(FrameTimingStatus.Missed);
        await Assert.That(renderer.TryReadPassTimings(10, out var last)).IsEqualTo(FrameTimingStatus.Read);
        await Assert.That(last.Passes.Length).IsEqualTo(1);
        await Assert.That(() => renderer.TryReadPassTimings(11, out _)).Throws<ArgumentOutOfRangeException>();
    }

    private static RenderCommandStream TwoPasses(PipelineHandle first, PipelineHandle second, out ArrayBufferWriter<RenderCommand> writer)
    {
        var passes = new RenderPassDesc[2];
        passes[0] = new RenderPassDesc(1);
        passes[0][0] = new ColorAttachmentDesc(RenderViewHandle.Invalid, LoadOp.Clear, StoreOp.Store, ColorRgba.Black);
        passes[1] = new RenderPassDesc(1);
        passes[1][0] = new ColorAttachmentDesc(RenderViewHandle.Invalid, LoadOp.Load, StoreOp.Store, ColorRgba.Black);
        writer = new ArrayBufferWriter<RenderCommand>(8);
        var encoder = new RenderCommandEncoder(writer);
        encoder.BeginPass(0);
        encoder.SetPipeline(first);
        encoder.Draw(new DrawCommand(3, 1, 0, 0));
        encoder.EndPass();
        encoder.BeginPass(1);
        encoder.SetPipeline(second);
        encoder.Draw(new DrawCommand(3, 1, 0, 0));
        encoder.EndPass();
        return new RenderCommandStream(writer.WrittenMemory, passes);
    }
}
