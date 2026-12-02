using System.Buffers;
using System.Runtime.InteropServices;

namespace Paradise.Rendering.Vulkan.Test;

/// <summary>Async compute passes run on the compute queue, overlap the passes after them until one touches what they
/// used, and finish before the frame's timeline value; where they cannot, they run in order with the same results.</summary>
[NotInParallel]
public class AsyncComputeGpuTests
{
    private const int Count = 64;

    private sealed record Steps(ComputePipelineHandle Add, ComputePipelineHandle Double, BindGroupHandle Group, BufferHandle Values,
        BufferHandle Doubled);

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
        return new Steps(renderer.CreateComputePipeline(program, "stepAdd"), renderer.CreateComputePipeline(program, "stepDouble"), group,
            values, doubled);
    }

    private static void Step(RenderCommandEncoder encoder, ComputePipelineHandle pipeline, BindGroupHandle group, bool async)
    {
        encoder.BeginComputePass(async);
        encoder.SetComputePipeline(pipeline);
        encoder.SetBindGroup(0, group);
        encoder.Dispatch(new DispatchCommand(1, 1, 1));
        encoder.EndComputePass();
    }

    private static void SubmitOffscreen(VulkanRenderer renderer, Action<RenderCommandEncoder> record)
    {
        var writer = new ArrayBufferWriter<RenderCommand>(16);
        record(new RenderCommandEncoder(writer));
        renderer.SubmitOffscreen(new RenderCommandStream(writer.WrittenMemory, ReadOnlyMemory<RenderPassDesc>.Empty));
    }

    private static uint[] Read(VulkanRenderer renderer, BufferHandle buffer) =>
        MemoryMarshal.Cast<byte, uint>(renderer.ReadbackBuffer(buffer, 0, Count * 4)).ToArray();

    private static uint[] Multiples(uint factor)
    {
        var values = new uint[Count];
        for (var i = 0; i < Count; i++) values[i] = (uint)(i + 1) * factor;
        return values;
    }

    private static VulkanRenderer? CreateWithAsyncOrSkip()
    {
        var renderer = VulkanTest.CreateOrSkip();
        if (renderer is null || renderer.SupportsAsyncCompute) return renderer;
        renderer.Dispose();
        Skip.Test("This device has no compute-only queue family.");
        return null;
    }

    [Test]
    public async Task a_pass_reading_async_output_waits_for_it_while_unrelated_passes_do_not()
    {
        using var renderer = CreateWithAsyncOrSkip();
        if (renderer is null) return;
        var steps = CreateSteps(renderer);
        var other = CreateSteps(renderer);
        SubmitOffscreen(renderer, encoder =>
        {
            Step(encoder, steps.Add, steps.Group, async: true);
            Step(encoder, other.Add, other.Group, async: false);
            Step(encoder, steps.Double, steps.Group, async: false);
        });
        await Assert.That(Read(renderer, steps.Doubled)).IsEquivalentTo(Multiples(2));
        await Assert.That(Read(renderer, other.Values)).IsEquivalentTo(Multiples(1));
        await Assert.That(renderer.AsyncSubmissions).IsEqualTo(1);
    }

    [Test]
    public async Task consecutive_async_passes_on_one_buffer_run_in_order_on_the_compute_queue()
    {
        using var renderer = CreateWithAsyncOrSkip();
        if (renderer is null) return;
        var steps = CreateSteps(renderer);
        SubmitOffscreen(renderer, encoder =>
        {
            Step(encoder, steps.Add, steps.Group, async: true);
            Step(encoder, steps.Add, steps.Group, async: true);
        });
        SubmitOffscreen(renderer, encoder => Step(encoder, steps.Add, steps.Group, async: true));
        await Assert.That(Read(renderer, steps.Values)).IsEquivalentTo(Multiples(3));
        await Assert.That(renderer.AsyncSubmissions).IsEqualTo(3);
    }

    [Test]
    public async Task async_work_nothing_in_its_frame_reads_still_retires_with_the_frame()
    {
        using var renderer = CreateWithAsyncOrSkip();
        if (renderer is null) return;
        var steps = CreateSteps(renderer);
        SubmitOffscreen(renderer, encoder => Step(encoder, steps.Add, steps.Group, async: true));
        renderer.DestroyBindGroup(steps.Group);
        SubmitOffscreen(renderer, _ => { });
        await Assert.That(Read(renderer, steps.Values)).IsEquivalentTo(Multiples(1));
    }

    [Test]
    public async Task a_frame_that_fails_after_its_async_pass_keeps_the_work_that_ran()
    {
        using var renderer = CreateWithAsyncOrSkip();
        if (renderer is null) return;
        var steps = CreateSteps(renderer);
        var writer = new ArrayBufferWriter<RenderCommand>(16);
        var encoder = new RenderCommandEncoder(writer);
        Step(encoder, steps.Add, steps.Group, async: true);
        Step(encoder, steps.Double, steps.Group, async: false);
        encoder.HostPass(0);
        var failing = new RenderCommandStream(writer.WrittenMemory, ReadOnlyMemory<RenderPassDesc>.Empty)
        {
            HostPasses = new[] { new HostPassInvocation(new VulkanHostPass(_ => throw new FormatException("The host pass failed.")), default) },
        };
        await Assert.That(() => renderer.Submit(failing)).Throws<FormatException>();

        // The async add ran on the compute queue before the failure; the doubling, recorded after the join, never ran.
        SubmitOffscreen(renderer, e => Step(e, steps.Double, steps.Group, async: false));
        await Assert.That(Read(renderer, steps.Doubled)).IsEquivalentTo(Multiples(2));
        await Assert.That(renderer.AsyncSubmissions).IsEqualTo(1);
    }

    [Test]
    public async Task an_async_pass_that_binds_an_attachment_runs_in_order()
    {
        using var renderer = VulkanTest.CreateOrSkip();
        if (renderer is null) return;
        var program = VulkanTest.Load("compute");
        var pipeline = renderer.CreateComputePipeline(program);
        var storage = renderer.CreateTexture(new TextureDesc("attachment", 32, 32, 1, 1, 1, TextureDimension.D2, TextureFormat.Rgba16Float,
            TextureUsage.StorageBinding | TextureUsage.RenderAttachment));
        var view = renderer.CreateTextureView(new TextureViewDesc("attachment", storage, TextureViewDimension.D2, 0, 1));
        var ubo = renderer.CreateBufferWithData(new BufferDesc("tint", 0, BufferUsage.Uniform), (ReadOnlySpan<float>)[1f, 1f, 1f, 0f]);
        var read = renderer.CreateBufferWithData(new BufferDesc("read", 0, BufferUsage.Storage), (ReadOnlySpan<float>)[3f]);
        var written = renderer.CreateBuffer(new BufferDesc("written", 4, BufferUsage.Storage));
        var group = renderer.CreateBindGroup(new BindGroupDesc("compute", VulkanTest.Group(program, 0), new[]
        {
            BindGroupEntryDesc.ForBuffer(0, ubo, 0, 16),
            BindGroupEntryDesc.ForBuffer(1, read, 0, 4),
            BindGroupEntryDesc.ForBuffer(2, written, 0, 4),
            BindGroupEntryDesc.ForTextureView(3, view),
        }));
        SubmitOffscreen(renderer, encoder => Step(encoder, pipeline, group, async: true));
        await Assert.That(BitConverter.ToSingle(renderer.ReadbackBuffer(written, 0, 4))).IsEqualTo(6f);
        await Assert.That(renderer.AsyncSubmissions).IsEqualTo(0);
    }

    [Test]
    public async Task without_async_compute_the_hint_runs_in_order()
    {
        using var renderer = VulkanTest.CreateOrSkip(options: new VulkanRendererOptions { DisabledFeatures = VulkanFeatures.AsyncCompute });
        if (renderer is null) return;
        await Assert.That(renderer.SupportsAsyncCompute).IsFalse();
        var steps = CreateSteps(renderer);
        SubmitOffscreen(renderer, encoder =>
        {
            Step(encoder, steps.Add, steps.Group, async: true);
            Step(encoder, steps.Double, steps.Group, async: false);
        });
        await Assert.That(Read(renderer, steps.Doubled)).IsEquivalentTo(Multiples(2));
        await Assert.That(renderer.AsyncSubmissions).IsEqualTo(0);
    }

    [Test]
    public async Task presenting_frames_with_async_passes_time_them_and_render()
    {
        using var renderer = CreateWithAsyncOrSkip();
        if (renderer is null) return;
        var steps = CreateSteps(renderer);
        renderer.PassTimingEnabled = renderer.SupportsPassTiming;
        for (var frame = 0; frame < 3; frame++)
        {
            var writer = new ArrayBufferWriter<RenderCommand>(16);
            var encoder = new RenderCommandEncoder(writer);
            Step(encoder, steps.Add, steps.Group, async: true);
            encoder.BeginPass(0);
            encoder.EndPass();
            Step(encoder, steps.Double, steps.Group, async: false);
            renderer.Submit(new RenderCommandStream(writer.WrittenMemory, VulkanTest.BackbufferPass(new ColorRgba(0f, 0f, 1f, 1f))));
        }
        await Assert.That(Read(renderer, steps.Doubled)).IsEquivalentTo(Multiples(6));
        await Assert.That(VulkanTest.Pixel(renderer.ReadbackColor(out var width, out _), width, 3, 3)).IsEqualTo(((byte)0, (byte)0, (byte)255));
        if (renderer.SupportsPassTiming) await Assert.That(renderer.ReadPassTimings().Length).IsEqualTo(3);
    }
}
