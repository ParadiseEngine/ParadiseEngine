using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Paradise.Rendering.Internal;

using System;
using WgInstance = WebGpuSharp.Instance;
using WgAdapter = WebGpuSharp.Adapter;
using WgDevice = WebGpuSharp.Device;
using WgQueue = WebGpuSharp.Queue;
using WgSurface = WebGpuSharp.Surface;
using WgRequestAdapterOptions = WebGpuSharp.RequestAdapterOptions;
using WgPowerPreference = WebGpuSharp.PowerPreference;
using WgFeatureLevel = WebGpuSharp.FeatureLevel;
using WgShaderModule = WebGpuSharp.ShaderModule;
using WgShaderModuleWGSLDescriptor = WebGpuSharp.ShaderModuleWGSLDescriptor;
using WgBuffer = WebGpuSharp.Buffer;
using WgBufferDescriptor = WebGpuSharp.BufferDescriptor;
using WgRenderPipeline = WebGpuSharp.RenderPipeline;
using WgRenderPipelineDescriptor = WebGpuSharp.RenderPipelineDescriptor;
using WgVertexState = WebGpuSharp.VertexState;
using WgVertexBufferLayout = WebGpuSharp.VertexBufferLayout;
using WgVertexAttribute = WebGpuSharp.VertexAttribute;
using WgFragmentState = WebGpuSharp.FragmentState;
using WgColorTargetState = WebGpuSharp.ColorTargetState;
using WgPrimitiveState = WebGpuSharp.PrimitiveState;
using WgMultisampleState = WebGpuSharp.MultisampleState;
using WgTexture = WebGpuSharp.Texture;
using WgTextureView = WebGpuSharp.TextureView;
using WgTextureViewDescriptor = WebGpuSharp.TextureViewDescriptor;
using WgTextureDescriptor = WebGpuSharp.TextureDescriptor;
using WgExtent3D = WebGpuSharp.Extent3D;
using WgSampler = WebGpuSharp.Sampler;
using WgSamplerDescriptor = WebGpuSharp.SamplerDescriptor;
using WgCompareFunction = WebGpuSharp.CompareFunction;
using WgBindGroup = WebGpuSharp.BindGroup;
using WgBindGroupDescriptor = WebGpuSharp.BindGroupDescriptor;
using WgBindGroupEntry = WebGpuSharp.BindGroupEntry;
using WgBindGroupLayout = WebGpuSharp.BindGroupLayout;
using WgBindGroupLayoutDescriptor = WebGpuSharp.BindGroupLayoutDescriptor;
using WgBindGroupLayoutEntry = WebGpuSharp.BindGroupLayoutEntry;
using WgBufferBindingLayout = WebGpuSharp.BufferBindingLayout;
using WgBufferBindingType = WebGpuSharp.BufferBindingType;
using WgTextureBindingLayout = WebGpuSharp.TextureBindingLayout;
using WgTextureSampleType = WebGpuSharp.TextureSampleType;
using WgTextureViewDimension = WebGpuSharp.TextureViewDimension;
using WgSamplerBindingLayout = WebGpuSharp.SamplerBindingLayout;
using WgSamplerBindingType = WebGpuSharp.SamplerBindingType;
using WgPipelineLayout = WebGpuSharp.PipelineLayout;
using WgPipelineLayoutDescriptor = WebGpuSharp.PipelineLayoutDescriptor;
using WgComputePipeline = WebGpuSharp.ComputePipeline;
using WgComputePipelineDescriptor = WebGpuSharp.ComputePipelineDescriptor;
using WgComputeState = WebGpuSharp.ComputeState;
using WgStorageTextureBindingLayout = WebGpuSharp.StorageTextureBindingLayout;
using WgStorageTextureAccess = WebGpuSharp.StorageTextureAccess;
using WgDepthStencilState = WebGpuSharp.DepthStencilState;
using WgOptionalBool = WebGpuSharp.OptionalBool;
using WgBlendState = WebGpuSharp.BlendState;
using WgBlendComponent = WebGpuSharp.BlendComponent;
using WgBlendOperation = WebGpuSharp.BlendOperation;
using WgBlendFactor = WebGpuSharp.BlendFactor;
using WgFeatureName = WebGpuSharp.FeatureName;
using WgShaderStage = WebGpuSharp.ShaderStage;

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>Owns the long-lived WebGPU instance/adapter/device/queue chain plus the slot tables
/// that map <see cref="Paradise.Rendering"/> handles to native WebGPUSharp objects. Constructed
/// once per <see cref="WebGpuRenderer"/>. Adapter selection takes an optional compatible
/// <see cref="WgSurface"/> — pass <c>null</c> to drive the headless adapter path (no swapchain).</summary>
internal sealed partial class WebGpuDevice : IDisposable
{
    public WgInstance Instance { get; }
    public WgAdapter Adapter { get; }
    public WgDevice Device { get; }
    public WgQueue Queue { get; }

    public SlotTable<WgShaderModule> Shaders { get; } = new();
    public SlotTable<WgBuffer> Buffers { get; } = new();
    public SlotTable<DeferredRenderPipeline> Pipelines { get; } = new();
    // Compute pipelines live in their own slot space (and their own public handle type) so the
    // render-pipeline side tables — depth flags, content cache — never see them.
    public SlotTable<DeferredComputePipeline> ComputePipelines { get; } = new();

    /// <summary>The queue that builds pipelines through Dawn's asynchronous creation once a stream binds them; null
    /// where every pipeline is built in the call that creates it.</summary>
    public PipelineBuilder? Builder { get; private set; }
    // One default view per texture covers the common sampled-2D + depth-attachment cases; explicit
    // TextureViews (below) provide per-layer / D2-array views for the shadow-map array.
    public SlotTable<TextureEntry> Textures { get; } = new();
    public SlotTable<WgTextureView> TextureViews { get; } = new();
    public SlotTable<WgSampler> Samplers { get; } = new();
    public SlotTable<WgBindGroup> BindGroups { get; } = new();

    /// <summary>The texture compression families the device was granted; the transcoder picks
    /// among them and falls back to RGBA32 when none fits.</summary>
    public TextureCompressionFormats TextureCompression { get; private set; }

    /// <summary>True when the adapter granted timestamp queries — what per-pass GPU timing needs.</summary>
    public bool SupportsTimestampQuery { get; private set; }

    /// <summary>True when the adapter granted <c>IndirectFirstInstance</c>, so indirect draws honour a non-zero first instance.</summary>
    public bool SupportsIndirectFirstInstance { get; private set; }

    /// <summary>True when the adapter granted Dawn's multi-draw indirect, requested only on an instance created with <c>allow_unsafe_apis</c>.</summary>
    public bool SupportsMultiDrawIndirect { get; private set; }

    /// <summary>The adapter Dawn chose, as it describes it; read once, when the device is created.</summary>
    public GpuAdapterInfo AdapterInfo { get; private set; } = s_unknownAdapter;

    private static readonly GpuAdapterInfo s_unknownAdapter = new("Dawn", "", "", GpuAdapterType.Unknown);

    /// <summary>The adapter behind <paramref name="device"/>; of unknown type and no name where Dawn does not answer,
    /// which <see cref="GpuAdapterInfo.IsIdentified"/> tells from an adapter Dawn described.</summary>
    internal static GpuAdapterInfo Describe(WgDevice device) =>
        device.GetAdapterInfo(out var info) == WebGpuSharp.Status.Success
            ? Describe(info.BackendType, info.AdapterType, info.Device, info.Description)
            : s_unknownAdapter;

    /// <summary>What Dawn says of an adapter, in the backend's own terms.</summary>
    internal static GpuAdapterInfo Describe(WebGpuSharp.BackendType backend, WebGpuSharp.AdapterType type, string? device, string? description) =>
        new($"Dawn on {backend}", device ?? "", description ?? "", type switch
        {
            WebGpuSharp.AdapterType.DiscreteGPU => GpuAdapterType.Discrete,
            WebGpuSharp.AdapterType.IntegratedGPU => GpuAdapterType.Integrated,
            WebGpuSharp.AdapterType.CPU => GpuAdapterType.Cpu,
            _ => GpuAdapterType.Unknown,
        });

    /// <summary>The sampled textures a shader stage the device was created with: what the adapter offers, or what the host held it to.</summary>
    public uint MaxSampledTexturesPerShaderStage { get; private set; }

    /// <summary>Device-required alignment for dynamic uniform-buffer offsets. Draw-UBO rings
    /// must stride by a multiple of this (WebGPU guarantees ≤ 256; we clamp up to 256 so ring
    /// layouts stay stable across adapters).</summary>
    public uint UniformBufferOffsetAlignment { get; private set; } = 256;

    private readonly RefCountedCache<string, WgBindGroupLayout> _bindGroupLayoutCache = new();
    private readonly Dictionary<BindGroupHandle, RefCountedCache<string, WgBindGroupLayout>.Lease> _bindGroupLayouts = [];
    private readonly RefCountedCache<ShaderModuleCacheKey, WgShaderModule> _shaderModuleCache = new();
    private readonly Dictionary<ShaderHandle, RefCountedCache<ShaderModuleCacheKey, WgShaderModule>.Lease> _shaderModuleLeases = [];
    private readonly Dictionary<ComputePipelineHandle, NativeResource<DeferredComputePipeline>> _computePipelineResources = [];

    private readonly record struct ShaderModuleCacheKey(string Wgsl, string EntryPoint, ShaderStage Stage);

    internal int ShaderCacheCount => _shaderModuleCache.Count;
    internal int BindGroupLayoutCacheCount => _bindGroupLayoutCache.Count;

    /// <summary>The references this device's objects were created with, released when it is disposed.</summary>
    public NativeReferences References { get; }

    private bool _disposed;
    private long _memoryPressure;

    // Where Dawn's callbacks for this device find its logger and pipeline cache (DawnDevice).
    private readonly nint _callbackSink;
    private DawnDevice.Sink? _sink;

    /// <summary>The pipeline cache's lookups so far: those it answered and those it could not.</summary>
    public (long Hits, long Misses) CacheLookups =>
        _sink is { } sink ? (Interlocked.Read(ref sink.CacheHits), Interlocked.Read(ref sink.CacheMisses)) : (0, 0);

    private WebGpuDevice(WgInstance instance, WgAdapter adapter, WgDevice device, WgQueue queue, nint callbackSink,
        NativeReferences references)
    {
        Instance = instance;
        Adapter = adapter;
        Device = device;
        Queue = queue;
        _callbackSink = callbackSink;
        References = references;
    }

    internal static WebGpuSharp.BackendType NativeBackend(WebGpuBackend backend) => backend switch
    {
        WebGpuBackend.Default => WebGpuSharp.BackendType.Undefined,
        WebGpuBackend.Vulkan => WebGpuSharp.BackendType.Vulkan,
        WebGpuBackend.Direct3D12 => WebGpuSharp.BackendType.D3D12,
        WebGpuBackend.Metal => WebGpuSharp.BackendType.Metal,
        _ => throw new ArgumentOutOfRangeException(nameof(backend), backend, "Unknown WebGPU backend."),
    };

    private const ulong AdapterTimeoutNs = 10_000_000_000UL; // 10s — generous for cold first-run on CI

    /// <param name="references">Where the device records what it creates, with what its caller already made on the
    /// instance (a window's surface); released here when no device could be created.</param>
    public static WebGpuDevice Create(WgInstance instance, WgSurface? compatibleSurface, ILogger? logger = null,
        WebGpuSharp.BackendType backendType = WebGpuSharp.BackendType.Undefined, bool allowUnsafeApis = false,
        IWebGpuPipelineCache? pipelineCache = null, bool skipShaderOptimizations = false, uint? maxSampledTextures = null,
        bool? useDxc = null, NativeReferences? references = null)
    {
        references ??= new NativeReferences();
        Direct3D12DeviceKeeper.Keep();
        try
        {
            var before = Environment.WorkingSet;
            var adapter = RequestAdapter(instance, compatibleSurface, backendType);
            references.Hold(adapter);
            var device = Create(instance, adapter, references, logger, allowUnsafeApis, pipelineCache, skipShaderOptimizations,
                maxSampledTextures, useDxc);
            device.AddMemoryPressure(Environment.WorkingSet - before);
            return device;
        }
        catch
        {
            references.Release();
            throw;
        }
    }

    private static WgAdapter RequestAdapter(WgInstance instance, WgSurface? compatibleSurface, WebGpuSharp.BackendType backendType)
    {
        var options = new WgRequestAdapterOptions
        {
            CompatibleSurface = compatibleSurface!,
            PowerPreference = WgPowerPreference.HighPerformance,
            FeatureLevel = WgFeatureLevel.Core,
            BackendType = backendType,
        };
        var unavailableMessage = backendType == WebGpuSharp.BackendType.Undefined
            ? "No WebGPU adapter available. On Linux without a GPU, install mesa-vulkan-drivers / libvulkan1 (lavapipe) for headless support."
            : $"No WebGPU adapter available for the requested {backendType} backend. No fallback was attempted.";
        WgAdapter? adapter;
        try
        {
            adapter = instance.RequestAdapterSync(in options, AdapterTimeoutNs);
        }
        catch (WebGpuSharp.WebGPUException exception)
        {
            throw new AdapterUnavailableException(unavailableMessage, exception);
        }

        return adapter ?? throw new AdapterUnavailableException(unavailableMessage);
    }

    private static WebGpuDevice Create(WgInstance instance, WgAdapter adapter, NativeReferences references, ILogger? logger,
        bool allowUnsafeApis, IWebGpuPipelineCache? pipelineCache, bool skipShaderOptimizations, uint? maxSampledTextures,
        bool? useDxc)
    {
        // Negotiate optional features up-front: each granted compression family is a KTX2
        // transcode target; with none the asset layer falls back to RGBA32 uploads.
        var compression = TextureCompressionFormats.None;
        if (adapter.HasFeature(WgFeatureName.TextureCompressionBC)) compression |= TextureCompressionFormats.Bc;
        if (adapter.HasFeature(WgFeatureName.TextureCompressionETC2)) compression |= TextureCompressionFormats.Etc2;
        if (adapter.HasFeature(WgFeatureName.TextureCompressionASTC)) compression |= TextureCompressionFormats.Astc;
        // Timestamp queries cost nothing until a pass asks to be timed; requesting them up front
        // is what lets a profiler be switched on at runtime rather than at device creation. Only a
        // profiling build asks: a shipping build must not depend on an optional feature it never uses.
#if PARADISE_PROFILING
        var supportsTimestamps = adapter.HasFeature(WgFeatureName.TimestampQuery);
#else
        var supportsTimestamps = false;
#endif
        // Without it WebGPU turns an indirect draw with a non-zero first instance into a no-op, so
        // instanced batches culled on the GPU need it to address their slice of the instance buffer.
        var supportsIndirectFirstInstance = adapter.HasFeature(WgFeatureName.IndirectFirstInstance);
        // Dawn offers multi-draw only behind allow_unsafe_apis, so the adapter lists it only on such an instance.
        var supportsMultiDraw = allowUnsafeApis && adapter.HasFeature(DawnNative.MultiDrawIndirect);

        var features = new System.Collections.Generic.List<WgFeatureName>(6);
        if (compression.HasFlag(TextureCompressionFormats.Bc)) features.Add(WgFeatureName.TextureCompressionBC);
        if (compression.HasFlag(TextureCompressionFormats.Etc2)) features.Add(WgFeatureName.TextureCompressionETC2);
        if (compression.HasFlag(TextureCompressionFormats.Astc)) features.Add(WgFeatureName.TextureCompressionASTC);
        if (supportsTimestamps) features.Add(WgFeatureName.TimestampQuery);
        if (supportsIndirectFirstInstance) features.Add(WgFeatureName.IndirectFirstInstance);
        if (supportsMultiDraw) features.Add(DawnNative.MultiDrawIndirect);

        // Dawn may invoke the device's callbacks on foreign threads; the logger's sinks must be
        // thread-safe. Each device logs to its own, so each host routes device diagnostics itself.
        var sink = new DawnDevice.Sink(logger ?? NullLogger.Instance, pipelineCache);
        var (device, sinkId) = DawnDevice.Request(instance, adapter, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(features), sink,
            AdapterTimeoutNs,
            SampledTextureLimit(adapter.GetLimits()?.MaxSampledTexturesPerShaderStage ?? 0, maxSampledTextures), skipShaderOptimizations,
            useDxc);

        var queue = device.GetQueue();
        references.Hold(queue);
        var result = new WebGpuDevice(instance, adapter, device, queue, sinkId, references)
        {
            TextureCompression = compression,
            SupportsTimestampQuery = supportsTimestamps,
            SupportsIndirectFirstInstance = supportsIndirectFirstInstance,
            SupportsMultiDrawIndirect = supportsMultiDraw,
            _sink = sink,
        };
        var limits = device.GetLimits();
        result.UniformBufferOffsetAlignment = Math.Max(256, limits.MinUniformBufferOffsetAlignment);
        result.MaxSampledTexturesPerShaderStage = limits.MaxSampledTexturesPerShaderStage;
        result.AdapterInfo = Describe(device);
        return result;
    }

    /// <summary>Tells the collector what the adapter request and the device added to the process.</summary>
    /// <remarks>Dawn frees it only once WebGPUSharp's finalizers have released the instance, the adapter, the device and
    /// everything made on it, and the collector sees none of it: a host that allocates little between one renderer and
    /// the next would run no collection and keep every disposed renderer's backends (#612).</remarks>
    private void AddMemoryPressure(long bytes)
    {
        if (bytes <= 0) return;
        _memoryPressure = bytes;
        GC.AddMemoryPressure(bytes);
    }

    /// <summary>The limit to request: all the adapter offers, or <paramref name="requested"/> where that is less, and
    /// never below the default every device grants.</summary>
    internal static uint SampledTextureLimit(uint offered, uint? requested) =>
        Math.Max(IRenderer.DefaultMaxSampledTexturesPerShaderStage, Math.Min(offered, requested ?? offered));

    /// <summary>Creates an uncached native shader module and a fresh public handle from raw WGSL.</summary>
    /// <remarks>Use <see cref="CreateShaderModule"/> for the content-keyed reflected-program path.</remarks>
    public ShaderHandle CreateShader(string wgsl, string label)
    {
        var wgslDesc = new WgShaderModuleWGSLDescriptor { Code = wgsl };
        var module = Device.CreateShaderModuleWGSL(label, in wgslDesc)
            ?? throw new InvalidOperationException("ShaderModule creation returned null.");
        References.Hold(module);
        var (index, generation) = Shaders.Add(module);
        return new ShaderHandle(index, generation);
    }

    public WgShaderModule ResolveShader(ShaderHandle h)
    {
        if (!Shaders.TryGet(h.Index, h.Generation, out var module))
            throw new StaleHandleException($"Shader handle ({h.Index},{h.Generation}) is stale or invalid.");
        return module;
    }

    /// <summary>Invalidates a shader slot and releases its share of the native module cache.</summary>
    public bool DetachShader(ShaderHandle h, out WgShaderModule native)
    {
        if (!Shaders.Detach(h.Index, h.Generation, out native)) return false;
        if (_shaderModuleLeases.Remove(h, out var lease)) lease.Dispose();
        return true;
    }

    public bool TryResolveShader(ShaderHandle h, out WgShaderModule module) =>
        Shaders.TryGet(h.Index, h.Generation, out module);

    public BufferHandle CreateBuffer(in BufferDesc desc)
    {
        // The public renderer uploads through Queue.WriteBuffer and exposes no map/unmap API,
        // so buffers must not be left mapped at creation.
        var bd = new WgBufferDescriptor
        {
            Label = desc.Name ?? string.Empty,
            Size = desc.Size,
            Usage = FormatConversions.ToWgpu(desc.Usage),
        };
        var buffer = Device.CreateBuffer(ref bd)
            ?? throw new InvalidOperationException("Buffer creation returned null.");
        References.Hold(buffer);
        var (index, generation) = Buffers.Add(buffer);
        return new BufferHandle(index, generation);
    }

    public WgBuffer ResolveBuffer(BufferHandle h)
    {
        if (!Buffers.TryGet(h.Index, h.Generation, out var buffer))
            throw new StaleHandleException($"Buffer handle ({h.Index},{h.Generation}) is stale or invalid.");
        return buffer;
    }

    /// <summary>Synchronously invalidate the slot and transfer the native buffer to the caller.</summary>
    /// <remarks>The caller invokes native Destroy; WebGPU retains storage used by submitted work.
    /// After detachment, ResolveBuffer throws StaleHandleException for the old handle.</remarks>
    public bool DetachBuffer(BufferHandle h, out WgBuffer native) =>
        Buffers.Detach(h.Index, h.Generation, out native);

    // -------- Textures / samplers / bind groups --------

    public TextureHandle CreateTexture(in TextureDesc desc)
    {
        var td = new WgTextureDescriptor
        {
            Label = desc.Name ?? string.Empty,
            Size = new WgExtent3D(desc.Width, desc.Height, Math.Max(1, desc.DepthOrArrayLayers)),
            MipLevelCount = Math.Max(1, desc.MipLevelCount),
            SampleCount = Math.Max(1, desc.SampleCount),
            Dimension = FormatConversions.ToWgpu(desc.Dimension),
            Format = FormatConversions.ToWgpu(desc.Format),
            Usage = FormatConversions.ToWgpu(desc.Usage),
        };
        var texture = Device.CreateTexture(in td)
            ?? throw new InvalidOperationException("Texture creation returned null.");
        References.Hold(texture);
        var view = texture.CreateView()
            ?? throw new InvalidOperationException("Texture view creation returned null.");
        References.Hold(view);
        var (index, generation) = Textures.Add(new TextureEntry(texture, view));
        return new TextureHandle(index, generation);
    }

    public TextureEntry ResolveTexture(TextureHandle h)
    {
        if (!Textures.TryGet(h.Index, h.Generation, out var entry))
            throw new StaleHandleException($"Texture handle ({h.Index},{h.Generation}) is stale or invalid.");
        return entry;
    }

    public TextureViewHandle CreateTextureView(in TextureViewDesc desc)
    {
        var texture = ResolveTexture(desc.Texture).Texture;
        var vd = new WgTextureViewDescriptor
        {
            Label = desc.Name ?? string.Empty,
            Dimension = FormatConversions.ToWgpu(desc.Dimension),
            BaseArrayLayer = desc.BaseArrayLayer,
            ArrayLayerCount = Math.Max(1, desc.ArrayLayerCount),
            BaseMipLevel = desc.BaseMipLevel,
            MipLevelCount = Math.Max(1, desc.MipLevelCount),
        };
        var view = texture.CreateView(in vd)
            ?? throw new InvalidOperationException("Explicit texture view creation returned null.");
        References.Hold(view);
        var (index, generation) = TextureViews.Add(view);
        return new TextureViewHandle(index, generation);
    }

    public WgTextureView ResolveTextureView(TextureViewHandle h)
    {
        if (!TextureViews.TryGet(h.Index, h.Generation, out var view))
            throw new StaleHandleException($"Texture view handle ({h.Index},{h.Generation}) is stale or invalid.");
        return view;
    }

    public bool DetachTextureView(TextureViewHandle h, out WgTextureView native) =>
        TextureViews.Detach(h.Index, h.Generation, out native);

    public bool DetachTexture(TextureHandle h, out TextureEntry native) =>
        Textures.Detach(h.Index, h.Generation, out native);

    public SamplerHandle CreateSampler(in SamplerDesc desc)
    {
        var sd = new WgSamplerDescriptor
        {
            Label = desc.Name ?? string.Empty,
            AddressModeU = FormatConversions.ToWgpu(desc.AddressU),
            AddressModeV = FormatConversions.ToWgpu(desc.AddressV),
            AddressModeW = FormatConversions.ToWgpu(desc.AddressW),
            MagFilter = FormatConversions.ToWgpu(desc.MagFilter),
            MinFilter = FormatConversions.ToWgpu(desc.MinFilter),
            MipmapFilter = FormatConversions.ToWgpuMipmap(desc.MipmapFilter),
            MaxAnisotropy = Math.Max((ushort)1, desc.MaxAnisotropy),
            // A non-Undefined compare turns this into a comparison sampler (sampler_comparison),
            // consumed by shadow-map textureSampleCompareLevel.
            Compare = desc.Compare is { } compare ? FormatConversions.ToWgpu(compare) : WgCompareFunction.Undefined,
        };
        var sampler = Device.CreateSampler(ref sd)
            ?? throw new InvalidOperationException("Sampler creation returned null.");
        References.Hold(sampler);
        var (index, generation) = Samplers.Add(sampler);
        return new SamplerHandle(index, generation);
    }

    public WgSampler ResolveSampler(SamplerHandle h)
    {
        if (!Samplers.TryGet(h.Index, h.Generation, out var sampler))
            throw new StaleHandleException($"Sampler handle ({h.Index},{h.Generation}) is stale or invalid.");
        return sampler;
    }

    public bool DetachSampler(SamplerHandle h, out WgSampler native) =>
        Samplers.Detach(h.Index, h.Generation, out native);

    public BindGroupHandle CreateBindGroup(in BindGroupDesc desc)
    {
        var src = desc.Entries.Span;
        var entries = new WgBindGroupEntry[src.Length];
        for (var i = 0; i < src.Length; i++)
        {
            ref readonly var e = ref src[i];
            entries[i] = e.Kind switch
            {
                BindGroupEntryKind.Buffer => new WgBindGroupEntry
                {
                    Binding = e.Binding,
                    Buffer = ResolveBuffer(e.Buffer),
                    Offset = e.Offset,
                    Size = e.Size,
                },
                BindGroupEntryKind.Texture => new WgBindGroupEntry
                {
                    Binding = e.Binding,
                    TextureView = ResolveTexture(e.Texture).View,
                },
                BindGroupEntryKind.Sampler => new WgBindGroupEntry
                {
                    Binding = e.Binding,
                    Sampler = ResolveSampler(e.Sampler),
                },
                BindGroupEntryKind.TextureView => new WgBindGroupEntry
                {
                    Binding = e.Binding,
                    TextureView = ResolveTextureView(e.View),
                },
                _ => throw new NotSupportedException($"Bind group entry kind '{e.Kind}' is not supported."),
            };
        }

        var layout = AcquireBindGroupLayout(desc.Layout);
        try
        {
            var bd = new WgBindGroupDescriptor
            {
                Label = desc.Name ?? string.Empty,
                Layout = layout.Value,
                Entries = entries,
            };
            var bindGroup = Device.CreateBindGroup(bd)
                ?? throw new InvalidOperationException("BindGroup creation returned null.");
            References.Hold(bindGroup);
            var (index, generation) = BindGroups.Add(bindGroup);
            var handle = new BindGroupHandle(index, generation);
            _bindGroupLayouts.Add(handle, layout);
            return handle;
        }
        catch
        {
            layout.Dispose();
            throw;
        }
    }

    public WgBindGroup ResolveBindGroup(BindGroupHandle h)
    {
        if (!BindGroups.TryGet(h.Index, h.Generation, out var group))
            throw new StaleHandleException($"BindGroup handle ({h.Index},{h.Generation}) is stale or invalid.");
        return group;
    }

    public bool DetachBindGroup(BindGroupHandle h, out WgBindGroup native)
    {
        if (!BindGroups.Detach(h.Index, h.Generation, out native)) return false;
        if (_bindGroupLayouts.Remove(h, out var layout)) layout.Dispose();
        return true;
    }

    /// <summary>Content-keyed native bind-group-layout lookup. Pipelines and bind groups built
    /// from structurally identical <see cref="BindGroupLayoutDesc"/>s share one native layout —
    /// Dawn's compatibility rule made trivially true by construction.</summary>
    private RefCountedCache<string, WgBindGroupLayout>.Lease AcquireBindGroupLayout(BindGroupLayoutDesc desc) =>
        _bindGroupLayoutCache.Acquire(BindGroupLayoutKey(desc), () => BuildBindGroupLayout(desc));

    private WgBindGroupLayout BuildBindGroupLayout(BindGroupLayoutDesc desc)
    {
        var entries = new WgBindGroupLayoutEntry[desc.Entries.Length];
        for (var i = 0; i < desc.Entries.Length; i++)
        {
            var e = desc.Entries[i];
            if (e.Count != 1)
                throw new NotSupportedException($"Binding {e.Binding} is an array of {e.Count} resources; WebGPU binds one resource per entry.");
            var entry = new WgBindGroupLayoutEntry
            {
                Binding = e.Binding,
                Visibility = ToWgpuVisibility(e.Visibility),
            };
            switch (e.Type)
            {
                case BindingResourceType.UniformBuffer:
                    entry.Buffer = new WgBufferBindingLayout
                    {
                        Type = WgBufferBindingType.Uniform,
                        HasDynamicOffset = e.HasDynamicOffset,
                        MinBindingSize = e.MinBufferSize,
                    };
                    break;
                case BindingResourceType.StorageBuffer:
                    entry.Buffer = new WgBufferBindingLayout
                    {
                        Type = WgBufferBindingType.Storage,
                        HasDynamicOffset = e.HasDynamicOffset,
                        MinBindingSize = e.MinBufferSize,
                    };
                    break;
                case BindingResourceType.ReadonlyStorageBuffer:
                    entry.Buffer = new WgBufferBindingLayout
                    {
                        Type = WgBufferBindingType.ReadOnlyStorage,
                        HasDynamicOffset = e.HasDynamicOffset,
                        MinBindingSize = e.MinBufferSize,
                    };
                    break;
                case BindingResourceType.SampledTexture:
                case BindingResourceType.SampledTextureArray:
                    entry.Texture = new WgTextureBindingLayout
                    {
                        SampleType = WgTextureSampleType.Float,
                        ViewDimension = e.Type == BindingResourceType.SampledTextureArray ? WgTextureViewDimension.D2Array : WgTextureViewDimension.D2,
                        Multisampled = false,
                    };
                    break;
                case BindingResourceType.SampledTexture3D:
                    entry.Texture = new WgTextureBindingLayout
                    {
                        SampleType = WgTextureSampleType.Float,
                        ViewDimension = WgTextureViewDimension.D3,
                        Multisampled = false,
                    };
                    break;
                case BindingResourceType.UnfilterableFloatTexture:
                    entry.Texture = new WgTextureBindingLayout
                    {
                        SampleType = WgTextureSampleType.UnfilterableFloat,
                        ViewDimension = WgTextureViewDimension.D2,
                        Multisampled = false,
                    };
                    break;
                case BindingResourceType.DepthTexture:
                    // A depth texture read as texture_depth_2d (shadow maps). SampleType must be
                    // Depth to pair with a comparison sampler.
                    entry.Texture = new WgTextureBindingLayout
                    {
                        SampleType = WgTextureSampleType.Depth,
                        ViewDimension = WgTextureViewDimension.D2,
                        Multisampled = false,
                    };
                    break;
                case BindingResourceType.DepthTextureArray:
                    // A depth texture array read as texture_depth_2d_array (per-light shadow-map
                    // array). Depth sample type + D2Array view; paired with a comparison sampler.
                    entry.Texture = new WgTextureBindingLayout
                    {
                        SampleType = WgTextureSampleType.Depth,
                        ViewDimension = WgTextureViewDimension.D2Array,
                        Multisampled = false,
                    };
                    break;
                case BindingResourceType.StorageTexture:
                case BindingResourceType.StorageTexture3D:
                    // WebGPU requires format + access in the LAYOUT for storage textures; the
                    // loader guarantees a concrete format (it throws when [format] is missing).
                    if (e.StorageFormat == TextureFormat.Undefined)
                        throw new InvalidOperationException(
                            $"StorageTexture binding {e.Binding} has no StorageFormat — the layout cannot be built.");
                    entry.StorageTexture = new WgStorageTextureBindingLayout
                    {
                        Access = ToWgpuAccess(e.Access),
                        Format = FormatConversions.ToWgpu(e.StorageFormat),
                        ViewDimension = e.Type == BindingResourceType.StorageTexture3D
                            ? WgTextureViewDimension.D3 : WgTextureViewDimension.D2,
                    };
                    break;
                case BindingResourceType.Sampler:
                    entry.Sampler = new WgSamplerBindingLayout { Type = WgSamplerBindingType.Filtering };
                    break;
                case BindingResourceType.ComparisonSampler:
                    entry.Sampler = new WgSamplerBindingLayout { Type = WgSamplerBindingType.Comparison };
                    break;
                default:
                    throw new NotSupportedException($"Binding resource type '{e.Type}' is not supported yet.");
            }
            entries[i] = entry;
        }

        var native = Device.CreateBindGroupLayout(new WgBindGroupLayoutDescriptor { Entries = entries })
            ?? throw new InvalidOperationException("BindGroupLayout creation returned null.");
        References.Hold(native);
        return native;
    }

    private static WgShaderStage ToWgpuVisibility(ShaderStage stage)
    {
        var w = WgShaderStage.None;
        if ((stage & ShaderStage.Vertex) != 0) w |= WgShaderStage.Vertex;
        if ((stage & ShaderStage.Fragment) != 0) w |= WgShaderStage.Fragment;
        if ((stage & ShaderStage.Compute) != 0) w |= WgShaderStage.Compute;
        return w;
    }

    // Canonical key over the ordered layout entries; each native layout lookup allocates this key.
    private static string BindGroupLayoutKey(BindGroupLayoutDesc desc)
    {
        var sb = new System.Text.StringBuilder(desc.Entries.Length * 16);
        foreach (var e in desc.Entries)
        {
            sb.Append(e.Binding).Append(':')
              .Append((int)e.Visibility).Append(':')
              .Append((int)e.Type).Append(':')
              .Append(e.MinBufferSize).Append(':')
              .Append(e.HasDynamicOffset ? '1' : '0').Append(':')
              .Append((int)e.StorageFormat).Append(':')
              .Append((int)e.Access).Append(':')
              .Append(e.Count).Append('|');
        }
        return sb.ToString();
    }

    /// <summary>Build a native pipeline layout from the desc's groups. WebGPU requires dense
    /// group indices, so gaps are filled with empty bind-group layouts.</summary>
    private NativeResource<WgPipelineLayout> BuildPipelineLayout(PipelineLayoutDesc layout)
    {
        if (layout.PushConstants.Length > 0)
            throw new NotSupportedException("Push constants are not supported by the WebGPU backend.");

        uint maxGroup = 0;
        foreach (var g in layout.Groups) maxGroup = Math.Max(maxGroup, g.GroupIndex);

        var layouts = new WgBindGroupLayout[maxGroup + 1];
        var dependencies = new List<IDisposable>(layouts.Length);
        try
        {
            for (var i = 0; i < layouts.Length; i++)
            {
                BindGroupLayoutDesc? match = null;
                foreach (var g in layout.Groups)
                {
                    if (g.GroupIndex == i) { match = g; break; }
                }
                var lease = AcquireBindGroupLayout(match ?? new BindGroupLayoutDesc((uint)i, []));
                dependencies.Add(lease);
                layouts[i] = lease.Value;
            }
            var native = Device.CreatePipelineLayout(new WgPipelineLayoutDescriptor { BindGroupLayouts = layouts })
                ?? throw new InvalidOperationException("PipelineLayout creation returned null.");
            References.Hold(native);
            return new NativeResource<WgPipelineLayout>(native, dependencies);
        }
        catch
        {
            foreach (var dependency in dependencies) dependency.Dispose();
            throw;
        }
    }

    /// <summary>A native WebGPU pipeline for <paramref name="desc"/>, built now, or queued for <see cref="Builder"/>,
    /// without allocating a slot-table entry. Used by <c>WebGpuRenderer.CreatePipeline</c> in conjunction with
    /// the cache + <see cref="RegisterPipeline"/>: the cache compares full structural keys,
    /// and every CreatePipeline call mints its own public handle pointing at the
    /// shared native pipeline.</summary>
    public NativeResource<DeferredRenderPipeline> BuildNativePipeline(in PipelineDesc desc)
    {
        var dependencies = new List<IDisposable>();
        try
        {
            RetainShader(desc.VertexShader, dependencies);
            if (desc.FragmentShader.IsValid) RetainShader(desc.FragmentShader, dependencies);
            NativeResource<WgPipelineLayout>? layout = null;
            if (desc.Layout is { } explicitLayout && (explicitLayout.Groups.Length > 0 || explicitLayout.PushConstants.Length > 0))
            {
                layout = BuildPipelineLayout(explicitLayout);
                dependencies.Add(layout);
            }
            return new NativeResource<DeferredRenderPipeline>(BuildNativePipelineCore(desc, layout?.Native), dependencies);
        }
        catch
        {
            foreach (var dependency in dependencies) dependency.Dispose();
            throw;
        }
    }

    private void RetainShader(ShaderHandle handle, List<IDisposable> dependencies)
    {
        ResolveShader(handle);
        if (_shaderModuleLeases.TryGetValue(handle, out var lease)) dependencies.Add(lease.Retain());
    }

    private DeferredRenderPipeline BuildNativePipelineCore(in PipelineDesc desc, WgPipelineLayout? pipelineLayout)
    {
        var vertex = ResolveShader(desc.VertexShader);
        // Depth-only pipelines (e.g. the shadow caster) carry no fragment shader → no color target.
        var hasFragment = desc.FragmentShader.IsValid;
        var fragment = hasFragment ? ResolveShader(desc.FragmentShader) : default;

        var vertexLayouts = new WgVertexBufferLayout[desc.VertexLayouts.Length];
        var attributePool = new WgVertexAttribute[desc.VertexLayouts.Span.SumAttributes()];
        var attrCursor = 0;

        var src = desc.VertexLayouts.Span;
        for (var i = 0; i < src.Length; i++)
        {
            var layout = src[i];
            var attrCount = layout.Attributes.Length;
            var attrStart = attrCursor;
            for (var a = 0; a < attrCount; a++)
            {
                var attr = layout.Attributes[a];
                attributePool[attrCursor++] = new WgVertexAttribute
                {
                    Format = FormatConversions.ToWgpu(attr.Format),
                    Offset = attr.Offset,
                    ShaderLocation = attr.ShaderLocation,
                };
            }
            vertexLayouts[i] = new WgVertexBufferLayout
            {
                ArrayStride = layout.Stride,
                StepMode = FormatConversions.ToWgpu(layout.StepMode),
                Attributes = new WebGpuSharp.WebGpuManagedSpan<WgVertexAttribute>(attributePool, attrStart, attrCount),
            };
        }

        // Standard alpha compositing for AlphaBlend, additive accumulation for Additive, null
        // (opaque) otherwise; every color target takes the same.
        WgBlendState? blend = desc.Blend switch
        {
            BlendMode.AlphaBlend => new WgBlendState
            {
                Color = new WgBlendComponent
                {
                    Operation = WgBlendOperation.Add,
                    SrcFactor = WgBlendFactor.SrcAlpha,
                    DstFactor = WgBlendFactor.OneMinusSrcAlpha,
                },
                Alpha = new WgBlendComponent
                {
                    Operation = WgBlendOperation.Add,
                    SrcFactor = WgBlendFactor.One,
                    DstFactor = WgBlendFactor.OneMinusSrcAlpha,
                },
            },
            BlendMode.Additive => new WgBlendState
            {
                Color = new WgBlendComponent
                {
                    Operation = WgBlendOperation.Add,
                    SrcFactor = WgBlendFactor.One,
                    DstFactor = WgBlendFactor.One,
                },
                Alpha = new WgBlendComponent
                {
                    Operation = WgBlendOperation.Add,
                    SrcFactor = WgBlendFactor.One,
                    DstFactor = WgBlendFactor.One,
                },
            },
            _ => null,
        };
        var additional = desc.AdditionalColorFormats.Span;
        var colorTargets = new WgColorTargetState[1 + additional.Length];
        for (var i = 0; i < colorTargets.Length; i++)
        {
            colorTargets[i] = new WgColorTargetState
            {
                Format = FormatConversions.ToWgpu(i == 0 ? desc.ColorFormat : additional[i - 1]),
                Blend = blend,
                WriteMask = WebGpuSharp.ColorWriteMask.All,
            };
        }

        var recipe = new RenderPipelineRecipe(
            Device,
            desc.Name ?? string.Empty,
            pipelineLayout,
            new WgVertexState
            {
                Module = vertex,
                EntryPoint = string.IsNullOrEmpty(desc.VertexEntryPoint) ? "vs_main" : desc.VertexEntryPoint,
                Buffers = new WebGpuSharp.WebGpuManagedSpan<WgVertexBufferLayout>(vertexLayouts),
            },
            new WgPrimitiveState
            {
                Topology = FormatConversions.ToWgpu(desc.Topology),
                StripIndexFormat = desc.Topology == PrimitiveTopology.LineStrip || desc.Topology == PrimitiveTopology.TriangleStrip
                    ? FormatConversions.ToWgpu(desc.StripIndexFormat)
                    : WebGpuSharp.IndexFormat.Undefined,
                FrontFace = FormatConversions.ToWgpu(desc.FrontFace),
                CullMode = FormatConversions.ToWgpu(desc.Cull),
            },
            desc.DepthStencilFormat is { } depthFormat
                ? new WgDepthStencilState
                {
                    Format = FormatConversions.ToWgpu(depthFormat),
                    DepthWriteEnabled = desc.DepthWriteEnabled ? WgOptionalBool.True : WgOptionalBool.False,
                    DepthCompare = FormatConversions.ToWgpu(desc.DepthCompare),
                }
                : null,
            new WgMultisampleState { Count = 1, Mask = uint.MaxValue },
            // Without a fragment stage the pipeline is depth-only, which WebGPU allows with a depth-stencil state.
            hasFragment
                ? new WgFragmentState
                {
                    Module = fragment!,
                    EntryPoint = string.IsNullOrEmpty(desc.FragmentEntryPoint) ? "fs_main" : desc.FragmentEntryPoint,
                    // A depth-only fragment stage (an alpha-tested caster) discards and writes no color.
                    Targets = new WebGpuSharp.WebGpuManagedSpan<WgColorTargetState>(desc.WritesColor ? colorTargets : []),
                }
                : null);
        return Defer(new DeferredRenderPipeline(recipe, References));
    }

    /// <summary>Maps a storage-texture access mode to the backend enum.</summary>
    private static WgStorageTextureAccess ToWgpuAccess(StorageTextureAccess access) => access switch
    {
        StorageTextureAccess.WriteOnly => WgStorageTextureAccess.WriteOnly,
        StorageTextureAccess.ReadOnly => WgStorageTextureAccess.ReadOnly,
        StorageTextureAccess.ReadWrite => WgStorageTextureAccess.ReadWrite,
        _ => throw new NotSupportedException($"Storage texture access '{access}' has no WebGPU mapping."),
    };

    /// <summary>A native compute pipeline, built now or queued for <see cref="Builder"/>. Layout follows the render
    /// path's rule: explicit when the program reflects groups, otherwise Dawn's implicit/auto layout.</summary>
    public NativeResource<DeferredComputePipeline> BuildNativeComputePipeline(ShaderHandle shader, string entryPoint, PipelineLayoutDesc? layout)
    {
        var dependencies = new List<IDisposable>();
        try
        {
            RetainShader(shader, dependencies);
            NativeResource<WgPipelineLayout>? pipelineLayout = null;
            if (layout is not null && (layout.Groups.Length > 0 || layout.PushConstants.Length > 0))
            {
                pipelineLayout = BuildPipelineLayout(layout);
                dependencies.Add(pipelineLayout);
            }
            var recipe = new ComputePipelineRecipe(Device, string.Empty, pipelineLayout?.Native, ResolveShader(shader), entryPoint);
            return new NativeResource<DeferredComputePipeline>(Defer(new DeferredComputePipeline(recipe, References)), dependencies);
        }
        catch
        {
            foreach (var dependency in dependencies) dependency.Dispose();
            throw;
        }
    }

    public ComputePipelineHandle RegisterComputePipeline(NativeResource<DeferredComputePipeline> resource)
    {
        var (index, generation) = ComputePipelines.Add(resource.Native);
        var handle = new ComputePipelineHandle(index, generation);
        _computePipelineResources.Add(handle, resource);
        return handle;
    }

    /// <summary>The native compute pipeline, waiting for it or building it when it is not built yet.</summary>
    public WgComputePipeline ResolveComputePipeline(ComputePipelineHandle h)
    {
        if (!ComputePipelines.TryGet(h.Index, h.Generation, out var pipeline))
            throw new StaleHandleException($"Compute pipeline handle ({h.Index},{h.Generation}) is stale or invalid.");
        return pipeline.Native ?? Resolve(pipeline);
    }

    /// <summary>Invalidate the slot. Compute pipelines have no content cache, so detaching drops
    /// the only managed reference — safe: WebGPU pipelines have no explicit destroy, and Dawn
    /// refcounts in-flight GPU use.</summary>
    public bool DetachComputePipeline(ComputePipelineHandle h)
    {
        if (!ComputePipelines.Remove(h.Index, h.Generation)) return false;
        if (_computePipelineResources.Remove(h, out var resource)) resource.Dispose();
        return true;
    }

    public PipelineHandle RegisterPipeline(DeferredRenderPipeline pipeline)
    {
        var (index, generation) = Pipelines.Add(pipeline);
        return new PipelineHandle(index, generation);
    }

    /// <summary>The native render pipeline, waiting for it or building it when it is not built yet.</summary>
    public WgRenderPipeline ResolvePipeline(PipelineHandle h)
    {
        if (!Pipelines.TryGet(h.Index, h.Generation, out var pipeline))
            throw new StaleHandleException($"Pipeline handle ({h.Index},{h.Generation}) is stale or invalid.");
        return pipeline.Native ?? Resolve(pipeline);
    }

    /// <summary>A stream about to be executed binds the pipeline: <see cref="Builder"/> builds it before those no stream
    /// has bound.</summary>
    /// <returns>Whether the builder had it queued and no stream had bound it before.</returns>
    public bool Need(PipelineHandle h) =>
        Builder is { } builder && Pipelines.TryGet(h.Index, h.Generation, out var pipeline) && builder.Need(pipeline);

    /// <inheritdoc cref="Need(PipelineHandle)"/>
    public bool Need(ComputePipelineHandle h) =>
        Builder is { } builder && ComputePipelines.TryGet(h.Index, h.Generation, out var pipeline) && builder.Need(pipeline);

    /// <summary>From now on pipelines are built through Dawn's asynchronous creation once a stream binds them
    /// (<see cref="PipelineBuilder"/>), and <paramref name="report"/> hears of each one built.</summary>
    public void BuildInParallel(Action<DeferredPipeline, PipelineCacheOutcome> report) =>
        Builder ??= new PipelineBuilder(Instance, () => CacheLookups, report);

    private T Defer<T>(T pipeline) where T : DeferredPipeline
    {
        if (Builder is { } builder) builder.Add(pipeline);
        else pipeline.Build();
        return pipeline;
    }

    private TNative Resolve<TNative>(DeferredPipeline<TNative> pipeline) where TNative : class
    {
        // Without a builder every pipeline is built when it is created; one that is not was destroyed meanwhile.
        var builder = Builder ?? throw new InvalidOperationException("The pipeline was destroyed before it was built.");
        builder.Resolve(pipeline);
        return pipeline.Native!;
    }

    /// <summary>Invalidates a pipeline slot; the renderer also releases its corresponding cache lease.</summary>
    public bool DetachPipeline(PipelineHandle h) => Pipelines.Remove(h.Index, h.Generation);

    /// <summary>Slang-output shader creation. Dedupes the native <see cref="WgShaderModule"/> by
    /// <c>(WGSL source, entry point, stage)</c> BELOW the public handle layer — the GPU compile
    /// is shared while references remain, but every call mints a fresh <see cref="ShaderHandle"/>.
    /// Matches the <see cref="PipelineCache"/> pattern: structural content dedupe under the hood,
    /// distinct public-handle identity above so two callers can independently destroy their
    /// handles without invalidating each other's still-live references to the shared native.</summary>
    public ShaderHandle CreateShaderModule(in ShaderModuleDesc moduleDesc)
    {
        var key = new ShaderModuleCacheKey(moduleDesc.Wgsl, moduleDesc.EntryPoint, moduleDesc.Stage);
        var lease = _shaderModuleCache.Acquire(key, () =>
        {
            var wgslDesc = new WgShaderModuleWGSLDescriptor { Code = key.Wgsl };
            var module = Device.CreateShaderModuleWGSL(key.EntryPoint, in wgslDesc)
                ?? throw new InvalidOperationException("ShaderModule creation returned null.");
            References.Hold(module);
            return module;
        });
        try
        {
            var (index, generation) = Shaders.Add(lease.Value);
            var handle = new ShaderHandle(index, generation);
            _shaderModuleLeases.Add(handle, lease);
            return handle;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var resource in _computePipelineResources.Values) resource.Dispose();
        Builder?.Shutdown();
        foreach (var layout in _bindGroupLayouts.Values) layout.Dispose();
        foreach (var shader in _shaderModuleLeases.Values) shader.Dispose();
        _computePipelineResources.Clear();
        _bindGroupLayouts.Clear();
        _shaderModuleLeases.Clear();
        Pipelines.Clear();
        ComputePipelines.Clear();
        BindGroups.Clear();
        Samplers.Clear();
        TextureViews.Clear();
        Textures.Clear();
        Buffers.Clear();
        Shaders.Clear();
        _shaderModuleCache.Clear();
        _bindGroupLayoutCache.Clear();
        // Destroy device-owned GPU resources even when a host retains NativeDevice. The safe
        // wrapper still owns the native handle; releasing that borrowed handle would double-free it.
        WebGpuSharp.Marshalling.WebGPUMarshal.GetHandle(Device).Destroy();
        GC.KeepAlive(Device);
        References.Release();
        if (_memoryPressure > 0) GC.RemoveMemoryPressure(_memoryPressure);
        DawnDevice.Release(_callbackSink);
    }

    // These arrive from Dawn on a foreign thread. Their callers decode the UTF-8 message only
    // after an explicit IsEnabled check, because the decode — not the formatting — is what costs
    // something here, and [LoggerMessage] can only guard the latter.

    [LoggerMessage(EventId = 61, Level = LogLevel.Error, Message = "{ErrorType}: {Text}")]
    internal static partial void LogUncapturedError(ILogger logger, WebGpuSharp.ErrorType errorType, string text);

    /// <remarks>Critical, not Error: an uncaptured error is one bad call, a lost device is the end
    /// of rendering on this device.</remarks>
    [LoggerMessage(EventId = 62, Level = LogLevel.Critical, Message = "device lost ({Reason}): {Text}")]
    internal static partial void LogDeviceLost(ILogger logger, WebGpuSharp.DeviceLostReason reason, string text);

    /// <remarks>Logged once a device: Dawn compiles what the cache could not give it.</remarks>
    [LoggerMessage(EventId = 63, Level = LogLevel.Warning, Message = "the pipeline cache failed; Dawn compiles without it")]
    internal static partial void LogPipelineCacheFailed(ILogger logger, Exception error);
}

/// <summary>Stores a native texture and its default full view.</summary>
internal sealed record TextureEntry(WgTexture Texture, WgTextureView View);

internal static class VertexLayoutExtensions
{
    public static int SumAttributes(this ReadOnlySpan<VertexBufferLayoutDesc> layouts)
    {
        var n = 0;
        for (var i = 0; i < layouts.Length; i++) n += layouts[i].Attributes.Length;
        return n;
    }
}
