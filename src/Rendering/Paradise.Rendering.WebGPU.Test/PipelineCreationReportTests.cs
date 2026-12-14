namespace Paradise.Rendering.WebGPU.Test;

/// <summary>What Dawn's backend reports of the pipelines it builds (#522): each one once, with the time its call took and
/// what the pipeline cache gave it.</summary>
public class PipelineCreationReportTests
{
    private static ShaderProgramDesc Triangle() => ShaderProgramLoader.Load(typeof(PipelineCreationReportTests).Assembly, "Shaders.triangle");

    private static ShaderProgramDesc Compute() =>
        ShaderProgramLoader.Load(typeof(PipelineCreationReportTests).Assembly, "Shaders.resourceRetirement");

    [Test]
    public async Task a_built_pipeline_is_reported_once_with_its_time()
    {
        using var renderer = TryCreateHeadlessOrSkip(new WebGpuRendererOptions { PipelineCache = null });
        if (renderer is null) return;
        var log = renderer.PipelineCreations;
        log.Recording = true;
        var triangle = Triangle();

        renderer.CreatePipeline(triangle, renderer.ColorFormat);
        renderer.CreatePipeline(triangle, renderer.ColorFormat);
        renderer.CreateComputePipeline(Compute());

        await Assert.That(log.Count).IsEqualTo(2L);
        var render = log.Records[0];
        await Assert.That(render.Sequence).IsEqualTo(0L);
        await Assert.That(render.Kind).IsEqualTo(PipelineKind.Render);
        await Assert.That(render.Program).IsEqualTo("Shaders.triangle");
        await Assert.That(render.EntryPoint).IsEqualTo(triangle.Modules.First(m => m.Stage == ShaderStage.Vertex).EntryPoint);
        await Assert.That(render.FragmentEntryPoint).IsEqualTo(triangle.Modules.First(m => m.Stage == ShaderStage.Fragment).EntryPoint);
        await Assert.That(render.Duration).IsGreaterThan(TimeSpan.Zero);
        await Assert.That(render.Cache).IsEqualTo(PipelineCacheOutcome.Unknown);
        var compute = log.Records[1];
        await Assert.That(compute.Kind).IsEqualTo(PipelineKind.Compute);
        await Assert.That(compute.Program).IsEqualTo("Shaders.resourceRetirement");
        await Assert.That(compute.FragmentEntryPoint).IsNull();
        await Assert.That(compute.Duration).IsGreaterThan(TimeSpan.Zero);
        await Assert.That(log.Duration).IsEqualTo(render.Duration + compute.Duration);
    }

    [Test]
    public async Task a_second_renderer_over_a_filled_cache_reports_the_hit()
    {
        var options = new WebGpuRendererOptions { PipelineCache = new WebGpuPipelineCache() };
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
            renderer.CreatePipeline(Triangle(), renderer.ColorFormat);
            renderer.CreateComputePipeline(Compute());
            return [.. renderer.PipelineCreations.Records.ToArray().Select(r => r.Cache)];
        }
    }

    private static WebGpuRenderer? TryCreateHeadlessOrSkip(WebGpuRendererOptions options)
    {
        try
        {
            return WebGpuRenderer.CreateHeadless(options);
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
