using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Paradise.Rendering.Vulkan.Test;

/// <summary>Each optional device feature does what its capability promises, and is skipped where the device lacks it.</summary>
[NotInParallel]
public class FeatureGpuTests
{
    private static void Dispatch(VulkanRenderer renderer, ComputePipelineHandle pipeline, BindGroupHandle group, uint x)
    {
        var writer = new ArrayBufferWriter<RenderCommand>(8);
        var encoder = new RenderCommandEncoder(writer);
        encoder.BeginComputePass();
        encoder.SetComputePipeline(pipeline);
        encoder.SetBindGroup(0, group);
        encoder.Dispatch(new DispatchCommand(x, 1, 1));
        encoder.EndComputePass();
        renderer.SubmitOffscreen(new RenderCommandStream(writer.WrittenMemory, ReadOnlyMemory<RenderPassDesc>.Empty));
    }

    private static T[] Read<T>(VulkanRenderer renderer, BufferHandle buffer, int count) where T : unmanaged =>
        MemoryMarshal.Cast<byte, T>(renderer.ReadbackBuffer(buffer, 0, (ulong)(count * Marshal.SizeOf<T>()))).ToArray();

    [Test]
    public async Task subgroup_operations_reduce_across_each_subgroup()
    {
        using var renderer = VulkanTest.CreateOrSkip();
        if (renderer is null) return;
        if (!renderer.SupportsSubgroupOperations)
        {
            Skip.Test("This device has no subgroup operations in compute shaders.");
            return;
        }
        await Assert.That(renderer.SubgroupSize).IsGreaterThan(0u);
        var program = VulkanTest.Load("subgroups");
        var pipeline = renderer.CreateComputePipeline(program);
        var output = renderer.CreateBuffer(new BufferDesc("results", 64 * 16, BufferUsage.Storage));
        var group = renderer.CreateBindGroup(new BindGroupDesc("subgroups", VulkanTest.Group(program, 0),
            new[] { BindGroupEntryDesc.ForBuffer(0, output, 0, 64 * 16) }));
        Dispatch(renderer, pipeline, group, 1);
        var results = Read<uint>(renderer, output, 64 * 4);
        for (var lane = 0; lane < 64; lane++)
        {
            var sum = results[lane * 4];
            var count = results[lane * 4 + 1];
            var first = results[lane * 4 + 2];
            var width = results[lane * 4 + 3];
            await Assert.That(count).IsEqualTo(Math.Min(width, 64u));
            await Assert.That(sum).IsEqualTo(count * first + count * (count - 1) / 2);
        }
    }

    [Test]
    public async Task sixty_four_bit_atomics_carry_past_thirty_two_bits()
    {
        using var renderer = VulkanTest.CreateOrSkip();
        if (renderer is null) return;
        if (!renderer.SupportsShaderInt64Atomics)
        {
            Skip.Test("This device has no 64-bit buffer atomics.");
            return;
        }
        var program = VulkanTest.Load("atomics64");
        var pipeline = renderer.CreateComputePipeline(program);
        var totals = renderer.CreateBufferWithData(new BufferDesc("totals", 16, BufferUsage.Storage), (ReadOnlySpan<ulong>)[0UL, 0UL]);
        var group = renderer.CreateBindGroup(new BindGroupDesc("atomics", VulkanTest.Group(program, 0),
            new[] { BindGroupEntryDesc.ForBuffer(0, totals, 0, 16) }));
        Dispatch(renderer, pipeline, group, 1);
        var results = Read<ulong>(renderer, totals, 2);
        await Assert.That(results[0]).IsEqualTo(64UL * (1UL << 33) + 2016UL);
        await Assert.That(results[1]).IsEqualTo((1UL << 33) + 63UL);
    }

    /// <summary>A quad over x in [-2, 0] at z = 0, instanced twice: as instance 5 in place and as instance 9 moved by
    /// (2, 0, -1), so it covers x in [0, 2] one unit further from rays cast down -Z from z = 5.</summary>
    private static AccelerationStructureHandle BuildScene(VulkanRenderer renderer, out AccelerationStructureHandle bottom)
    {
        float[] vertices = [-2, -2, 0, 0, -2, 0, -2, 2, 0, 0, 2, 0];
        uint[] indices = [0, 1, 2, 2, 1, 3];
        var vb = renderer.CreateBufferWithData(new BufferDesc("quad", 0, BufferUsage.Vertex), (ReadOnlySpan<float>)vertices);
        var ib = renderer.CreateBufferWithData(new BufferDesc("quad-indices", 0, BufferUsage.Index), (ReadOnlySpan<uint>)indices);
        bottom = renderer.CreateBottomLevelAccelerationStructure(
            new BottomLevelAccelerationStructureDesc("quad", vb, 0, 12, 4, ib, 0, 6, IndexFormat.Uint32));
        renderer.DestroyBuffer(vb);
        renderer.DestroyBuffer(ib);
        var top = renderer.CreateTopLevelAccelerationStructure("scene", 4);
        renderer.BuildTopLevelAccelerationStructure(top,
        [
            new AccelerationStructureInstanceDesc(Matrix4x4.Identity, 5, bottom),
            new AccelerationStructureInstanceDesc(Matrix4x4.CreateTranslation(2, 0, -1), 9, bottom),
        ]);
        return top;
    }

    [Test]
    public async Task ray_queries_find_the_nearest_instance_of_a_rebuilt_top_level_structure()
    {
        using var renderer = VulkanTest.CreateOrSkip();
        if (renderer is null) return;
        if (!renderer.SupportsRayQuery)
        {
            Skip.Test("This device has no ray queries.");
            return;
        }
        var top = BuildScene(renderer, out var bottom);
        var program = VulkanTest.Load("rayQuery");
        var pipeline = renderer.CreateComputePipeline(program);
        var hits = renderer.CreateBuffer(new BufferDesc("hits", 8 * 16, BufferUsage.Storage));
        var group = renderer.CreateBindGroup(new BindGroupDesc("rays", VulkanTest.Group(program, 0), new[]
        {
            BindGroupEntryDesc.ForAccelerationStructure(0, top),
            BindGroupEntryDesc.ForBuffer(1, hits, 0, 8 * 16),
        }));
        Dispatch(renderer, pipeline, group, 1);
        var results = Read<Vector4>(renderer, hits, 8);
        for (var i = 0; i < 8; i++)
        {
            var left = i % 4 < 2;
            await Assert.That(results[i].X).IsEqualTo(left ? 5f : 6f).Within(1e-3f);
            await Assert.That(results[i].Y).IsEqualTo(left ? 5f : 9f);
        }

        // A rebuild with the right instance gone leaves its rays missing, while the previous dispatch's results stand.
        renderer.BuildTopLevelAccelerationStructure(top, [new AccelerationStructureInstanceDesc(Matrix4x4.Identity, 5, bottom)]);
        Dispatch(renderer, pipeline, group, 1);
        results = Read<Vector4>(renderer, hits, 8);
        await Assert.That(results[3].X).IsEqualTo(-1f);
        await Assert.That(results[0].Y).IsEqualTo(5f);
        renderer.DestroyBindGroup(group);
        renderer.DestroyAccelerationStructure(top);
        renderer.DestroyAccelerationStructure(bottom);
    }

    [Test]
    public async Task a_ray_tracing_pipeline_runs_its_hit_and_miss_shaders()
    {
        using var renderer = VulkanTest.CreateOrSkip();
        if (renderer is null) return;
        if (!renderer.SupportsRayTracingPipeline)
        {
            Skip.Test("This device has no ray-tracing pipelines.");
            return;
        }
        var top = BuildScene(renderer, out _);
        var program = VulkanTest.Load("rayPipeline");
        var pipeline = renderer.CreateRayTracingPipeline(program);
        var hits = renderer.CreateBuffer(new BufferDesc("hits", 8 * 4, BufferUsage.Storage));
        var group = renderer.CreateBindGroup(new BindGroupDesc("rays", VulkanTest.Group(program, 0), new[]
        {
            BindGroupEntryDesc.ForAccelerationStructure(0, top),
            BindGroupEntryDesc.ForBuffer(1, hits, 0, 8 * 4),
        }));
        var writer = new ArrayBufferWriter<RenderCommand>(8);
        var encoder = new RenderCommandEncoder(writer);
        encoder.BeginComputePass();
        encoder.SetRayTracingPipeline(pipeline);
        encoder.SetBindGroup(0, group);
        encoder.TraceRays(new TraceRaysCommand(8, 1, 1));
        encoder.EndComputePass();
        renderer.SubmitOffscreen(new RenderCommandStream(writer.WrittenMemory, ReadOnlyMemory<RenderPassDesc>.Empty));
        var results = Read<uint>(renderer, hits, 8);
        await Assert.That(results).IsEquivalentTo(new uint[] { 6, 6, 6, 6, 10, 10, 10, 10 });
        renderer.DestroyRayTracingPipeline(pipeline);
    }

    [Test]
    public async Task a_mesh_pipeline_draws_without_vertex_input()
    {
        using var renderer = VulkanTest.CreateOrSkip(32, 32);
        if (renderer is null) return;
        if (!renderer.SupportsMeshShaders)
        {
            Skip.Test("This device has no mesh shaders.");
            return;
        }
        var program = VulkanTest.Load("meshTriangle");
        var pipeline = renderer.CreateMeshPipeline(program, renderer.ColorFormat);
        var writer = new ArrayBufferWriter<RenderCommand>(8);
        var encoder = new RenderCommandEncoder(writer);
        encoder.BeginPass(0);
        encoder.SetPipeline(pipeline);
        encoder.DrawMeshTasks(new DrawMeshTasksCommand(1, 1, 1));
        encoder.EndPass();
        renderer.Submit(new RenderCommandStream(writer.WrittenMemory, VulkanTest.BackbufferPass(ColorRgba.Black)));
        var pixels = renderer.ReadbackColor(out var width, out _);
        await Assert.That(VulkanTest.Pixel(pixels, width, 4, 16)).IsEqualTo(((byte)0, (byte)255, (byte)0));
        await Assert.That(VulkanTest.Pixel(pixels, width, 28, 16)).IsEqualTo(((byte)0, (byte)0, (byte)0));
        renderer.DestroyPipeline(pipeline);
    }

    [Test]
    public async Task a_bindless_table_indexes_textures_by_value()
    {
        using var renderer = VulkanTest.CreateOrSkip();
        if (renderer is null) return;
        if (!renderer.SupportsBindless)
        {
            Skip.Test("This device has no descriptor indexing.");
            return;
        }
        var program = VulkanTest.Load("bindless");
        var layout = VulkanTest.Group(program, 0);
        await Assert.That(layout.Entries[0].Count).IsEqualTo(0u);
        var pipeline = renderer.CreateComputePipeline(program);
        var results = renderer.CreateBuffer(new BufferDesc("results", 4 * 16, BufferUsage.Storage));
        var entries = new BindGroupEntryDesc[5];
        byte[][] colors = [[255, 0, 0, 255], [0, 255, 0, 255], [0, 0, 255, 255], [255, 255, 255, 255]];
        for (var i = 0u; i < 4; i++)
        {
            var texture = renderer.CreateTexture(new TextureDesc($"t{i}", 1, 1, 1, 1, 1, TextureDimension.D2, TextureFormat.Rgba8Unorm,
                TextureUsage.TextureBinding | TextureUsage.CopyDst));
            renderer.WriteTexture(texture, 0, colors[i], 4, 1, 1, 1);
            entries[i] = BindGroupEntryDesc.ForTextureElement(0, i, texture);
        }
        entries[4] = BindGroupEntryDesc.ForBuffer(1, results, 0, 4 * 16);
        var group = renderer.CreateBindGroup(new BindGroupDesc("bindless", layout, entries));
        Dispatch(renderer, pipeline, group, 1);
        var values = Read<Vector4>(renderer, results, 4);
        await Assert.That(values[0]).IsEqualTo(new Vector4(1, 0, 0, 1));
        await Assert.That(values[1]).IsEqualTo(new Vector4(0, 1, 0, 1));
        await Assert.That(values[2]).IsEqualTo(new Vector4(0, 0, 1, 1));
        await Assert.That(values[3]).IsEqualTo(new Vector4(1, 1, 1, 1));
    }

    [Test]
    public async Task native_handles_name_the_renderers_objects()
    {
        using var renderer = VulkanTest.CreateOrSkip();
        if (renderer is null) return;
        var handles = renderer.NativeHandles;
        await Assert.That(handles.Device.IsNotNull).IsTrue();
        await Assert.That(handles.GraphicsQueue.IsNotNull).IsTrue();
        var buffer = renderer.CreateBuffer(new BufferDesc("native", 16, BufferUsage.Storage));
        await Assert.That(renderer.GetNativeBuffer(buffer).IsNotNull).IsTrue();
        var texture = renderer.CreateTexture(new TextureDesc("native", 4, 4, 1, 1, 1, TextureDimension.D2, TextureFormat.Rgba8Unorm,
            TextureUsage.TextureBinding));
        var (image, view, _) = renderer.GetNativeTexture(texture);
        await Assert.That(image.IsNotNull && view.IsNotNull).IsTrue();
        renderer.DestroyBuffer(buffer);
        await Assert.That(() => renderer.GetNativeBuffer(buffer)).Throws<StaleHandleException>();
    }
}
