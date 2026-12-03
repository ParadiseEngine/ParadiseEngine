using System.Buffers;
using System.Diagnostics;

namespace Paradise.Rendering.Vulkan.Test;

/// <summary>Per-pass timestamps measure each pass alone: a pass's interval begins when the work before it has
/// finished, so the passes of a frame add up to no more than the frame (#486).</summary>
public class PassTimingGpuTests
{
    [Test]
    public async Task a_pass_after_a_slow_one_is_timed_without_its_wait()
    {
        using var renderer = VulkanTest.CreateOrSkip(1024, 1024);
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
            // The light pass loads what the slow one wrote, so it begins behind a barrier that waits for it.
            var passes = new RenderPassDesc[2];
            passes[0] = new RenderPassDesc(1);
            passes[0][0] = new ColorAttachmentDesc(RenderViewHandle.Invalid, LoadOp.Clear, StoreOp.Store, ColorRgba.Black);
            passes[1] = new RenderPassDesc(1);
            passes[1][0] = new ColorAttachmentDesc(RenderViewHandle.Invalid, LoadOp.Load, StoreOp.Store, ColorRgba.Black);
            var writer = new ArrayBufferWriter<RenderCommand>(8);
            var encoder = new RenderCommandEncoder(writer);
            encoder.BeginPass(0);
            encoder.SetPipeline(heavy);
            encoder.Draw(new DrawCommand(3, 1, 0, 0));
            encoder.EndPass();
            encoder.BeginPass(1);
            encoder.SetPipeline(light);
            encoder.Draw(new DrawCommand(3, 1, 0, 0));
            encoder.EndPass();
            var stream = new RenderCommandStream(writer.WrittenMemory, passes);

            // Once untimed, so pipeline creation and first-use costs are out of the timed frame.
            renderer.Submit(in stream);
            renderer.ReadbackColor(out _, out _);

            renderer.PassTimingEnabled = true;
            var clock = Stopwatch.StartNew();
            renderer.Submit(in stream);
            var timings = renderer.ReadPassTimings();
            var wall = clock.Elapsed.TotalMilliseconds;
            renderer.PassTimingEnabled = false;

            await Assert.That(timings.Length).IsEqualTo(2);
            await Assert.That(timings[0]).IsGreaterThan(0d);
            // Measured before the fix on an RX 6900 XT: the light pass reported the slow pass's time again.
            await Assert.That(timings[1]).IsLessThan(timings[0] * 0.5);
            // Both passes ran inside the submission the clock spanned.
            await Assert.That(timings[0] + timings[1]).IsLessThanOrEqualTo(wall * 1.05 + 0.05);
        }
        finally
        {
            renderer.DestroyPipeline(heavy);
            renderer.DestroyPipeline(light);
        }
    }
}
