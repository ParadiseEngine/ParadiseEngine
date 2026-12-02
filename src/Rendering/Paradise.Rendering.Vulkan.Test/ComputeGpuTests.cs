using System.Buffers;

namespace Paradise.Rendering.Vulkan.Test;

/// <summary>Compute end to end: a dispatch writes a storage texture in an offscreen submission, a render pass samples
/// it, and the barriers between them are derived from the bindings alone.</summary>
public class ComputeGpuTests
{
    private sealed record ComputeSetup(ComputePipelineHandle Pipeline, BindGroupHandle Group, TextureViewHandle StorageView,
        BufferHandle WriteBuffer);

    private static ComputeSetup CreateComputeSetup(VulkanRenderer renderer, float boost = 1f)
    {
        var program = VulkanTest.Load("compute");
        var pipeline = renderer.CreateComputePipeline(program);
        var storage = renderer.CreateTexture(new TextureDesc("ComputeTarget", 32, 32, 1, 1, 1, TextureDimension.D2,
            TextureFormat.Rgba16Float, TextureUsage.StorageBinding | TextureUsage.TextureBinding));
        var storageView = renderer.CreateTextureView(new TextureViewDesc("ComputeTargetView", storage, TextureViewDimension.D2, 0, 1));
        ReadOnlySpan<float> tint = [1f, 1f, 1f, 0f];
        var ubo = renderer.CreateBufferWithData(new BufferDesc("FillParams", 0, BufferUsage.Uniform), tint);
        ReadOnlySpan<float> read = [boost];
        var readBuffer = renderer.CreateBufferWithData(new BufferDesc("ReadValues", 0, BufferUsage.Storage), read);
        var writeBuffer = renderer.CreateBuffer(new BufferDesc("WriteValues", 4, BufferUsage.Storage));
        var group = renderer.CreateBindGroup(new BindGroupDesc("ComputeGroup", VulkanTest.Group(program, 0), new[]
        {
            BindGroupEntryDesc.ForBuffer(0, ubo, 0, 16),
            BindGroupEntryDesc.ForBuffer(1, readBuffer, 0, 4),
            BindGroupEntryDesc.ForBuffer(2, writeBuffer, 0, 4),
            BindGroupEntryDesc.ForTextureView(3, storageView),
        }));
        return new ComputeSetup(pipeline, group, storageView, writeBuffer);
    }

    private static RenderCommandStream ComputeStream(ArrayBufferWriter<RenderCommand> writer, ComputeSetup setup, int dispatches = 1)
    {
        var encoder = new RenderCommandEncoder(writer);
        encoder.BeginComputePass();
        encoder.SetComputePipeline(setup.Pipeline);
        encoder.SetBindGroup(0, setup.Group);
        for (var i = 0; i < dispatches; i++) encoder.Dispatch(new DispatchCommand(4, 4, 1));
        encoder.EndComputePass();
        return new RenderCommandStream(writer.WrittenMemory, ReadOnlyMemory<RenderPassDesc>.Empty);
    }

    private static byte[] BlitAndReadback(VulkanRenderer renderer, TextureViewHandle sourceView)
    {
        var blit = VulkanTest.Load("computeBlit");
        var pipeline = renderer.CreatePipeline(blit, renderer.ColorFormat);
        var sampler = renderer.CreateSampler(new SamplerDesc("BlitSampler",
            SamplerAddressMode.ClampToEdge, SamplerAddressMode.ClampToEdge, SamplerAddressMode.ClampToEdge,
            SamplerFilterMode.Linear, SamplerFilterMode.Linear, SamplerFilterMode.Nearest, 1));
        var group = renderer.CreateBindGroup(new BindGroupDesc("BlitGroup", VulkanTest.Group(blit, 0), new[]
        {
            BindGroupEntryDesc.ForTextureView(0, sourceView),
            BindGroupEntryDesc.ForSampler(1, sampler),
        }));
        var writer = new ArrayBufferWriter<RenderCommand>(16);
        var encoder = new RenderCommandEncoder(writer);
        encoder.BeginPass(0);
        encoder.SetPipeline(pipeline);
        encoder.SetBindGroup(0, group);
        encoder.Draw(new DrawCommand(3, 1, 0, 0));
        encoder.EndPass();
        renderer.Submit(new RenderCommandStream(writer.WrittenMemory, VulkanTest.BackbufferPass(ColorRgba.Black)));
        var pixels = renderer.ReadbackColor(out _, out _);
        renderer.DestroyBindGroup(group);
        renderer.DestroySampler(sampler);
        renderer.DestroyPipeline(pipeline);
        return pixels;
    }

    [Test]
    public async Task compute_dispatch_in_an_offscreen_submit_writes_pixels_a_render_pass_samples()
    {
        using var renderer = VulkanTest.CreateOrSkip();
        if (renderer is null) return;
        var setup = CreateComputeSetup(renderer);

        var before = BlitAndReadback(renderer, setup.StorageView);
        renderer.SubmitOffscreen(ComputeStream(new ArrayBufferWriter<RenderCommand>(16), setup, dispatches: 2));
        var after = BlitAndReadback(renderer, setup.StorageView);

        await Assert.That(before.AsSpan().SequenceEqual(after)).IsFalse();
        await Assert.That((int)after[0]).IsGreaterThan(200);
        await Assert.That((int)after[31 * 4 + 2]).IsGreaterThan(200);
    }

    [Test]
    public async Task a_storage_buffer_a_dispatch_writes_reads_back()
    {
        using var renderer = VulkanTest.CreateOrSkip();
        if (renderer is null) return;
        var setup = CreateComputeSetup(renderer, boost: 3f);

        renderer.SubmitOffscreen(ComputeStream(new ArrayBufferWriter<RenderCommand>(16), setup));
        var bytes = renderer.ReadbackBuffer(setup.WriteBuffer, 0, 4);
        await Assert.That(BitConverter.ToSingle(bytes)).IsEqualTo(6f);
    }

    [Test]
    public async Task offscreen_submit_rejects_backbuffer_passes()
    {
        using var renderer = VulkanTest.CreateOrSkip();
        if (renderer is null) return;
        var writer = new ArrayBufferWriter<RenderCommand>(4);
        var encoder = new RenderCommandEncoder(writer);
        encoder.BeginPass(0);
        encoder.EndPass();
        var stream = new RenderCommandStream(writer.WrittenMemory, VulkanTest.BackbufferPass(ColorRgba.Black));
        await Assert.That(() => renderer.SubmitOffscreen(in stream)).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task destroyed_compute_pipeline_handles_are_stale()
    {
        using var renderer = VulkanTest.CreateOrSkip();
        if (renderer is null) return;
        var setup = CreateComputeSetup(renderer);
        renderer.DestroyComputePipeline(setup.Pipeline);
        var stream = ComputeStream(new ArrayBufferWriter<RenderCommand>(8), setup);
        await Assert.That(() => renderer.SubmitOffscreen(in stream)).Throws<StaleHandleException>();
        renderer.SubmitOffscreen(new RenderCommandStream(ReadOnlyMemory<RenderCommand>.Empty, ReadOnlyMemory<RenderPassDesc>.Empty));
    }
}
