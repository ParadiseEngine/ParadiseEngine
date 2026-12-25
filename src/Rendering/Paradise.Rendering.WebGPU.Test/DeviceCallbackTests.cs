using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Paradise.Rendering.WebGPU.Test;

/// <summary>What Dawn reports through the device's callbacks, and what it keeps in a pipeline cache.</summary>
/// <remarks>The device is requested through Dawn's C API (<c>DawnDevice</c>): WebGPUSharp 0.5.8's own
/// request never delivered an uncaptured error or a lost device to its callbacks.</remarks>
public class DeviceCallbackTests
{
    [Test]
    public async Task an_uncaptured_validation_error_reaches_the_logger()
    {
        var log = new DeviceLog();
        using var renderer = TryCreateHeadlessOrSkip(new WebGpuRendererOptions(), log);
        if (renderer is null) return;

        // A mappable-for-reading buffer may only be a copy destination besides.
        renderer.NativeDevice.CreateBuffer(new WebGpuSharp.BufferDescriptor
        {
            Label = "UncapturedErrorProbe",
            Size = 16,
            Usage = WebGpuSharp.BufferUsage.MapRead | WebGpuSharp.BufferUsage.Storage,
        });

        var started = Stopwatch.GetTimestamp();
        while (log.Entries.IsEmpty && Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5))
            await Task.Delay(1).ConfigureAwait(false);
        var errors = log.Entries.Where(entry => entry.Id == 61).ToArray();
        await Assert.That(errors.Length).IsEqualTo(1);
        await Assert.That(errors[0].Level).IsEqualTo(LogLevel.Error);
        await Assert.That(errors[0].Text).Contains("UncapturedErrorProbe");
    }

    [Test]
    public async Task a_device_loads_from_the_pipeline_cache_what_an_earlier_device_compiled()
    {
        var cache = new CountingCache();
        var options = new WebGpuRendererOptions { PipelineCache = cache };
        var program = ShaderProgramLoader.Load(typeof(DeviceCallbackTests).Assembly, "Shaders.resourceRetirement");
        using (var first = TryCreateHeadlessOrSkip(options))
        {
            if (first is null) return;
            first.Build(first.CreateComputePipeline(program));
        }
        await Assert.That(cache.Stores).IsGreaterThan(0);
        await Assert.That(((WebGpuPipelineCache)cache.Inner).Count).IsGreaterThan(0);

        var hits = cache.Hits;
        using var second = TryCreateHeadlessOrSkip(options);
        if (second is null) return;
        second.Build(second.CreateComputePipeline(program));
        await Assert.That(cache.Hits).IsGreaterThan(hits);
    }

    [Test]
    public async Task an_empty_or_failing_pipeline_cache_only_costs_compile_time()
    {
        var log = new DeviceLog();
        var program = ShaderProgramLoader.Load(typeof(DeviceCallbackTests).Assembly, "Shaders.resourceRetirement");
        using var renderer = TryCreateHeadlessOrSkip(new WebGpuRendererOptions { PipelineCache = new FailingCache() }, log);
        if (renderer is null) return;

        renderer.NativeDevice.PushErrorScope(WebGpuSharp.ErrorFilter.Validation);
        renderer.Build(renderer.CreateComputePipeline(program));
        renderer.Build(renderer.CreateComputePipeline(program));
        var (type, message) = renderer.NativeDevice.PopErrorScopeSync(5_000_000_000UL);

        await Assert.That(type).IsEqualTo(WebGpuSharp.ErrorType.NoError).Because(message ?? string.Empty);
        // Reported once a device, however often it fails.
        await Assert.That(log.Entries.Count(entry => entry.Id == 63)).IsEqualTo(1);
    }

    [Test]
    public async Task a_later_run_loads_from_the_disk_cache_what_an_earlier_run_compiled()
    {
        var directory = Path.Combine(Path.GetTempPath(), "paradise-dawn-cache-" + Guid.NewGuid().ToString("N"));
        var program = ShaderProgramLoader.Load(typeof(DeviceCallbackTests).Assembly, "Shaders.resourceRetirement");
        try
        {
            using (var first = TryCreateHeadlessOrSkip(new WebGpuRendererOptions { PipelineCache = new WebGpuDiskPipelineCache(directory) }))
            {
                if (first is null) return;
                first.Build(first.CreateComputePipeline(program));
            }
            await Assert.That(Directory.GetFiles(directory).Length).IsGreaterThan(0);

            // Another instance over the directory shares no memory with the first, as a new process would.
            var later = new CountingCache(new WebGpuDiskPipelineCache(directory));
            using (var second = TryCreateHeadlessOrSkip(new WebGpuRendererOptions { PipelineCache = later }))
            {
                second!.Build(second!.CreateComputePipeline(program));
            }
            await Assert.That(later.Hits).IsGreaterThan(0);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Test]
    public async Task damaged_disk_cache_files_are_compiled_again_without_errors()
    {
        var directory = Path.Combine(Path.GetTempPath(), "paradise-dawn-cache-" + Guid.NewGuid().ToString("N"));
        var program = ShaderProgramLoader.Load(typeof(DeviceCallbackTests).Assembly, "Shaders.resourceRetirement");
        try
        {
            using (var first = TryCreateHeadlessOrSkip(new WebGpuRendererOptions { PipelineCache = new WebGpuDiskPipelineCache(directory) }))
            {
                if (first is null) return;
                first.Build(first.CreateComputePipeline(program));
            }
            foreach (var file in Directory.GetFiles(directory))
            {
                var bytes = File.ReadAllBytes(file);
                bytes[^1] ^= 0xFF;
                File.WriteAllBytes(file, bytes);
            }

            var damaged = new CountingCache(new WebGpuDiskPipelineCache(directory));
            using var second = TryCreateHeadlessOrSkip(new WebGpuRendererOptions { PipelineCache = damaged });
            second!.NativeDevice.PushErrorScope(WebGpuSharp.ErrorFilter.Validation);
            second.Build(second.CreateComputePipeline(program));
            var (type, message) = second.NativeDevice.PopErrorScopeSync(5_000_000_000UL);

            await Assert.That(type).IsEqualTo(WebGpuSharp.ErrorType.NoError).Because(message ?? string.Empty);
            await Assert.That(damaged.Hits).IsEqualTo(0);
            await Assert.That(damaged.Stores).IsGreaterThan(0);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    // The cache trims its directory on the thread pool, which may still hold it.
    private static void DeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // A temporary directory left behind is harmless.
        }
    }

    private sealed class CountingCache(IWebGpuPipelineCache inner) : IWebGpuPipelineCache
    {
        private int _hits;
        private int _stores;

        public CountingCache() : this(new WebGpuPipelineCache())
        {
        }

        public IWebGpuPipelineCache Inner { get; } = inner;
        public int Hits => Volatile.Read(ref _hits);
        public int Stores => Volatile.Read(ref _stores);

        public int Load(ReadOnlySpan<byte> key, Span<byte> value)
        {
            var length = Inner.Load(key, value);
            if (length > 0) Interlocked.Increment(ref _hits);
            return length;
        }

        public void Store(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
        {
            Interlocked.Increment(ref _stores);
            Inner.Store(key, value);
        }
    }

    private sealed class FailingCache : IWebGpuPipelineCache
    {
        public int Load(ReadOnlySpan<byte> key, Span<byte> value) => throw new InvalidOperationException("Injected cache failure.");
        public void Store(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value) => throw new InvalidOperationException("Injected cache failure.");
    }

    private sealed class DeviceLog : ILogger
    {
        public ConcurrentQueue<(LogLevel Level, int Id, string Text)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Enqueue((logLevel, eventId.Id, formatter(state, exception)));
    }

    private static WebGpuRenderer? TryCreateHeadlessOrSkip(WebGpuRendererOptions options, ILogger? logger = null)
    {
        try
        {
            return GpuRequirement.Accept(WebGpuRenderer.CreateHeadless(options, logger: logger));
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
