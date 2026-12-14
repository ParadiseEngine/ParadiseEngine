namespace Paradise.Rendering.Vulkan.Test;

/// <summary>The <c>VkPipelineCache</c> a renderer keeps on disk between runs.</summary>
public class PipelineCacheGpuTests
{
    [Test]
    public async Task a_renderer_saves_its_pipeline_cache_and_a_later_one_keeps_it()
    {
        using var directory = new TemporaryDirectory();
        var options = new VulkanRendererOptions { PipelineCacheDirectory = directory.Path };
        using (var first = VulkanTest.CreateOrSkip(options: options))
        {
            if (first is null) return;
            first.CreateComputePipeline(VulkanTest.Load("compute"));
        }
        var files = Directory.GetFiles(directory.Path);
        await Assert.That(files.Length).IsEqualTo(1);
        var saved = File.ReadAllBytes(files[0]);

        using (var second = VulkanTest.CreateOrSkip(options: options))
        {
            second!.CreateComputePipeline(VulkanTest.Load("compute"));
        }

        // The later renderer loaded the file, so what it saves still holds at least what the first compiled.
        await Assert.That(Directory.GetFiles(directory.Path).Length).IsEqualTo(1);
        await Assert.That(new FileInfo(files[0]).Length).IsGreaterThanOrEqualTo(saved.Length);
    }

    [Test]
    public async Task a_renderer_that_builds_no_pipeline_writes_no_cache()
    {
        using var directory = new TemporaryDirectory();
        using (var renderer = VulkanTest.CreateOrSkip(options: new VulkanRendererOptions { PipelineCacheDirectory = directory.Path }))
        {
            if (renderer is null) return;
        }
        await Assert.That(Directory.Exists(directory.Path) ? Directory.GetFiles(directory.Path).Length : 0).IsEqualTo(0);
    }

    [Test]
    public async Task a_damaged_cache_file_is_ignored_and_replaced()
    {
        using var directory = new TemporaryDirectory();
        var options = new VulkanRendererOptions { PipelineCacheDirectory = directory.Path };
        using (var first = VulkanTest.CreateOrSkip(options: options))
        {
            if (first is null) return;
            first.CreateComputePipeline(VulkanTest.Load("compute"));
        }
        var path = Directory.GetFiles(directory.Path).Single();
        var damaged = File.ReadAllBytes(path);
        damaged[^1] ^= 0xFF;
        File.WriteAllBytes(path, damaged);

        using (var second = VulkanTest.CreateOrSkip(options: options))
        {
            second!.CreateComputePipeline(VulkanTest.Load("compute"));
            await Assert.That(second.ValidationErrorCount).IsEqualTo(0);
        }

        await Assert.That(File.ReadAllBytes(path)).IsNotEquivalentTo(damaged);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "paradise-vulkan-cache-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
        }
    }
}
