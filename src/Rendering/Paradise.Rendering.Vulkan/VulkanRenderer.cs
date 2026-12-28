using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Paradise.Rendering.Internal;
using Paradise.Rendering.Vulkan.Internal;
using Paradise.Windowing;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace Paradise.Rendering.Vulkan;

/// <summary>Implements <see cref="IRenderer"/> on Vulkan 1.3 with dynamic rendering, synchronization2 and timeline
/// semaphores, for a window surface or an owned headless target. A Vulkan 1.2 device with the dynamic rendering and
/// synchronization2 extensions (Mesa's Dozen under WSL2) works too.</summary>
/// <remarks>Destroy calls invalidate handles at once; native storage is retired after the timeline passes the last
/// submission that could use it. Barriers are derived per resource from how each pass binds it. Optional device
/// features (ray queries and pipelines, mesh shaders, bindless, async compute, indirect count) are reported through
/// the <see cref="IRenderer"/> capabilities and are off where the device lacks them.</remarks>
public sealed unsafe partial class VulkanRenderer : IReadbackRenderer
{
    private readonly VulkanDevice _device;
    private readonly IVulkanTarget _target;
    private readonly Timeline _graphics;
    private readonly Timeline? _compute;
    private readonly CommandRing _graphicsCommands;
    private readonly CommandRing? _computeCommands;
    private readonly StagingBelt _staging;
    private readonly Retirement _retirement;
    private readonly Descriptors _descriptors;
    private readonly ShaderModules _modules;
    private readonly Pipelines _pipelines;
    private readonly ILogger _logger;
    private readonly VulkanRendererOptions _options;
    private readonly CaptureRequests _captures = new();

    private readonly SlotTable<BufferResource> _buffers = new();
    private readonly SlotTable<TextureResource> _textures = new();
    private readonly SlotTable<ViewResource> _views = new();
    private readonly SlotTable<SamplerResource> _samplers = new();
    private readonly SlotTable<BindGroupResource> _bindGroups = new();
    private readonly SlotTable<PipelineResource> _renderPipelines = new();
    private readonly SlotTable<PipelineResource> _computePipelines = new();
    private readonly SlotTable<PipelineResource> _rayTracingPipelines = new();
    private readonly SlotTable<AccelerationStructureResource> _accelerationStructures = new();
    private readonly Dictionary<PipelineHandle, bool> _pipelineHasDepth = [];

    /// <summary>The graphics and compute families, which resources an async pass may bind are shared between; null
    /// without a separate compute family.</summary>
    private readonly uint* _sharedFamilies;

    private VkCommandBuffer _uploads;
    private bool _uploadsOpen;
    private ulong _uploadBatch;
    private uint _copyGeneration;
    private int _disposeGate;
    private volatile bool _disposed;

    private VulkanRenderer(in SurfaceDescriptor surface, VulkanRendererOptions options, ILogger? logger)
    {
        _options = options;
        _logger = logger ?? NullLogger.Instance;
        var headless = surface.Platform == SurfacePlatform.Headless;
        var descriptor = surface;
        _device = VulkanDevice.Create(options, headless ? null : api => SurfaceFactory.Create(api, descriptor), _logger);
        try
        {
            _graphics = new Timeline(_device.Api, _device.GraphicsQueue, _device.GraphicsFamily);
            _graphicsCommands = new CommandRing(_device.Api, _device.GraphicsFamily);
            if (_device.HasAsyncCompute)
            {
                _compute = new Timeline(_device.Api, _device.ComputeQueue, _device.ComputeFamily);
                _computeCommands = new CommandRing(_device.Api, _device.ComputeFamily);
                _sharedFamilies = (uint*)NativeMemory.Alloc(2, sizeof(uint));
                _sharedFamilies[0] = _device.GraphicsFamily;
                _sharedFamilies[1] = _device.ComputeFamily;
            }
            _staging = new StagingBelt(_device);
            _retirement = new Retirement(_device);
            _descriptors = new Descriptors(_device);
            _modules = new ShaderModules(_device);
            _pipelines = new Pipelines(_device, _descriptors, _modules, _retirement, _graphics, options.PipelineCacheDirectory);
            _target = headless
                ? new OffscreenTarget(_device, _retirement, _graphics, surface.Width, surface.Height)
                : new SwapchainTarget(_device, surface.Width, surface.Height, options.AllowCapture, options.PresentMode, Math.Max(1, options.FramesInFlight));
            InitializeTimestamps();
        }
        catch
        {
            _device.Api.vkDeviceWaitIdle();
            DestroyCore();
            throw;
        }
    }

    /// <summary>Creates a renderer for a window surface or a headless B8G8R8A8 target.</summary>
    /// <exception cref="VulkanUnavailableException">No device qualifies.</exception>
    public static VulkanRenderer Create(in SurfaceDescriptor surface, VulkanRendererOptions? options = null, ILogger? logger = null) =>
        new(in surface, options ?? new VulkanRendererOptions(), logger);

    /// <summary>Creates a headless renderer with an owned B8G8R8A8 target.</summary>
    public static VulkanRenderer CreateHeadless(uint width = 1, uint height = 1, ILogger? logger = null) =>
        Create(SurfaceDescriptor.Headless(width, height), null, logger);

    /// <summary>Creates a headless renderer as <paramref name="options"/> describe.</summary>
    public static VulkanRenderer CreateHeadless(VulkanRendererOptions options, uint width = 1, uint height = 1, ILogger? logger = null) =>
        Create(SurfaceDescriptor.Headless(width, height), options, logger);

    /// <summary>Whether this machine's Vulkan loader is recent enough for the backend, without creating a device.</summary>
    public static bool IsSupported()
    {
        try
        {
            VulkanDevice.EnsureLoader();
            return vkEnumerateInstanceVersion() >= VkVersion.Version_1_2;
        }
        catch (VulkanUnavailableException)
        {
            return false;
        }
    }

    /// <summary>The physical device's name, for logs and benchmark reports.</summary>
    public string DeviceName => _device.Name;

    /// <inheritdoc/>
    /// <remarks>The physical device's name, its driver (<c>VkPhysicalDeviceDriverProperties</c>) and its type, which is
    /// <see cref="GpuAdapterType.Cpu"/> for lavapipe and for Dozen on WARP.</remarks>
    public GpuAdapterInfo Adapter => _device.Adapter;

    /// <summary>How long a synchronous readback, capture or frame wait waits for submitted GPU work.</summary>
    /// <remarks>Five seconds unless <c>PARADISE_GPU_TIMEOUT_SECONDS</c> says otherwise.</remarks>
    public TimeSpan ReadbackTimeout { get; set; } = DefaultReadbackTimeout();

    private static TimeSpan DefaultReadbackTimeout() =>
        double.TryParse(Environment.GetEnvironmentVariable("PARADISE_GPU_TIMEOUT_SECONDS"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromSeconds(5);

    public TextureFormat ColorFormat => _target.ColorFormat;

    public TextureCompressionFormats SupportedTextureCompression => _device.Features.Compression;

    public uint UniformBufferOffsetAlignment => Math.Max(256u, (uint)_device.Limits.minUniformBufferOffsetAlignment);

    /// <remarks>The device's per-stage limit, or its per-set one where that is less, since one group may hold them all.</remarks>
    public uint MaxSampledTexturesPerShaderStage
    {
        get
        {
            var offered = Math.Min(_device.Limits.maxPerStageDescriptorSampledImages, _device.Limits.maxDescriptorSetSampledImages);
            return Math.Max(IRenderer.DefaultMaxSampledTexturesPerShaderStage, Math.Min(offered, _options.MaxSampledTexturesPerShaderStage ?? offered));
        }
    }

    public bool SupportsIndirectFirstInstance => _device.Features.IndirectFirstInstance;

    public bool SupportsMultiDrawIndirect => _device.Features.MultiDrawIndirect;

    public bool SupportsMultiDrawIndirectCount => _device.Features.DrawIndirectCount;

    public bool SupportsBindless => _device.Features.Bindless;

    public bool SupportsAsyncCompute => _device.Features.AsyncCompute;

    public bool SupportsRayQuery => _device.Features.RayQuery;

    public bool SupportsRayTracingPipeline => _device.Features.RayTracingPipeline;

    public bool SupportsMeshShaders => _device.Features.MeshShaders;

    public bool SupportsSubgroupOperations => _device.Features.Subgroups;

    public uint SubgroupSize => _device.Features.SubgroupSize;

    public bool SupportsShaderInt64Atomics => _device.Features.Int64Atomics;

    /// <summary>Whether the device was created with a task stage for mesh pipelines.</summary>
    public bool SupportsTaskShaders => _device.Features.TaskShaders;

    /// <summary>The most elements an unbounded (bindless) binding holds; zero without <see cref="SupportsBindless"/>.</summary>
    public uint BindlessCapacity => SupportsBindless ? _descriptors.BindlessCapacity : 0;

    /// <summary>Errors the validation layer has reported so far; zero without <see cref="VulkanRendererOptions.Validation"/>.</summary>
    public int ValidationErrorCount => _device.Validation.ErrorCount;

    /// <summary>The native objects, for libraries that record or allocate on the renderer's device.</summary>
    public VulkanNativeHandles NativeHandles
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return new VulkanNativeHandles(_device.Instance, _device.PhysicalDevice, _device.Device, _device.GraphicsQueue,
                _device.GraphicsFamily, _device.ComputeQueue, _device.ComputeFamily, _device.Allocator,
                _device.Core13 ? VkVersion.Version_1_3 : VkVersion.Version_1_2);
        }
    }

    /// <summary>The native buffer behind <paramref name="handle"/>, borrowed for interop.</summary>
    public VkBuffer GetNativeBuffer(BufferHandle handle) => ResolveBuffer(handle).Buffer;

    /// <summary>The native image and default view behind <paramref name="handle"/>, borrowed for interop.</summary>
    /// <remarks>The image's layout is the renderer's to track: use it only inside a <see cref="VulkanHostPass"/>.</remarks>
    public (VkImage Image, VkImageView View, VkFormat Format) GetNativeTexture(TextureHandle handle)
    {
        var texture = ResolveTexture(handle);
        return (texture.Image, texture.DefaultView, texture.Format);
    }

    public void Resize(uint width, uint height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _target.Resize(width, height);
    }

    /// <summary>Clears the color target to <paramref name="clearColor"/> and presents it.</summary>
    public void RenderClearFrame(in ColorRgba clearColor)
    {
        var passes = new RenderPassDesc[1];
        passes[0] = new RenderPassDesc(1);
        passes[0][0] = new ColorAttachmentDesc(RenderViewHandle.Invalid, LoadOp.Clear, StoreOp.Store, clearColor);
        RenderCommand[] commands = [RenderCommand.FromBeginPass(0), RenderCommand.FromEndPass()];
        Submit(new RenderCommandStream(commands, passes));
    }

    private void ThrowIfValidationFailed()
    {
        if (!_device.ValidationEnabled || _device.Validation.ErrorCount == 0) return;
        var errors = _device.Validation.DrainErrors();
        if (errors.Count > 0) throw new VulkanValidationException(errors);
    }

    /// <summary>Makes a resource about to be created concurrent between the graphics and compute families when the
    /// device has both, so an async pass may bind it without a queue family ownership transfer.</summary>
    private bool ShareWithCompute(ref VkSharingMode mode, ref uint familyCount, ref uint* families)
    {
        if (_sharedFamilies is null) return false;
        mode = VkSharingMode.Concurrent;
        familyCount = 2;
        families = _sharedFamilies;
        return true;
    }

    /// <summary>Destroys native storage whose submissions completed.</summary>
    private void Collect()
    {
        if (_retirement.Count > 0) _retirement.Collect(_graphics);
    }

    /// <summary>The timeline value native storage destroyed now must outlive.</summary>
    private ulong RetireValue(ulong lastBatch) => _uploadsOpen && lastBatch == _uploadBatch ? _graphics.Next : _graphics.Submitted;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeGate, 1) != 0) return;
        _disposed = true;
        _captures.CloseAndFault(new ObjectDisposedException(nameof(VulkanRenderer), "The renderer was disposed before a frame could serve this capture."));
        try
        {
            if (_uploadsOpen) FlushUploads();
            _device.Api.vkDeviceWaitIdle();
        }
        finally
        {
            foreach (var pipeline in _renderPipelines.Values()) pipeline.Lease?.Dispose();
            foreach (var pipeline in _computePipelines.Values()) pipeline.Lease?.Dispose();
            foreach (var pipeline in _rayTracingPipelines.Values()) ReleaseRayTracingPipeline(pipeline);
            foreach (var group in _bindGroups.Values()) ReleaseBindGroup(group, 0);
            foreach (var view in _views.Values()) ReleaseView(view, 0);
            foreach (var texture in _textures.Values()) ReleaseTexture(texture, 0);
            foreach (var structure in _accelerationStructures.Values()) ReleaseAccelerationStructure(structure, 0);
            foreach (var buffer in _buffers.Values()) ReleaseBuffer(buffer, 0);
            foreach (var sampler in _samplers.Values()) _retirement.Add(new Retirement.Entry(0, Retirement.Kind.Sampler, sampler.Sampler.Handle));
            DestroyCore();
        }
    }

    /// <summary>Destroys what the constructor creates, in reverse; each part may be missing when the constructor
    /// failed partway.</summary>
    private void DestroyCore()
    {
        DisposeTimestamps();
        _target?.Dispose();
        _pipelines?.Dispose();
        _retirement?.CollectAll();
        _modules?.Dispose();
        _descriptors?.Dispose();
        _staging?.Dispose();
        _computeCommands?.Dispose();
        _graphicsCommands?.Dispose();
        _compute?.Dispose();
        _graphics?.Dispose();
        _device.Dispose();
        if (_sharedFamilies is not null) NativeMemory.Free(_sharedFamilies);
    }

    /// <summary>Capture requests: the one part of the renderer other threads may touch.</summary>
    private sealed class CaptureRequests
    {
        private readonly Queue<TaskCompletionSource<ColorReadback>> _requests = new();
        private readonly object _gate = new();
        private bool _closed;

        public bool IsEmpty
        {
            get
            {
                lock (_gate) return _requests.Count == 0;
            }
        }

        public bool TryEnqueue(TaskCompletionSource<ColorReadback> request)
        {
            lock (_gate)
            {
                if (_closed) return false;
                _requests.Enqueue(request);
                return true;
            }
        }

        public bool TryDequeue(out TaskCompletionSource<ColorReadback> request)
        {
            lock (_gate) return _requests.TryDequeue(out request!);
        }

        public void CloseAndFault(Exception reason)
        {
            lock (_gate)
            {
                if (_closed) return;
                _closed = true;
                while (_requests.TryDequeue(out var abandoned)) abandoned.TrySetException(reason);
            }
        }
    }
}
