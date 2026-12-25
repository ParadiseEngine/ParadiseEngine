using System.Buffers;
using Paradise.Rendering.WebGPU.Internal;

namespace Paradise.Rendering.WebGPU.Test;

/// <summary>Pipelines built through Dawn's asynchronous creation when a stream binds them (#566): the frame waits for
/// them and draws what it drew when they were built at creation.</summary>
public class ParallelPipelineCreationTests
{
    private const string Wgsl = """
        @vertex fn vsMain(@location(0) p : vec3<f32>) -> @builtin(position) vec4<f32> {
            return vec4<f32>(p, 1.0);
        }

        @fragment fn fsRed() -> @location(0) vec4<f32> { return vec4<f32>(1.0, 0.0, 0.0, 1.0); }
        @fragment fn fsGreen() -> @location(0) vec4<f32> { return vec4<f32>(0.0, 1.0, 0.0, 1.0); }
        @fragment fn fsBlue() -> @location(0) vec4<f32> { return vec4<f32>(0.0, 0.0, 1.0, 1.0); }
        @fragment fn fsWhite() -> @location(0) vec4<f32> { return vec4<f32>(1.0, 1.0, 1.0, 1.0); }
        """;

    private static readonly string[] s_fragments = ["fsRed", "fsGreen", "fsBlue", "fsWhite"];

    // Four triangles, one a quadrant, each drawn with its own pipeline.
    private static readonly float[] s_triangles =
    [
        -1f, -1f, 0.5f, 0f, -1f, 0.5f, -1f, 0f, 0.5f,
        0f, -1f, 0.5f, 1f, -1f, 0.5f, 0f, 0f, 0.5f,
        -1f, 0f, 0.5f, 0f, 0f, 0.5f, -1f, 1f, 0.5f,
        0f, 0f, 0.5f, 1f, 0f, 0.5f, 0f, 1f, 0.5f,
    ];

    [Test]
    public async Task a_stream_that_binds_pipelines_still_being_built_waits_for_them_and_draws_the_same_frame()
    {
        using var parallel = Create(new WebGpuRendererOptions { PipelineCache = null });
        using var synchronous = Create(new WebGpuRendererOptions { PipelineCache = null, ParallelPipelineCreation = false });
        if (parallel is null || synchronous is null) return;
        parallel.PipelineCreations.Recording = true;

        var pipelines = CreatePipelines(parallel);
        var device = parallel.DeviceForTest;
        foreach (var pipeline in pipelines)
            await Assert.That(device.Pipelines.TryGet(pipeline.Index, pipeline.Generation, out var queued) && queued.State == DeferredPipeline.Stage.Queued).IsTrue();
        await Assert.That(parallel.PipelineCreations.Count).IsEqualTo(0L);

        var drawn = Draw(parallel, pipelines);
        var builder = device.Builder!;
        // The stream handed its pipelines to Dawn before running, then waited where it first bound one Dawn still held.
        await Assert.That(builder.Requests).IsGreaterThanOrEqualTo(PipelineBuilder.Lanes);
        await Assert.That(builder.WaitsForBuilding).IsGreaterThanOrEqualTo(1);
        await Assert.That(builder.BuildingCount).IsEqualTo(0);
        await Assert.That(parallel.PipelineCreations.Count).IsEqualTo((long)pipelines.Length);

        var expected = Draw(synchronous, CreatePipelines(synchronous));
        await Assert.That(drawn.SequenceEqual(expected)).IsTrue();
        // Each quadrant has the colour of its own pipeline.
        await Assert.That(drawn.Distinct().Count()).IsGreaterThanOrEqualTo(4);

        // Built once, a pipeline is reported once: the next frame builds nothing.
        Draw(parallel, pipelines);
        await Assert.That(parallel.PipelineCreations.Count).IsEqualTo((long)pipelines.Length);
    }

    [Test]
    public async Task a_pipeline_reports_the_time_the_stream_waited_for_it()
    {
        using var renderer = Create(new WebGpuRendererOptions { PipelineCache = null });
        if (renderer is null) return;
        renderer.PipelineCreations.Recording = true;
        var wait = TimeSpan.FromMilliseconds(250);
        renderer.DeviceForTest.Builder!.WaitStarting = () => Thread.Sleep(wait);

        Draw(renderer, CreatePipelines(renderer)[..1]);

        await Assert.That(renderer.DeviceForTest.Builder.WaitsForBuilding).IsEqualTo(1);
        var record = renderer.PipelineCreations.Records[0];
        await Assert.That(record.FragmentEntryPoint).IsEqualTo(s_fragments[0]);
        await Assert.That(record.Duration).IsGreaterThanOrEqualTo(wait);
    }

    [Test]
    public async Task a_pipeline_no_stream_binds_is_not_built_and_one_destroyed_while_dawn_builds_it_is_dropped()
    {
        using var renderer = Create(new WebGpuRendererOptions { PipelineCache = null });
        if (renderer is null) return;
        var device = renderer.DeviceForTest;
        var builder = device.Builder!;
        var pipelines = CreatePipelines(renderer);

        device.Need(pipelines[0]);
        builder.Pump();
        await Assert.That(builder.BuildingCount).IsEqualTo(1);
        device.Pipelines.TryGet(pipelines[0].Index, pipelines[0].Generation, out var building);
        renderer.DestroyPipeline(pipelines[0]);
        await Assert.That(building.State).IsEqualTo(DeferredPipeline.Stage.Abandoned);

        // Dawn ends the build it started; the queue then lets it go and hands nobody its pipeline.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (builder.BuildingCount > 0 && DateTime.UtcNow < deadline)
        {
            builder.Pump();
            Thread.Sleep(1);
        }
        await Assert.That(builder.BuildingCount).IsEqualTo(0);
        await Assert.That(building.Native).IsNull();
        await Assert.That(renderer.PipelineCreations.Count).IsEqualTo(0L);
        await Assert.That(builder.Requests).IsEqualTo(1);
    }

    [Test]
    public async Task a_renderer_disposed_with_a_build_in_flight_lets_it_go()
    {
        var renderer = Create(new WebGpuRendererOptions { PipelineCache = null });
        if (renderer is null) return;
        var device = renderer.DeviceForTest;
        var pipelines = CreatePipelines(renderer);
        foreach (var pipeline in pipelines) device.Need(pipeline);
        device.Builder!.Pump();
        var inFlight = device.Builder.BuildingCount;

        renderer.Dispose();

        await Assert.That(inFlight).IsGreaterThan(0);
        await Assert.That(renderer.PipelineCreations.Count).IsEqualTo(0L);
        // A renderer made after it builds and draws as usual.
        using var next = Create(new WebGpuRendererOptions { PipelineCache = null });
        await Assert.That(Draw(next!, CreatePipelines(next!)).Distinct().Count()).IsGreaterThanOrEqualTo(4);
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task what_one_renderer_builds_in_parallel_or_at_once_another_loads_from_the_pipeline_cache(bool first, bool second)
    {
        var cache = new WebGpuPipelineCache();
        using (var builder = Create(new WebGpuRendererOptions { PipelineCache = cache, ParallelPipelineCreation = first }))
        {
            if (builder is null) return;
            Draw(builder, CreatePipelines(builder));
        }
        await Assert.That(cache.Count).IsGreaterThan(0);

        using var loader = Create(new WebGpuRendererOptions { PipelineCache = cache, ParallelPipelineCreation = second });
        loader!.PipelineCreations.Recording = true;
        Draw(loader, CreatePipelines(loader));
        var outcomes = loader.PipelineCreations.Records.ToArray().Select(record => record.Cache).ToArray();
        await Assert.That(outcomes.Length).IsEqualTo(s_fragments.Length);
        await Assert.That(outcomes.All(outcome => outcome == PipelineCacheOutcome.Hit)).IsTrue();
    }

    [Test]
    public async Task a_renderer_that_skips_shader_optimizations_draws_the_same_frame()
    {
        using var optimized = Create(new WebGpuRendererOptions { PipelineCache = null });
        using var unoptimized = Create(new WebGpuRendererOptions { PipelineCache = null, SkipShaderOptimizations = true });
        if (optimized is null || unoptimized is null) return;

        unoptimized.NativeDevice.PushErrorScope(WebGpuSharp.ErrorFilter.Validation);
        var drawn = Draw(unoptimized, CreatePipelines(unoptimized));
        var (type, message) = unoptimized.NativeDevice.PopErrorScopeSync(5_000_000_000UL);

        await Assert.That(type).IsEqualTo(WebGpuSharp.ErrorType.NoError).Because(message ?? string.Empty);
        await Assert.That(drawn.SequenceEqual(Draw(optimized, CreatePipelines(optimized)))).IsTrue();
    }

    private static PipelineHandle[] CreatePipelines(WebGpuRenderer renderer)
    {
        var program = new ShaderProgramDesc(
            [
                new ShaderModuleDesc(Wgsl, "vsMain", ShaderStage.Vertex),
                .. s_fragments.Select(entry => new ShaderModuleDesc(Wgsl, entry, ShaderStage.Fragment)),
            ],
            new PipelineLayoutDesc([], []),
            [new VertexBufferLayoutDesc(12, VertexStepMode.Vertex, [new VertexAttributeDesc(0, VertexFormat.Float32x3, 0)])])
        {
            Name = "ParallelPipelineCreationTests",
        };
        return [.. s_fragments.Select(entry => renderer.CreatePipeline(program, renderer.ColorFormat, fragmentEntryPoint: entry))];
    }

    private static uint[] Draw(WebGpuRenderer renderer, PipelineHandle[] pipelines)
    {
        var vertices = renderer.CreateBufferWithData(new BufferDesc("quadrants", 0, BufferUsage.Vertex), (ReadOnlySpan<float>)s_triangles);
        try
        {
            var writer = new ArrayBufferWriter<RenderCommand>(32);
            var encoder = new RenderCommandEncoder(writer);
            encoder.BeginPass(0);
            encoder.SetVertexBuffer(0, vertices, 0, (ulong)(s_triangles.Length * sizeof(float)));
            for (var i = 0; i < pipelines.Length; i++)
            {
                encoder.SetPipeline(pipelines[i]);
                encoder.Draw(new DrawCommand(3, 1, (uint)(i * 3), 0));
            }
            encoder.EndPass();
            var passes = new RenderPassDesc[1];
            passes[0] = new RenderPassDesc(colorAttachmentCount: 1);
            passes[0].Colors.Slot0 = new ColorAttachmentDesc(RenderViewHandle.Invalid, LoadOp.Clear, StoreOp.Store, ColorRgba.Black);
            renderer.Submit(new RenderCommandStream(writer.WrittenMemory, passes));
            var pixels = renderer.ReadbackColor(out _, out _);
            return [.. Enumerable.Range(0, pixels.Length / 4).Select(i => BitConverter.ToUInt32(pixels, i * 4))];
        }
        finally
        {
            renderer.DestroyBuffer(vertices);
        }
    }

    private static WebGpuRenderer? Create(WebGpuRendererOptions options)
    {
        try
        {
            // 64 texels make a 256-byte row, so a readback has no row padding.
            return GpuRequirement.Accept(WebGpuRenderer.CreateHeadless(options, 64, 64));
        }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"WebGPU unavailable: {error.Message}");
            return null;
        }
    }
}
