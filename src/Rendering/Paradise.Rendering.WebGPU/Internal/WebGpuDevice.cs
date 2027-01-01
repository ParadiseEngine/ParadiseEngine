using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Paradise.Rendering.Internal;

using System;
using System.Text;
using WgInstance = Paradise.WebGPU.Instance;
using WgAdapter = Paradise.WebGPU.Adapter;
using WgDevice = Paradise.WebGPU.Device;
using WgQueue = Paradise.WebGPU.Queue;
using WgSurface = Paradise.WebGPU.Surface;
using WgShaderModule = Paradise.WebGPU.ShaderModule;
using WgShaderModuleDescriptor = Paradise.WebGPU.ShaderModuleDescriptor;
using WgShaderSourceWGSL = Paradise.WebGPU.ShaderSourceWGSL;
using WgBuffer = Paradise.WebGPU.Buffer;
using WgBufferDescriptor = Paradise.WebGPU.BufferDescriptor;
using WgRenderPipeline = Paradise.WebGPU.RenderPipeline;
using WgVertexBufferLayout = Paradise.WebGPU.VertexBufferLayout;
using WgVertexAttribute = Paradise.WebGPU.VertexAttribute;
using WgColorTargetState = Paradise.WebGPU.ColorTargetState;
using WgPrimitiveState = Paradise.WebGPU.PrimitiveState;
using WgTexture = Paradise.WebGPU.Texture;
using WgTextureView = Paradise.WebGPU.TextureView;
using WgTextureViewDescriptor = Paradise.WebGPU.TextureViewDescriptor;
using WgTextureDescriptor = Paradise.WebGPU.TextureDescriptor;
using WgExtent3D = Paradise.WebGPU.Extent3D;
using WgSampler = Paradise.WebGPU.Sampler;
using WgSamplerDescriptor = Paradise.WebGPU.SamplerDescriptor;
using WgCompareFunction = Paradise.WebGPU.CompareFunction;
using WgBindGroup = Paradise.WebGPU.BindGroup;
using WgBindGroupDescriptor = Paradise.WebGPU.BindGroupDescriptor;
using WgBindGroupEntry = Paradise.WebGPU.BindGroupEntry;
using WgBindGroupLayout = Paradise.WebGPU.BindGroupLayout;
using WgBindGroupLayoutDescriptor = Paradise.WebGPU.BindGroupLayoutDescriptor;
using WgBindGroupLayoutEntry = Paradise.WebGPU.BindGroupLayoutEntry;
using WgBufferBindingLayout = Paradise.WebGPU.BufferBindingLayout;
using WgBufferBindingType = Paradise.WebGPU.BufferBindingType;
using WgTextureBindingLayout = Paradise.WebGPU.TextureBindingLayout;
using WgTextureSampleType = Paradise.WebGPU.TextureSampleType;
using WgTextureViewDimension = Paradise.WebGPU.TextureViewDimension;
using WgSamplerBindingLayout = Paradise.WebGPU.SamplerBindingLayout;
using WgSamplerBindingType = Paradise.WebGPU.SamplerBindingType;
using WgPipelineLayout = Paradise.WebGPU.PipelineLayout;
using WgPipelineLayoutDescriptor = Paradise.WebGPU.PipelineLayoutDescriptor;
using WgComputePipeline = Paradise.WebGPU.ComputePipeline;
using WgStorageTextureBindingLayout = Paradise.WebGPU.StorageTextureBindingLayout;
using WgStorageTextureAccess = Paradise.WebGPU.StorageTextureAccess;
using WgDepthStencilState = Paradise.WebGPU.DepthStencilState;
using WgOptionalBool = Paradise.WebGPU.OptionalBool;
using WgBlendState = Paradise.WebGPU.BlendState;
using WgBlendComponent = Paradise.WebGPU.BlendComponent;
using WgBlendOperation = Paradise.WebGPU.BlendOperation;
using WgBlendFactor = Paradise.WebGPU.BlendFactor;
using WgFeatureName = Paradise.WebGPU.FeatureName;
using WgShaderStage = Paradise.WebGPU.ShaderStage;

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>Owns the long-lived WebGPU instance/adapter/device/queue chain plus the slot tables
/// that map <see cref="Paradise.Rendering"/> handles to native objects. Constructed
/// once per <see cref="WebGpuRenderer"/>. Adapter selection takes an optional compatible
/// <see cref="WgSurface"/> — pass none to drive the headless adapter path (no swapchain).</summary>
/// <remarks>The binding's handles are plain values that nothing releases by itself, so every native reference has one
/// owner: a slot, a cache entry, a <see cref="NativeResource{T}"/> or this device. A detached object is its caller's to
/// release. Dawn keeps what recorded and submitted work still uses, so releasing needs no wait for the GPU, but it can
/// run a destructor that uses the device, which is not thread-safe: release on the thread that owns the device.</remarks>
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

    /// <summary>True on Direct3D 12, where Dawn records consecutive indirect draws with adjacent records as one
    /// <c>ExecuteIndirect</c> (<c>IndirectDrawBatcher</c> in its <c>CommandBufferD3D12.cpp</c>).</summary>
    public bool MergesIndirectDraws { get; private set; }

    /// <summary>The adapter Dawn chose, as it describes it; read once, when the device is created.</summary>
    public GpuAdapterInfo AdapterInfo { get; private set; } = s_unknownAdapter;

    private static readonly GpuAdapterInfo s_unknownAdapter = new("Dawn", "", "", GpuAdapterType.Unknown);

    /// <summary>The adapter behind <paramref name="device"/>; of unknown type and no name where Dawn does not answer,
    /// which <see cref="GpuAdapterInfo.IsIdentified"/> tells from an adapter Dawn described.</summary>
    internal static GpuAdapterInfo Describe(WgDevice device) =>
        device.GetAdapterInfo(out Paradise.WebGPU.AdapterInfo info) == Paradise.WebGPU.Status.Success
            ? Describe(info.BackendType, info.AdapterType, info.Device, info.Description)
            : s_unknownAdapter;

    /// <summary>What Dawn says of an adapter, in the backend's own terms.</summary>
    internal static GpuAdapterInfo Describe(Paradise.WebGPU.BackendType backend, Paradise.WebGPU.AdapterType type, string? device, string? description) =>
        new($"Dawn on {backend}", device ?? "", description ?? "", type switch
        {
            Paradise.WebGPU.AdapterType.DiscreteGPU => GpuAdapterType.Discrete,
            Paradise.WebGPU.AdapterType.IntegratedGPU => GpuAdapterType.Integrated,
            Paradise.WebGPU.AdapterType.CPU => GpuAdapterType.Cpu,
            _ => GpuAdapterType.Unknown,
        });

    /// <summary>The sampled textures a shader stage the device was created with: what the adapter offers, or what the host held it to.</summary>
    public uint MaxSampledTexturesPerShaderStage { get; private set; }

    /// <summary>Device-required alignment for dynamic uniform-buffer offsets. Draw-UBO rings
    /// must stride by a multiple of this (WebGPU guarantees ≤ 256; we clamp up to 256 so ring
    /// layouts stay stable across adapters).</summary>
    public uint UniformBufferOffsetAlignment { get; private set; } = 256;

    private readonly RefCountedCache<string, WgBindGroupLayout> _bindGroupLayoutCache = new(static layout => layout.Dispose());
    private readonly Dictionary<BindGroupHandle, RefCountedCache<string, WgBindGroupLayout>.Lease> _bindGroupLayouts = [];
    private readonly RefCountedCache<ShaderModuleCacheKey, WgShaderModule> _shaderModuleCache = new(static module => module.Dispose());
    private readonly Dictionary<ShaderHandle, RefCountedCache<ShaderModuleCacheKey, WgShaderModule>.Lease> _shaderModuleLeases = [];
    private readonly Dictionary<ComputePipelineHandle, NativeResource<DeferredComputePipeline>> _computePipelineResources = [];

    private readonly record struct ShaderModuleCacheKey(string Wgsl, string EntryPoint, ShaderStage Stage);

    internal int ShaderCacheCount => _shaderModuleCache.Count;
    internal int BindGroupLayoutCacheCount => _bindGroupLayoutCache.Count;

    private bool _disposed;

    // Where Dawn's callbacks for this device find its logger and pipeline cache (DawnDevice).
    private readonly nint _callbackSink;
    private DawnDevice.Sink? _sink;

    /// <summary>The pipeline cache's lookups so far: those it answered and those it could not.</summary>
    public (long Hits, long Misses) CacheLookups =>
        _sink is { } sink ? (Interlocked.Read(ref sink.CacheHits), Interlocked.Read(ref sink.CacheMisses)) : (0, 0);

    private WebGpuDevice(WgInstance instance, WgAdapter adapter, WgDevice device, WgQueue queue, nint callbackSink)
    {
        Instance = instance;
        Adapter = adapter;
        Device = device;
        Queue = queue;
        _callbackSink = callbackSink;
    }

    internal static Paradise.WebGPU.BackendType NativeBackend(WebGpuBackend backend) => backend switch
    {
        WebGpuBackend.Default => Paradise.WebGPU.BackendType.Undefined,
        WebGpuBackend.Vulkan => Paradise.WebGPU.BackendType.Vulkan,
        WebGpuBackend.Direct3D12 => Paradise.WebGPU.BackendType.D3D12,
        WebGpuBackend.Metal => Paradise.WebGPU.BackendType.Metal,
        _ => throw new ArgumentOutOfRangeException(nameof(backend), backend, "Unknown WebGPU backend."),
    };

    private const ulong AdapterTimeoutNs = 10_000_000_000UL; // 10s — generous for cold first-run on CI

    /// <summary>Requests an adapter and a device on <paramref name="instance"/>.</summary>
    /// <remarks>The device releases the instance when it is disposed; where this throws, the caller still owns it.</remarks>
    public static WebGpuDevice Create(WgInstance instance, WgSurface compatibleSurface, ILogger? logger = null,
        Paradise.WebGPU.BackendType backendType = Paradise.WebGPU.BackendType.Undefined, bool allowUnsafeApis = false,
        IWebGpuPipelineCache? pipelineCache = null, bool skipShaderOptimizations = false, uint? maxSampledTextures = null,
        bool? useDxc = null)
    {
        Direct3D12DeviceKeeper.Keep();
        var adapter = RequestAdapter(instance, compatibleSurface, backendType, allowUnsafeApis);
        try
        {
            return Create(instance, adapter, logger, allowUnsafeApis, pipelineCache, skipShaderOptimizations,
                maxSampledTextures, useDxc);
        }
        catch
        {
            adapter.Dispose();
            throw;
        }
    }

    private static WgAdapter RequestAdapter(WgInstance instance, WgSurface compatibleSurface, Paradise.WebGPU.BackendType backendType,
        bool allowUnsafeApis)
    {
        var requested = DawnAdapter.Request(instance, compatibleSurface, backendType, allowUnsafeApis, AdapterTimeoutNs);
        if (requested.TryGetValue(out var adapter)) return adapter;
        var unavailableMessage = backendType == Paradise.WebGPU.BackendType.Undefined
            ? "No WebGPU adapter available. On Linux without a GPU, install mesa-vulkan-drivers / libvulkan1 (lavapipe) for headless support."
            : $"No WebGPU adapter available for the requested {backendType} backend. No fallback was attempted.";
        throw new AdapterUnavailableException(unavailableMessage,
            new InvalidOperationException($"Dawn's adapter request ended with {requested.Status}: {requested.Message}"));
    }

    private static WebGpuDevice Create(WgInstance instance, WgAdapter adapter, ILogger? logger,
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
        var supportsMultiDraw = allowUnsafeApis && adapter.HasFeature(WgFeatureName.MultiDrawIndirect);

        var features = new System.Collections.Generic.List<WgFeatureName>(6);
        if (compression.HasFlag(TextureCompressionFormats.Bc)) features.Add(WgFeatureName.TextureCompressionBC);
        if (compression.HasFlag(TextureCompressionFormats.Etc2)) features.Add(WgFeatureName.TextureCompressionETC2);
        if (compression.HasFlag(TextureCompressionFormats.Astc)) features.Add(WgFeatureName.TextureCompressionASTC);
        if (supportsTimestamps) features.Add(WgFeatureName.TimestampQuery);
        if (supportsIndirectFirstInstance) features.Add(WgFeatureName.IndirectFirstInstance);
        if (supportsMultiDraw) features.Add(WgFeatureName.MultiDrawIndirect);

        // Dawn may invoke the device's callbacks on foreign threads; the logger's sinks must be
        // thread-safe. Each device logs to its own, so each host routes device diagnostics itself.
        var sink = new DawnDevice.Sink(logger ?? NullLogger.Instance, pipelineCache);
        var offeredTextures = adapter.GetLimits(out Paradise.WebGPU.Limits offered) == Paradise.WebGPU.Status.Success
            ? offered.MaxSampledTexturesPerShaderStage : 0;
        var (device, sinkId) = DawnDevice.Request(instance, adapter, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(features), sink,
            AdapterTimeoutNs,
            SampledTextureLimit(offeredTextures, maxSampledTextures), skipShaderOptimizations, useDxc);

        var result = new WebGpuDevice(instance, adapter, device, device.GetQueue(), sinkId)
        {
            TextureCompression = compression,
            SupportsTimestampQuery = supportsTimestamps,
            SupportsIndirectFirstInstance = supportsIndirectFirstInstance,
            SupportsMultiDrawIndirect = supportsMultiDraw,
            _sink = sink,
        };
        device.GetLimits(out Paradise.WebGPU.Limits limits);
        result.UniformBufferOffsetAlignment = Math.Max(256, limits.MinUniformBufferOffsetAlignment);
        result.MaxSampledTexturesPerShaderStage = limits.MaxSampledTexturesPerShaderStage;
        result.AdapterInfo = Describe(device);
        result.MergesIndirectDraws = adapter.GetInfo(out Paradise.WebGPU.AdapterInfo info) == Paradise.WebGPU.Status.Success
            && info.BackendType == Paradise.WebGPU.BackendType.D3D12;
        return result;
    }

    /// <summary>The indirect calls a pass may hold on Direct3D 12: AMD's driver spends time in each <c>ExecuteIndirect</c>
    /// that grows with the calls recorded before it (#632), some 0.3 s for this many and 10 s for 175,000.</summary>
    internal const int MaxDirect3D12IndirectCalls = 16_384;

    /// <summary>The multi-draws a pass may hold wherever Dawn validates them (#627).</summary>
    /// <remarks>Dawn copies a pass's records, 28 bytes each at most, to one storage binding, each multi-draw's aligned to
    /// 256, and loses the device where they pass <c>maxStorageBufferBindingSize</c>, whose default of 128 MiB the device
    /// is created with. This many multi-draws' alignment fits beside the 4,194,240 records one dispatch can write.</remarks>
    internal const int MaxValidatedMultiDraws = 65_536;

    internal static int IndirectCallLimit(bool direct3D12, bool multiDraw) =>
        direct3D12 ? MaxDirect3D12IndirectCalls : multiDraw ? MaxValidatedMultiDraws : int.MaxValue;

    /// <summary>The limit to request: all the adapter offers, or <paramref name="requested"/> where that is less, and
    /// never below the default every device grants.</summary>
    internal static uint SampledTextureLimit(uint offered, uint? requested) =>
        Math.Max(IRenderer.DefaultMaxSampledTexturesPerShaderStage, Math.Min(offered, requested ?? offered));

    /// <summary>Creates an uncached native shader module and a fresh public handle from raw WGSL.</summary>
    /// <remarks>Use <see cref="CreateShaderModule"/> for the content-keyed reflected-program path.</remarks>
    public ShaderHandle CreateShader(ReadOnlySpan<byte> wgsl, string label)
    {
        var (index, generation) = Shaders.Add(CompileShader(wgsl, label));
        return new ShaderHandle(index, generation);
    }

    private WgShaderModule CompileShader(ReadOnlySpan<byte> wgsl, string label) => Device.CreateShaderModule(new WgShaderModuleDescriptor
    {
        Label = NativeText.Encode(label, stackalloc byte[NativeText.LabelBytes]),
        ShaderSourceWGSL = new WgShaderSourceWGSL { Code = wgsl },
    });

    public WgShaderModule ResolveShader(ShaderHandle h)
    {
        if (!Shaders.TryGet(h.Index, h.Generation, out var module))
            throw new StaleHandleException($"Shader handle ({h.Index},{h.Generation}) is stale or invalid.");
        return module;
    }

    /// <summary>Invalidates a shader slot and releases its module and its share of the module cache.</summary>
    public void DestroyShader(ShaderHandle h)
    {
        if (!Shaders.Detach(h.Index, h.Generation, out var native)) return;
        native.Dispose();
        if (_shaderModuleLeases.Remove(h, out var lease)) lease.Dispose();
    }

    public bool TryResolveShader(ShaderHandle h, out WgShaderModule module) =>
        Shaders.TryGet(h.Index, h.Generation, out module);

    public BufferHandle CreateBuffer(in BufferDesc desc)
    {
        // The public renderer uploads through Queue.WriteBuffer and exposes no map/unmap API,
        // so buffers must not be left mapped at creation.
        var buffer = Device.CreateBuffer(new WgBufferDescriptor
        {
            Label = NativeText.Encode(desc.Name, stackalloc byte[NativeText.LabelBytes]),
            Size = desc.Size,
            Usage = FormatConversions.ToWgpu(desc.Usage),
        });
        var (index, generation) = Buffers.Add(buffer);
        return new BufferHandle(index, generation);
    }

    public WgBuffer ResolveBuffer(BufferHandle h)
    {
        if (!Buffers.TryGet(h.Index, h.Generation, out var buffer))
            throw new StaleHandleException($"Buffer handle ({h.Index},{h.Generation}) is stale or invalid.");
        return buffer;
    }

    /// <summary>Synchronously invalidates the slot, then destroys and releases the buffer.</summary>
    /// <remarks>WebGPU retains storage used by submitted work. ResolveBuffer throws StaleHandleException
    /// for the old handle.</remarks>
    public void DestroyBuffer(BufferHandle h)
    {
        if (!Buffers.Detach(h.Index, h.Generation, out var native)) return;
        native.Destroy();
        native.Dispose();
    }

    // -------- Textures / samplers / bind groups --------

    public TextureHandle CreateTexture(in TextureDesc desc)
    {
        var texture = Device.CreateTexture(new WgTextureDescriptor
        {
            Label = NativeText.Encode(desc.Name, stackalloc byte[NativeText.LabelBytes]),
            Size = new WgExtent3D { Width = desc.Width, Height = desc.Height, DepthOrArrayLayers = Math.Max(1, desc.DepthOrArrayLayers) },
            MipLevelCount = Math.Max(1, desc.MipLevelCount),
            SampleCount = Math.Max(1, desc.SampleCount),
            Dimension = FormatConversions.ToWgpu(desc.Dimension),
            Format = FormatConversions.ToWgpu(desc.Format),
            Usage = FormatConversions.ToWgpu(desc.Usage),
        });
        var (index, generation) = Textures.Add(new TextureEntry(texture, texture.CreateView()));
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
        var view = texture.CreateView(new WgTextureViewDescriptor
        {
            Label = NativeText.Encode(desc.Name, stackalloc byte[NativeText.LabelBytes]),
            Dimension = FormatConversions.ToWgpu(desc.Dimension),
            BaseArrayLayer = desc.BaseArrayLayer,
            ArrayLayerCount = Math.Max(1, desc.ArrayLayerCount),
            BaseMipLevel = desc.BaseMipLevel,
            MipLevelCount = Math.Max(1, desc.MipLevelCount),
        });
        var (index, generation) = TextureViews.Add(view);
        return new TextureViewHandle(index, generation);
    }

    public WgTextureView ResolveTextureView(TextureViewHandle h)
    {
        if (!TextureViews.TryGet(h.Index, h.Generation, out var view))
            throw new StaleHandleException($"Texture view handle ({h.Index},{h.Generation}) is stale or invalid.");
        return view;
    }

    /// <summary>Invalidates the slot and releases the view, which has no destroy of its own.</summary>
    public void DestroyTextureView(TextureViewHandle h)
    {
        if (TextureViews.Detach(h.Index, h.Generation, out var native)) native.Dispose();
    }

    /// <inheritdoc cref="DestroyBuffer"/>
    public void DestroyTexture(TextureHandle h)
    {
        if (!Textures.Detach(h.Index, h.Generation, out var native)) return;
        native.Texture.Destroy();
        native.Dispose();
    }

    public SamplerHandle CreateSampler(in SamplerDesc desc)
    {
        var sampler = Device.CreateSampler(new WgSamplerDescriptor
        {
            Label = NativeText.Encode(desc.Name, stackalloc byte[NativeText.LabelBytes]),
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
        });
        var (index, generation) = Samplers.Add(sampler);
        return new SamplerHandle(index, generation);
    }

    public WgSampler ResolveSampler(SamplerHandle h)
    {
        if (!Samplers.TryGet(h.Index, h.Generation, out var sampler))
            throw new StaleHandleException($"Sampler handle ({h.Index},{h.Generation}) is stale or invalid.");
        return sampler;
    }

    /// <inheritdoc cref="DestroyTextureView"/>
    public void DestroySampler(SamplerHandle h)
    {
        if (Samplers.Detach(h.Index, h.Generation, out var native)) native.Dispose();
    }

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
            var bindGroup = Device.CreateBindGroup(new WgBindGroupDescriptor
            {
                Label = NativeText.Encode(desc.Name, stackalloc byte[NativeText.LabelBytes]),
                Layout = layout.Value,
                Entries = entries,
            });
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

    /// <summary>Invalidates the slot and releases the bind group and its share of its layout.</summary>
    public void DestroyBindGroup(BindGroupHandle h)
    {
        if (!BindGroups.Detach(h.Index, h.Generation, out var native)) return;
        native.Dispose();
        if (_bindGroupLayouts.Remove(h, out var layout)) layout.Dispose();
    }

    /// <summary>Content-keyed native bind-group-layout lookup. Pipelines and bind groups built
    /// from structurally identical <see cref="BindGroupLayoutDesc"/>s share one native layout —
    /// Dawn's compatibility rule made trivially true by construction.</summary>
    private RefCountedCache<string, WgBindGroupLayout>.Lease AcquireBindGroupLayout(BindGroupLayoutDesc desc) =>
        _bindGroupLayoutCache.Acquire(BindGroupLayoutKey(desc), () => BuildBindGroupLayout(desc));

    private WgBindGroupLayout BuildBindGroupLayout(BindGroupLayoutDesc desc)
    {
        var entries = new WgBindGroupLayoutEntry[desc.Entries.Length];
        for (var i = 0; i < entries.Length; i++) entries[i] = ToWgpu(desc.Entries[i]);
        return Device.CreateBindGroupLayout(new WgBindGroupLayoutDescriptor { Entries = entries });
    }

    private static WgBindGroupLayoutEntry ToWgpu(in BindGroupLayoutEntryDesc e)
    {
        if (e.Count != 1)
            throw new NotSupportedException($"Binding {e.Binding} is an array of {e.Count} resources; WebGPU binds one resource per entry.");
        var entry = new WgBindGroupLayoutEntry { Binding = e.Binding, Visibility = ToWgpuVisibility(e.Visibility) };
        return e.Type switch
        {
            BindingResourceType.UniformBuffer => entry with { Buffer = BufferLayout(e, WgBufferBindingType.Uniform) },
            BindingResourceType.StorageBuffer => entry with { Buffer = BufferLayout(e, WgBufferBindingType.Storage) },
            BindingResourceType.ReadonlyStorageBuffer => entry with { Buffer = BufferLayout(e, WgBufferBindingType.ReadOnlyStorage) },
            BindingResourceType.SampledTexture => entry with { Texture = TextureLayout(WgTextureSampleType.Float, WgTextureViewDimension._2D) },
            BindingResourceType.SampledTextureArray => entry with { Texture = TextureLayout(WgTextureSampleType.Float, WgTextureViewDimension._2DArray) },
            BindingResourceType.SampledTexture3D => entry with { Texture = TextureLayout(WgTextureSampleType.Float, WgTextureViewDimension._3D) },
            BindingResourceType.UnfilterableFloatTexture =>
                entry with { Texture = TextureLayout(WgTextureSampleType.UnfilterableFloat, WgTextureViewDimension._2D) },
            // Depth textures read as texture_depth_2d and texture_depth_2d_array (shadow maps): the sample type must be
            // Depth to pair with a comparison sampler.
            BindingResourceType.DepthTexture => entry with { Texture = TextureLayout(WgTextureSampleType.Depth, WgTextureViewDimension._2D) },
            BindingResourceType.DepthTextureArray => entry with { Texture = TextureLayout(WgTextureSampleType.Depth, WgTextureViewDimension._2DArray) },
            BindingResourceType.StorageTexture => entry with { StorageTexture = StorageTextureLayout(e, WgTextureViewDimension._2D) },
            BindingResourceType.StorageTexture3D => entry with { StorageTexture = StorageTextureLayout(e, WgTextureViewDimension._3D) },
            BindingResourceType.Sampler => entry with { Sampler = new WgSamplerBindingLayout { Type = WgSamplerBindingType.Filtering } },
            BindingResourceType.ComparisonSampler => entry with { Sampler = new WgSamplerBindingLayout { Type = WgSamplerBindingType.Comparison } },
            _ => throw new NotSupportedException($"Binding resource type '{e.Type}' is not supported yet."),
        };
    }

    private static WgBufferBindingLayout BufferLayout(in BindGroupLayoutEntryDesc e, WgBufferBindingType type) =>
        new() { Type = type, HasDynamicOffset = e.HasDynamicOffset, MinBindingSize = e.MinBufferSize };

    private static WgTextureBindingLayout TextureLayout(WgTextureSampleType sampleType, WgTextureViewDimension dimension) =>
        new() { SampleType = sampleType, ViewDimension = dimension };

    private static WgStorageTextureBindingLayout StorageTextureLayout(in BindGroupLayoutEntryDesc e, WgTextureViewDimension dimension)
    {
        // WebGPU requires format + access in the LAYOUT for storage textures; the
        // loader guarantees a concrete format (it throws when [format] is missing).
        if (e.StorageFormat == TextureFormat.Undefined)
            throw new InvalidOperationException($"StorageTexture binding {e.Binding} has no StorageFormat — the layout cannot be built.");
        return new() { Access = ToWgpuAccess(e.Access), Format = FormatConversions.ToWgpu(e.StorageFormat), ViewDimension = dimension };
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
            var native = Device.CreatePipelineLayout(new WgPipelineLayoutDescriptor { BindGroupLayouts = layouts });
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
            return new NativeResource<DeferredRenderPipeline>(BuildNativePipelineCore(desc, layout?.Native ?? default), dependencies);
        }
        catch
        {
            foreach (var dependency in dependencies) dependency.Dispose();
            throw;
        }
    }

    /// <summary>Holds a shader's module for the pipeline built from it, and with it the module's place in the cache.</summary>
    /// <remarks>A module of its own reference, cached or not: a pipeline may be built after its shader was destroyed, and
    /// <see cref="PipelineCache"/> tells programs apart by the module's address, which Dawn reuses once it is freed.</remarks>
    private void RetainShader(ShaderHandle handle, List<IDisposable> dependencies)
    {
        var module = ResolveShader(handle);
        module.AddRef();
        dependencies.Add(module);
        if (_shaderModuleLeases.TryGetValue(handle, out var lease)) dependencies.Add(lease.Retain());
    }

    private DeferredRenderPipeline BuildNativePipelineCore(in PipelineDesc desc, WgPipelineLayout pipelineLayout)
    {
        var vertex = ResolveShader(desc.VertexShader);
        // Depth-only pipelines (e.g. the shadow caster) carry no fragment shader → no color target.
        var hasFragment = desc.FragmentShader.IsValid;
        WgShaderModule? fragment = hasFragment ? ResolveShader(desc.FragmentShader) : null;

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
                Attributes = attributePool.AsMemory(attrStart, attrCount),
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
                WriteMask = Paradise.WebGPU.ColorWriteMask.All,
            };
        }

        var recipe = new RenderPipelineRecipe
        {
            Device = Device,
            Label = Encoding.UTF8.GetBytes(desc.Name ?? string.Empty),
            Layout = pipelineLayout,
            VertexModule = vertex,
            VertexEntryPoint = Encoding.UTF8.GetBytes(string.IsNullOrEmpty(desc.VertexEntryPoint) ? "vs_main" : desc.VertexEntryPoint),
            VertexBuffers = vertexLayouts,
            Primitive = new WgPrimitiveState
            {
                Topology = FormatConversions.ToWgpu(desc.Topology),
                StripIndexFormat = desc.Topology == PrimitiveTopology.LineStrip || desc.Topology == PrimitiveTopology.TriangleStrip
                    ? FormatConversions.ToWgpu(desc.StripIndexFormat)
                    : Paradise.WebGPU.IndexFormat.Undefined,
                FrontFace = FormatConversions.ToWgpu(desc.FrontFace),
                CullMode = FormatConversions.ToWgpu(desc.Cull),
            },
            DepthStencil = desc.DepthStencilFormat is { } depthFormat
                ? new WgDepthStencilState
                {
                    Format = FormatConversions.ToWgpu(depthFormat),
                    DepthWriteEnabled = desc.DepthWriteEnabled ? WgOptionalBool.True : WgOptionalBool.False,
                    DepthCompare = FormatConversions.ToWgpu(desc.DepthCompare),
                }
                : null,
            // Without a fragment stage the pipeline is depth-only, which WebGPU allows with a depth-stencil state.
            FragmentModule = fragment,
            FragmentEntryPoint = Encoding.UTF8.GetBytes(string.IsNullOrEmpty(desc.FragmentEntryPoint) ? "fs_main" : desc.FragmentEntryPoint),
            // A depth-only fragment stage (an alpha-tested caster) discards and writes no color.
            ColorTargets = desc.WritesColor ? colorTargets : [],
            SampleCount = desc.SampleCount,
        };
        return Defer(new DeferredRenderPipeline(recipe));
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
            var recipe = new ComputePipelineRecipe(Device, pipelineLayout?.Native ?? default, ResolveShader(shader),
                Encoding.UTF8.GetBytes(entryPoint));
            return new NativeResource<DeferredComputePipeline>(Defer(new DeferredComputePipeline(recipe)), dependencies);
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

    /// <summary>Invalidates the slot and releases the pipeline: compute pipelines have no content cache, so it has no
    /// other owner. Dawn keeps it for the work in flight.</summary>
    public void DestroyComputePipeline(ComputePipelineHandle h)
    {
        if (!ComputePipelines.Remove(h.Index, h.Generation)) return;
        if (_computePipelineResources.Remove(h, out var resource)) resource.Dispose();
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

    private TNative Resolve<TNative>(DeferredPipeline<TNative> pipeline) where TNative : struct, IDisposable
    {
        // Without a builder every pipeline is built when it is created; one that is not was destroyed meanwhile.
        var builder = Builder ?? throw new InvalidOperationException("The pipeline was destroyed before it was built.");
        builder.Resolve(pipeline);
        return pipeline.Native!.Value;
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
        var lease = _shaderModuleCache.Acquire(key, () => CompileShader(Encoding.UTF8.GetBytes(key.Wgsl), key.EntryPoint));
        try
        {
            lease.Value.AddRef();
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
        ReleaseAll(BindGroups);
        ReleaseAll(Samplers);
        ReleaseAll(TextureViews);
        ReleaseAll(Textures);
        ReleaseAll(Buffers);
        ReleaseAll(Shaders);
        _shaderModuleCache.Clear();
        _bindGroupLayoutCache.Clear();
        // Frees the GPU storage of what a host made on NativeDevice and still holds, and waits for the builds in flight.
        Device.Destroy();
        Builder?.ReleaseAbandoned();
        Queue.Dispose();
        Device.Dispose();
        Adapter.Dispose();
        Instance.Dispose();
        DawnDevice.Release(_callbackSink);
    }

    private static void ReleaseAll<T>(SlotTable<T> table) where T : IDisposable
    {
        foreach (var native in table.Values()) native.Dispose();
        table.Clear();
    }

    // These arrive from Dawn on a foreign thread. Their callers decode the UTF-8 message only
    // after an explicit IsEnabled check, because the decode — not the formatting — is what costs
    // something here, and [LoggerMessage] can only guard the latter.

    [LoggerMessage(EventId = 61, Level = LogLevel.Error, Message = "{ErrorType}: {Text}")]
    internal static partial void LogUncapturedError(ILogger logger, Paradise.WebGPU.ErrorType errorType, string text);

    /// <remarks>Critical, not Error: an uncaptured error is one bad call, a lost device is the end
    /// of rendering on this device.</remarks>
    [LoggerMessage(EventId = 62, Level = LogLevel.Critical, Message = "device lost ({Reason}): {Text}")]
    internal static partial void LogDeviceLost(ILogger logger, Paradise.WebGPU.DeviceLostReason reason, string text);

    /// <remarks>Logged once a device: Dawn compiles what the cache could not give it.</remarks>
    [LoggerMessage(EventId = 63, Level = LogLevel.Warning, Message = "the pipeline cache failed; Dawn compiles without it")]
    internal static partial void LogPipelineCacheFailed(ILogger logger, Exception error);
}

/// <summary>Owns a native texture and its default full view.</summary>
internal readonly record struct TextureEntry(WgTexture Texture, WgTextureView View) : IDisposable
{
    public void Dispose()
    {
        View.Dispose();
        Texture.Dispose();
    }
}

internal static class VertexLayoutExtensions
{
    public static int SumAttributes(this ReadOnlySpan<VertexBufferLayoutDesc> layouts)
    {
        var n = 0;
        for (var i = 0; i < layouts.Length; i++) n += layouts[i].Attributes.Length;
        return n;
    }
}
