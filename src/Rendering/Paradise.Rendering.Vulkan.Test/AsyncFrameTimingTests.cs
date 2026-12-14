using System.Buffers;
using System.Diagnostics;

namespace Paradise.Rendering.Vulkan.Test;

/// <summary>A frame's GPU time with async compute work: measured on the graphics queue alone, and given when the
/// frame's graphics timestamps enclose the async work (#526).</summary>
[NotInParallel]
public class AsyncFrameTimingTests
{
    private const int Count = 64;

    [Test]
    public async Task the_span_runs_from_the_first_graphics_begin_to_the_last_graphics_end()
    {
        // Pass 0 graphics, 1 async (its clock is never read), 2 host, 3 graphics.
        ulong[] raw = [100, 150, 9_000, 9_500, 1, 2, 300, 420];
        var span = VulkanRenderer.FrameSpan(raw, 4, hostSlots: [2], asyncSlots: [1], validBits: 64);
        await Assert.That(span).IsEqualTo(320UL);
    }

    [Test]
    public async Task the_span_is_taken_across_a_wrap_of_the_queue_s_valid_bits()
    {
        const ulong top = (1UL << 36) - 1;
        ulong[] raw = [top - 9, top - 4, top, 20];
        await Assert.That(VulkanRenderer.FrameSpan(raw, 2, [], [], validBits: 36)).IsEqualTo(30UL);
    }

    [Test]
    public async Task a_frame_without_a_graphics_pass_has_no_span()
    {
        ulong[] raw = [10, 20, 30, 40];
        await Assert.That(VulkanRenderer.FrameSpan(raw, 2, hostSlots: [0], asyncSlots: [1], validBits: 64)).IsNull();
    }

    [Test]
    public async Task async_work_between_graphics_passes_lies_inside_the_frame_s_time()
    {
        // The last pass reads what the async pass wrote, so its segment waits for it.
        var timings = TimeOrSkip((encoder, a, b) =>
        {
            Step(encoder, b.Add, b.Group, async: false);
            Step(encoder, a.Add, a.Group, async: true);
            Step(encoder, a.Double, a.Group, async: false);
        });
        if (timings is not { } t) return;
        await Assert.That(t.Frame).IsNotNull();
        await Assert.That(t.Frame!.Value).IsGreaterThanOrEqualTo(t.Passes[1] * 0.999);
    }

    [Test]
    public async Task async_work_joined_only_by_the_frame_s_last_segment_lies_inside_it()
    {
        // Nothing reads the async pass's output: the frame's last segment, which holds the unrelated pass, waits for it.
        var timings = TimeOrSkip((encoder, a, b) =>
        {
            Step(encoder, b.Add, b.Group, async: false);
            Step(encoder, a.Add, a.Group, async: true);
            Step(encoder, b.Double, b.Group, async: false);
        });
        if (timings is not { } t) return;
        await Assert.That(t.Frame).IsNotNull();
        await Assert.That(t.Frame!.Value).IsGreaterThanOrEqualTo(t.Passes[1] * 0.999);
    }

    [Test]
    public async Task async_work_before_the_first_graphics_pass_leaves_the_frame_untimed()
    {
        var timings = TimeOrSkip((encoder, a, b) =>
        {
            Step(encoder, a.Add, a.Group, async: true);
            Step(encoder, a.Double, a.Group, async: false);
        });
        if (timings is not { } t) return;
        await Assert.That(t.Passes.Length).IsEqualTo(2);
        await Assert.That(t.Frame).IsNull();
    }

    [Test]
    public async Task async_work_after_the_last_graphics_pass_leaves_the_frame_untimed()
    {
        var timings = TimeOrSkip((encoder, a, b) =>
        {
            Step(encoder, b.Add, b.Group, async: false);
            Step(encoder, a.Add, a.Group, async: true);
        });
        if (timings is not { } t) return;
        await Assert.That(t.Passes.Length).IsEqualTo(2);
        await Assert.That(t.Frame).IsNull();
    }

    [Test]
    public async Task a_graphics_pass_submitted_before_the_join_does_not_enclose_the_async_work()
    {
        // The unrelated pass's segment goes out without waiting when the host pass joins the async work, and host passes
        // are not part of the span, so the last graphics end timestamp may come before the async pass has finished.
        var timings = TimeOrSkip((encoder, a, b) =>
        {
            Step(encoder, b.Add, b.Group, async: false);
            Step(encoder, a.Add, a.Group, async: true);
            Step(encoder, b.Double, b.Group, async: false);
            encoder.HostPass(0);
        }, hostPass: true);
        if (timings is not { } t) return;
        await Assert.That(t.Frame).IsNull();
    }

    private sealed record Steps(ComputePipelineHandle Add, ComputePipelineHandle Double, BindGroupHandle Group);

    private static Steps CreateSteps(VulkanRenderer renderer)
    {
        var program = VulkanTest.Load("asyncSteps");
        var values = renderer.CreateBufferWithData(new BufferDesc("values", 0, BufferUsage.Storage), (ReadOnlySpan<uint>)new uint[Count]);
        var doubled = renderer.CreateBuffer(new BufferDesc("doubled", Count * 4, BufferUsage.Storage));
        var group = renderer.CreateBindGroup(new BindGroupDesc("steps", VulkanTest.Group(program, 0), new[]
        {
            BindGroupEntryDesc.ForBuffer(0, values, 0, Count * 4),
            BindGroupEntryDesc.ForBuffer(1, doubled, 0, Count * 4),
        }));
        return new Steps(renderer.CreateComputePipeline(program, "stepAdd"), renderer.CreateComputePipeline(program, "stepDouble"), group);
    }

    private static void Step(RenderCommandEncoder encoder, ComputePipelineHandle pipeline, BindGroupHandle group, bool async)
    {
        encoder.BeginComputePass(async);
        encoder.SetComputePipeline(pipeline);
        encoder.SetBindGroup(0, group);
        encoder.Dispatch(new DispatchCommand(1, 1, 1));
        encoder.EndComputePass();
    }

    /// <summary>Submits one timed frame recorded by <paramref name="record"/>, over two independent sets of buffers,
    /// and reads its timings, which must be read; null, skipping, on a device without a compute-only queue or timestamps.</summary>
    private static FramePassTimings? TimeOrSkip(Action<RenderCommandEncoder, Steps, Steps> record, bool hostPass = false)
    {
        using var renderer = VulkanTest.CreateOrSkip();
        if (renderer is null) return null;
        if (!renderer.SupportsAsyncCompute || !renderer.SupportsPassTiming)
        {
            Skip.Test("This device has no compute-only queue family, or no timestamps.");
            return null;
        }
        var a = CreateSteps(renderer);
        var b = CreateSteps(renderer);
        var writer = new ArrayBufferWriter<RenderCommand>(32);
        record(new RenderCommandEncoder(writer), a, b);
        var stream = new RenderCommandStream(writer.WrittenMemory, ReadOnlyMemory<RenderPassDesc>.Empty)
        {
            HostPasses = hostPass ? new[] { new HostPassInvocation(new VulkanHostPass(_ => { }), default) } : [],
        };
        renderer.PassTimingEnabled = true;
        renderer.Submit(in stream);
        renderer.PassTimingEnabled = false;
        if (renderer.AsyncSubmissions != 1) throw new InvalidOperationException($"Expected one async submission, not {renderer.AsyncSubmissions}.");

        var clock = Stopwatch.StartNew();
        FrameTimingStatus status;
        FramePassTimings timings;
        while ((status = renderer.TryReadPassTimings(1, out timings)) == FrameTimingStatus.Pending && clock.Elapsed < TimeSpan.FromSeconds(60))
            Thread.Yield();
        return status == FrameTimingStatus.Read ? timings : throw new InvalidOperationException($"The frame's timings were {status}.");
    }
}
