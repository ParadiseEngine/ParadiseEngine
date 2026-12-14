namespace Paradise.Rendering.Vulkan.Test;

/// <summary>What the Vulkan backend reports of the pipelines it builds (#522): each one once, with the time its call took
/// and, from the driver's creation feedback, whether the pipeline cache spared the compile.</summary>
public class PipelineCreationReportGpuTests
{
    [Test]
    public async Task a_built_pipeline_is_reported_once_with_its_time()
    {
        // A cache of its own: the default per-user one may already hold these pipelines from earlier runs.
        var directory = Path.Combine(Path.GetTempPath(), "paradise-vulkan-report-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var renderer = VulkanTest.CreateOrSkip(options: new VulkanRendererOptions { PipelineCacheDirectory = directory });
            if (renderer is null) return;
            var log = renderer.PipelineCreations;
            log.Recording = true;
            var cull = VulkanTest.Load("cull");

            renderer.CreatePipeline(cull, renderer.ColorFormat);
            renderer.CreatePipeline(cull, renderer.ColorFormat);
            renderer.CreateComputePipeline(VulkanTest.Load("compute"));

            await Assert.That(log.Count).IsEqualTo(2L);
            var render = log.Records[0];
            await Assert.That(render.Kind).IsEqualTo(PipelineKind.Render);
            await Assert.That(render.Program).IsEqualTo("Shaders.cull");
            await Assert.That(render.EntryPoint).IsEqualTo(cull.Modules.First(m => m.Stage == ShaderStage.Vertex).EntryPoint);
            await Assert.That(render.Duration).IsGreaterThan(TimeSpan.Zero);
            var compute = log.Records[1];
            await Assert.That(compute.Kind).IsEqualTo(PipelineKind.Compute);
            await Assert.That(compute.Program).IsEqualTo("Shaders.compute");
            await Assert.That(compute.Duration).IsGreaterThan(TimeSpan.Zero);
            // The cache directory is new, so a driver that gives feedback can only say the cache did not spare the compile.
            var expected = renderer.PipelineCreationFeedbackForTest ? PipelineCacheOutcome.Miss : PipelineCacheOutcome.Unknown;
            await Assert.That(render.Cache).IsEqualTo(expected);
            await Assert.That(compute.Cache).IsEqualTo(expected);
            await Assert.That(renderer.ValidationErrorCount).IsEqualTo(0);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task a_second_renderer_over_a_filled_cache_reports_what_the_driver_says()
    {
        var directory = Path.Combine(Path.GetTempPath(), "paradise-vulkan-report-" + Guid.NewGuid().ToString("N"));
        try
        {
            var options = new VulkanRendererOptions { PipelineCacheDirectory = directory };
            using (var first = VulkanTest.CreateOrSkip(options: options))
            {
                if (first is null) return;
                first.CreateComputePipeline(VulkanTest.Load("compute"));
            }
            using var second = VulkanTest.CreateOrSkip(options: options);
            second!.PipelineCreations.Recording = true;
            second.CreateComputePipeline(VulkanTest.Load("compute"));

            var outcome = second.PipelineCreations.Records[0].Cache;
            // Whether the cache spared the compile is the driver's to say: lavapipe reports a miss even here. Without
            // feedback it is unknown.
            if (second.PipelineCreationFeedbackForTest)
                await Assert.That(outcome is PipelineCacheOutcome.Hit or PipelineCacheOutcome.Miss).IsTrue();
            else
                await Assert.That(outcome).IsEqualTo(PipelineCacheOutcome.Unknown);
            await Assert.That(second.ValidationErrorCount).IsEqualTo(0);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
