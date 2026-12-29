using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Paradise.Rendering.WebGPU.Test;

public class ResourceRetirementTests
{
    [Test]
    public async Task offscreen_work_completes_after_its_inputs_and_pipeline_are_released()
    {
        using var renderer = TryCreateHeadlessOrSkip();
        if (renderer is null) return;

        var program = ShaderProgramLoader.Load(typeof(ResourceRetirementTests).Assembly, "Shaders.resourceRetirement");
        var output = renderer.CreateBuffer(new BufferDesc("RetirementOutput", 4, BufferUsage.Storage | BufferUsage.CopySrc));
        BufferHandle previousInput = default;
        TextureHandle previousTexture = default;
        for (var iteration = 0; iteration < 3; iteration++)
        {
            var retired = SubmitAndRetire(renderer, program, output, (uint)(iteration + 1) * 7);
            var bytes = renderer.ReadbackBuffer(output, 0, 4);
            await Assert.That(BitConverter.ToUInt32(bytes)).IsEqualTo((uint)(iteration + 1) * 448);

            await Assert.That(() => renderer.UpdateBuffer<uint>(retired.Input, 0, new uint[] { 1 }))
                .Throws<StaleHandleException>();
            await Assert.That(() => renderer.WriteTexture(retired.Texture, 0, new byte[4], 4, 1, 1, 1))
                .Throws<StaleHandleException>();
            await Assert.That(() => renderer.SubmitOffscreen(retired.Stream)).Throws<StaleHandleException>();

            if (previousInput.IsValid)
            {
                await Assert.That(retired.Input.Index).IsEqualTo(previousInput.Index);
                await Assert.That(retired.Input.Generation).IsNotEqualTo(previousInput.Generation);
                await Assert.That(retired.Texture.Index).IsEqualTo(previousTexture.Index);
                await Assert.That(retired.Texture.Generation).IsNotEqualTo(previousTexture.Generation);
            }
            previousInput = retired.Input;
            previousTexture = retired.Texture;
        }
        renderer.DestroyBuffer(output);
    }

    [Test]
    public async Task dispose_releases_explicit_views_and_compute_pipeline_slots()
    {
        using var renderer = TryCreateHeadlessOrSkip();
        if (renderer is null) return;

        var texture = renderer.CreateTexture(TextureDescriptor());
        renderer.CreateTextureView(new TextureViewDesc("RetirementView", texture, TextureViewDimension.D2, 0, 1));
        var program = ShaderProgramLoader.Load(typeof(ResourceRetirementTests).Assembly, "Shaders.resourceRetirement");
        renderer.CreateComputePipeline(program);
        await Assert.That(renderer.DeviceForTest.TextureViews.Count).IsEqualTo(1);
        await Assert.That(renderer.DeviceForTest.ComputePipelines.Count).IsEqualTo(1);

        renderer.Dispose();

        await Assert.That(renderer.DeviceForTest.TextureViews.Count).IsEqualTo(0);
        await Assert.That(renderer.DeviceForTest.ComputePipelines.Count).IsEqualTo(0);
    }

    [Test]
    public async Task dispose_destroys_a_retained_native_device_without_reporting_device_loss()
    {
        var log = new DeviceLog();
        using var renderer = TryCreateHeadlessOrSkip(log);
        if (renderer is null) return;
        // References of the host's own, which outlive the renderer's.
        using var device = renderer.NativeDevice;
        using var instance = renderer.NativeInstance;
        device.AddRef();
        instance.AddRef();
        var lost = device.GetLostFuture();
        await Assert.That(LossCompleted(instance, lost)).IsFalse();

        renderer.Dispose();
        var started = Stopwatch.GetTimestamp();
        var completed = LossCompleted(instance, lost);
        while (!completed && Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(1).ConfigureAwait(false);
            completed = LossCompleted(instance, lost);
        }

        await Assert.That(completed).IsTrue();
        await Assert.That(log.Events.Any(entry => entry.Level == LogLevel.Critical || entry.Id.Id == 62)).IsFalse();
    }

    /// <summary>A pipeline is built when a stream first binds it, which may be after its shader was destroyed, and one
    /// found in the cache must be of the same shader: Dawn gives a freed module's address to the next one.</summary>
    [Test]
    public async Task a_pipeline_outlives_the_uncached_shader_it_is_built_from()
    {
        using var renderer = TryCreateHeadlessOrSkip();
        if (renderer is null) return;
        var red = CreatePipelineAndDestroyShader(renderer, "1.0, 0.0, 0.0");
        var green = CreatePipelineAndDestroyShader(renderer, "0.0, 1.0, 0.0");

        await Assert.That(Draw(renderer, red).AsSpan(0, 3).ToArray()).IsEquivalentTo(new byte[] { 0, 0, 255 });
        await Assert.That(Draw(renderer, green).AsSpan(0, 3).ToArray()).IsEquivalentTo(new byte[] { 0, 255, 0 });
        await Assert.That(renderer.PipelineCacheCountForTest).IsEqualTo(2);
    }

    private static PipelineHandle CreatePipelineAndDestroyShader(WebGpuRenderer renderer, string color)
    {
        var shader = renderer.CreateShader(new ShaderDesc("Uncached", ShaderStage.Vertex | ShaderStage.Fragment, System.Text.Encoding.UTF8.GetBytes($$"""
            @vertex fn vs_main(@builtin(vertex_index) i : u32) -> @builtin(position) vec4<f32> {
                return vec4<f32>(f32(i & 1u) * 4.0 - 1.0, f32(i >> 1u) * 4.0 - 1.0, 0.5, 1.0);
            }
            @fragment fn fs_main() -> @location(0) vec4<f32> { return vec4<f32>({{color}}, 1.0); }
            """), "vs_main"));
        var pipeline = renderer.CreatePipeline(new PipelineDesc
        {
            Name = "Uncached",
            VertexShader = shader,
            VertexEntryPoint = "vs_main",
            FragmentShader = shader,
            FragmentEntryPoint = "fs_main",
            Topology = PrimitiveTopology.TriangleList,
            ColorFormat = renderer.ColorFormat,
        });
        renderer.DestroyShader(shader);
        return pipeline;
    }

    private static byte[] Draw(WebGpuRenderer renderer, PipelineHandle pipeline)
    {
        var commands = new ArrayBufferWriter<RenderCommand>();
        var encoder = new RenderCommandEncoder(commands);
        encoder.BeginPass(0);
        encoder.SetPipeline(pipeline);
        encoder.Draw(new DrawCommand(3, 1, 0, 0));
        encoder.EndPass();
        var pass = new RenderPassDesc(1, null);
        pass[0] = new ColorAttachmentDesc(RenderViewHandle.Invalid, LoadOp.Clear, StoreOp.Store, ColorRgba.Black);
        renderer.Submit(new RenderCommandStream(commands.WrittenMemory, new[] { pass }));
        return renderer.ReadbackColor(out _, out _);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task failed_capture_wait_settles_every_request_and_retires_staging_even_if_cleanup_fails(bool cleanupFails)
    {
        using var renderer = TryCreateHeadlessOrSkip();
        if (renderer is null) return;
        var first = new TaskCompletionSource<ColorReadback>();
        var second = new TaskCompletionSource<ColorReadback>();
        var cancelled = new TaskCompletionSource<ColorReadback>();
        cancelled.SetCanceled();
        var requests = new[] { first, second, cancelled };
        var buffers = requests.Select(_ => renderer.NativeDevice.CreateBuffer(new Paradise.WebGPU.BufferDescriptor
        {
            Label = "FailedCaptureStaging"u8, Size = 256,
            Usage = Paradise.WebGPU.BufferUsage.MapRead | Paradise.WebGPU.BufferUsage.CopyDst,
        })).ToArray();
        // A reference of the test's own, to ask the buffers afterwards.
        foreach (var buffer in buffers) buffer.AddRef();
        var pending = requests.Select((request, index) => (request, buffers[index], 1u, 1u, 256u)).ToList();
        var timeout = new TimeoutException("Injected queue completion timeout.");
        var cleanupError = new InvalidOperationException("Injected staging cleanup failure.");
        var destroyCalls = 0;
        var allSettledBeforeCleanup = true;
        Action<Paradise.WebGPU.Buffer>? destroy = cleanupFails ? buffer =>
        {
            allSettledBeforeCleanup &= requests.All(request => request.Task.IsCompleted);
            buffer.Destroy();
            buffer.Dispose();
            if (++destroyCalls == 1) throw cleanupError;
        } : null;
        Action complete = () => renderer.CompletePendingCaptures(pending, () => throw timeout, destroy);

        if (cleanupFails)
        {
            var thrown = await Assert.That(complete).Throws<AggregateException>();
            await Assert.That(thrown!.InnerExceptions.Count).IsEqualTo(2);
            await Assert.That(ReferenceEquals(thrown.InnerExceptions[0], timeout)).IsTrue();
            await Assert.That(ReferenceEquals(thrown.InnerExceptions[1], cleanupError)).IsTrue();
            await Assert.That(destroyCalls).IsEqualTo(buffers.Length);
            await Assert.That(allSettledBeforeCleanup).IsTrue();
        }
        else
        {
            var thrown = await Assert.That(complete).Throws<TimeoutException>();
            await Assert.That(ReferenceEquals(thrown, timeout)).IsTrue();
        }
        await Assert.That(first.Task.IsFaulted && second.Task.IsFaulted).IsTrue();
        await Assert.That(ReferenceEquals(first.Task.Exception!.InnerException, timeout)).IsTrue();
        await Assert.That(ReferenceEquals(second.Task.Exception!.InnerException, timeout)).IsTrue();
        await Assert.That(cancelled.Task.IsCanceled).IsTrue();
        foreach (var buffer in buffers)
        {
            var mapping = renderer.NativeInstance.Complete(buffer.MapAsync(Paradise.WebGPU.MapMode.Read, 0, 4));
            await Assert.That(mapping.Status).IsNotEqualTo(Paradise.WebGPU.MapAsyncStatus.Success);
            await Assert.That(mapping.Message).Contains("destroyed");
            buffer.Dispose();
        }
    }

    private static bool LossCompleted(Paradise.WebGPU.Instance instance, Paradise.WebGPU.Future future) =>
        Internal.NativeWait.Poll(instance, future, 0);

    private sealed class DeviceLog : ILogger
    {
        public ConcurrentQueue<(LogLevel Level, EventId Id)> Events { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Events.Enqueue((logLevel, eventId));
    }

    private sealed record RetiredResources(BufferHandle Input, TextureHandle Texture, RenderCommandStream Stream);

    private static RetiredResources SubmitAndRetire(WebGpuRenderer renderer, ShaderProgramDesc program, BufferHandle output, uint multiplier)
    {
        var input = renderer.CreateBufferWithData<uint>(new BufferDesc("RetirementInput", 0, BufferUsage.Storage), new uint[] { multiplier });
        var texture = renderer.CreateTexture(TextureDescriptor());
        renderer.WriteTexture(texture, 0, new byte[] { 64, 0, 0, 255 }, 4, 1, 1, 1);
        var view = renderer.CreateTextureView(new TextureViewDesc("RetirementView", texture, TextureViewDimension.D2, 0, 1));
        var sampler = renderer.CreateSampler(new SamplerDesc(
            "RetirementSampler", SamplerAddressMode.ClampToEdge, SamplerAddressMode.ClampToEdge, SamplerAddressMode.ClampToEdge,
            SamplerFilterMode.Nearest, SamplerFilterMode.Nearest, SamplerFilterMode.Nearest, 1));
        var pipeline = renderer.CreateComputePipeline(program);
        var group = renderer.CreateBindGroup(new BindGroupDesc("RetirementGroup", program.Layout.Groups[0], new[]
        {
            BindGroupEntryDesc.ForBuffer(0, input, 0, 4),
            BindGroupEntryDesc.ForTextureView(1, view),
            BindGroupEntryDesc.ForSampler(2, sampler),
            BindGroupEntryDesc.ForBuffer(3, output, 0, 4),
        }));
        var writer = new ArrayBufferWriter<RenderCommand>();
        var encoder = new RenderCommandEncoder(writer);
        encoder.BeginComputePass();
        encoder.SetComputePipeline(pipeline);
        encoder.SetBindGroup(0, group);
        encoder.Dispatch(new DispatchCommand(1, 1, 1));
        encoder.EndComputePass();
        var stream = new RenderCommandStream(writer.WrittenMemory, ReadOnlyMemory<RenderPassDesc>.Empty);

        renderer.SubmitOffscreen(stream);
        renderer.DestroyBindGroup(group);
        renderer.DestroySampler(sampler);
        renderer.DestroyTextureView(view);
        renderer.DestroyTexture(texture);
        renderer.DestroyBuffer(input);
        renderer.DestroyComputePipeline(pipeline);
        // Repeated release must remain harmless even without a retirement queue.
        renderer.DestroyBuffer(input);
        renderer.DestroyTexture(texture);

        return new RetiredResources(input, texture, stream);
    }

    private static TextureDesc TextureDescriptor() => new(
        "RetirementTexture", 1, 1, 1, 1, 1, TextureDimension.D2, TextureFormat.Rgba8Unorm,
        TextureUsage.TextureBinding | TextureUsage.CopyDst);

    private static WebGpuRenderer? TryCreateHeadlessOrSkip(ILogger? logger = null)
    {
        try
        {
            return GpuRequirement.Accept(WebGpuRenderer.CreateHeadless(logger: logger));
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
