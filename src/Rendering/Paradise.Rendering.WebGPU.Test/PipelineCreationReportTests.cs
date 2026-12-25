namespace Paradise.Rendering.WebGPU.Test;

/// <summary>What Dawn's backend reports of the pipelines it builds (#522): each one once, with the time its call took and
/// what the pipeline cache gave it.</summary>
public class PipelineCreationReportTests
{
    private static ShaderProgramDesc Triangle() => ShaderProgramLoader.Load(typeof(PipelineCreationReportTests).Assembly, "Shaders.triangle");

    private static ShaderProgramDesc Compute() =>
        ShaderProgramLoader.Load(typeof(PipelineCreationReportTests).Assembly, "Shaders.resourceRetirement");

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task a_built_pipeline_is_reported_once_with_its_time(bool parallel)
    {
        using var renderer = TryCreateHeadlessOrSkip(new WebGpuRendererOptions { PipelineCache = null, ParallelPipelineCreation = parallel });
        if (renderer is null) return;
        var log = renderer.PipelineCreations;
        log.Recording = true;
        var triangle = Triangle();

        var first = renderer.CreatePipeline(triangle, renderer.ColorFormat);
        var second = renderer.CreatePipeline(triangle, renderer.ColorFormat);
        var compute = renderer.CreateComputePipeline(Compute());
        // Built in parallel, a pipeline is built, and reported, where a stream first binds it.
        await Assert.That(log.Count).IsEqualTo(parallel ? 0L : 2L);
        renderer.Build(first);
        renderer.Build(second);
        renderer.Build(compute);

        await Assert.That(log.Count).IsEqualTo(2L);
        var render = log.Records[0];
        await Assert.That(render.Sequence).IsEqualTo(0L);
        await Assert.That(render.Kind).IsEqualTo(PipelineKind.Render);
        await Assert.That(render.Program).IsEqualTo("Shaders.triangle");
        await Assert.That(render.EntryPoint).IsEqualTo(triangle.Modules.First(m => m.Stage == ShaderStage.Vertex).EntryPoint);
        await Assert.That(render.FragmentEntryPoint).IsEqualTo(triangle.Modules.First(m => m.Stage == ShaderStage.Fragment).EntryPoint);
        await Assert.That(render.Duration).IsGreaterThan(TimeSpan.Zero);
        await Assert.That(render.Cache).IsEqualTo(PipelineCacheOutcome.Unknown);
        var built = log.Records[1];
        await Assert.That(built.Kind).IsEqualTo(PipelineKind.Compute);
        await Assert.That(built.Program).IsEqualTo("Shaders.resourceRetirement");
        await Assert.That(built.FragmentEntryPoint).IsNull();
        await Assert.That(built.Duration).IsGreaterThan(TimeSpan.Zero);
        await Assert.That(log.Duration).IsEqualTo(render.Duration + built.Duration);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task a_second_renderer_over_a_filled_cache_reports_the_hit(bool parallel)
    {
        var options = new WebGpuRendererOptions { PipelineCache = new WebGpuPipelineCache(), ParallelPipelineCreation = parallel };
        PipelineCacheOutcome[] first;
        using (var renderer = TryCreateHeadlessOrSkip(options))
        {
            if (renderer is null) return;
            first = Build(renderer);
        }
        using var second = TryCreateHeadlessOrSkip(options);

        await Assert.That(first).IsEquivalentTo(new[] { PipelineCacheOutcome.Miss, PipelineCacheOutcome.Miss });
        await Assert.That(Build(second!)).IsEquivalentTo(new[] { PipelineCacheOutcome.Hit, PipelineCacheOutcome.Hit });

        static PipelineCacheOutcome[] Build(WebGpuRenderer renderer)
        {
            renderer.PipelineCreations.Recording = true;
            renderer.Build(renderer.CreatePipeline(Triangle(), renderer.ColorFormat));
            renderer.Build(renderer.CreateComputePipeline(Compute()));
            return [.. renderer.PipelineCreations.Records.ToArray().Select(r => r.Cache)];
        }
    }

    private static WebGpuRenderer? TryCreateHeadlessOrSkip(WebGpuRendererOptions options)
    {
        try
        {
            return GpuRequirement.Accept(WebGpuRenderer.CreateHeadless(options));
        }
        catch (AdapterUnavailableException ex)
        {
            GpuRequirement.Skip($"No WebGPU adapter available on this host: {ex.Message}");
            return null;
        }
        catch (DllNotFoundException ex)
        {
            GpuRequirement.Skip($"WebGPU native library not loadable on this host: {ex.Message}");
            return null;
        }
    }
}
