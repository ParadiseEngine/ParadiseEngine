using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Paradise.Windowing;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Reflection;
using Paradise.Rendering.WebGPU.Internal;
using Paradise.Rendering.Internal;
using WgWebGPU = WebGpuSharp.WebGPU;
using WgTexture = WebGpuSharp.Texture;
using WgTextureDescriptor = WebGpuSharp.TextureDescriptor;
using WgTextureFormat = WebGpuSharp.TextureFormat;
using WgTextureUsage = WebGpuSharp.TextureUsage;
using WgTextureDimension = WebGpuSharp.TextureDimension;
using WgLoadOp = WebGpuSharp.LoadOp;
using WgStoreOp = WebGpuSharp.StoreOp;
using WgColor = WebGpuSharp.Color;
using WgExtent3D = WebGpuSharp.Extent3D;
using WgRenderPassEncoder = WebGpuSharp.RenderPassEncoder;
using WgBuffer = WebGpuSharp.Buffer;
using WgCommandEncoder = WebGpuSharp.CommandEncoder;
using WgCommandBuffer = WebGpuSharp.CommandBuffer;
using WgComputePassEncoder = WebGpuSharp.ComputePassEncoder;
using WgCommandEncoderHandle = WebGpuSharp.FFI.CommandEncoderHandle;
using WgTextureViewHandle = WebGpuSharp.FFI.TextureViewHandle;
using WgMarshal = WebGpuSharp.Marshalling.WebGPUMarshal;
using WgFfi = WebGpuSharp.FFI.WebGPU_FFI;

namespace Paradise.Rendering.WebGPU;

/// <summary>Implements IRenderer on Dawn using a window surface or owned offscreen
/// target.</summary>
/// <remarks>IPresentationTarget handles acquisition and presentation. Destroy calls invalidate
/// handles immediately; WebGPU retains native resources until their submitted work completes.
/// Native overlay, capture and raw descriptor APIs remain on this concrete backend.</remarks>
public sealed class WebGpuRenderer : IReadbackRenderer
{
    private readonly WebGpuDevice _device;
    private readonly IPresentationTarget _target;

    /// <summary>Bounds submission run-ahead for a target that does not pace itself. Settable so a
    /// test can inject a stalled wait.</summary>
    internal FramePacer FramePacer { get; set; }

    /// <summary>Capture requests awaiting a frame — the ONE seam other threads may touch, and the
    /// only part of this class with genuine cross-thread rules. They live in
    /// <see cref="CaptureQueue"/> rather than here so they can be tested apart from Dawn.</summary>
    private readonly CaptureQueue _captureRequests = new();
    private readonly PipelineCache _pipelineCache = new();
    private readonly Dictionary<PipelineHandle, RefCountedCache<PipelineCache.Key, NativeResource<WebGpuSharp.RenderPipeline>>.Lease> _pipelineLeases = [];
    // Pipeline ↔ pass depth compatibility is a Dawn validation error (async, via the uncaptured
    // -error callback) — this side table lets Submit surface the mismatch as a synchronous,
    // descriptive exception at SetPipeline time instead. Keyed by public handle; entries follow
    // the handle's lifetime.
    private readonly System.Collections.Generic.Dictionary<PipelineHandle, bool> _pipelineHasDepth = new();

    /// <summary>How long a synchronous readback or capture waits for submitted GPU work.</summary>
    /// <remarks>Five seconds unless <c>PARADISE_GPU_TIMEOUT_SECONDS</c> says otherwise: software adapters
    /// (lavapipe, WARP) on a loaded CI runner can take longer than any hardware GPU for one heavy frame.</remarks>
    public TimeSpan ReadbackTimeout { get; set; } = DefaultReadbackTimeout();

    private ulong ReadbackTimeoutNs => (ulong)Math.Max(1, ReadbackTimeout.Ticks) * 100UL;

    private static TimeSpan DefaultReadbackTimeout() =>
        double.TryParse(Environment.GetEnvironmentVariable("PARADISE_GPU_TIMEOUT_SECONDS"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromSeconds(5);
#if PARADISE_PROFILING
    // Per-pass GPU timing: one timestamp pair per pass of the presenting stream, resolved into a
    // buffer the caller reads back with ReadPassTimings. Created on first use.
    private const int MaxTimedPasses = 128;
    private WebGpuSharp.QuerySet? _timingQueries;
    private WgBuffer? _timingResolve;
    private WgBuffer? _timingReadback;
    private int _timedPasses;
#endif
    private readonly List<int> _hostTimingSlots = [];
    /// <summary>Provides an advisory disposed check visible across threads.</summary>
    /// <remarks>It cannot make check-then-act atomic. CaptureQueue serializes request acceptance;
    /// _disposeGate protects the main resource teardown, but profiling cleanup precedes that gate.</remarks>
    private volatile bool _disposed;

    /// <summary>Claimed exactly once, by whichever thread reaches <see cref="Dispose"/> first.
    /// Separate from <see cref="_disposed"/>, which stays a bool because every other guard in this
    /// file reads it as one.</summary>
    private int _disposeGate;

    /// <summary>Creates a renderer for a window surface or a headless BGRA8Unorm target.</summary>
    /// <param name="allowCapture">Configure a window's swapchain so its frames can be copied
    /// (<see cref="CaptureFrameAsync"/>). OFF by default and a CONSTRUCTION-time choice, both
    /// deliberately: a backbuffer that must be copyable can cost the driver optimisations on every
    /// frame, and changing it later would mean reconfiguring the swapchain mid-run — a visible
    /// hitch. Ignored for a headless target, whose texture is always copyable.</param>
    /// <param name="logger">Where Dawn's uncaptured-error and device-lost reports go.
    /// Omitted means nowhere. Dawn raises these on its own
    /// threads, so a sink passed here must be thread-safe.</param>
    public WebGpuRenderer(in SurfaceDescriptor surface, bool allowCapture = false, ILogger? logger = null)
        : this(in surface, WebGpuBackend.Default, allowCapture, logger)
    {
    }

    /// <summary>Creates a renderer using the requested native graphics backend.</summary>
    /// <remarks>Explicit backends never fall back to another API; use <see cref="WebGpuBackend.Default"/> for Dawn's platform selection.</remarks>
    public static WebGpuRenderer CreateWithBackend(in SurfaceDescriptor surface, WebGpuBackend backend,
        bool allowCapture = false, ILogger? logger = null) =>
        new(in surface, backend, allowCapture, allowUnsafeApis: false, WebGpuDiskPipelineCache.Default, logger);

    /// <summary>Creates a renderer as <paramref name="options"/> describe.</summary>
    public static WebGpuRenderer Create(in SurfaceDescriptor surface, WebGpuRendererOptions options, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new(in surface, options.Backend, options.AllowCapture, options.AllowUnsafeApis, options.PipelineCache, logger);
    }

    private WebGpuRenderer(in SurfaceDescriptor surface, WebGpuBackend backend, bool allowCapture, ILogger? logger)
        : this(in surface, backend, allowCapture, allowUnsafeApis: false, WebGpuDiskPipelineCache.Default, logger)
    {
    }

    private WebGpuRenderer(in SurfaceDescriptor surface, WebGpuBackend backend, bool allowCapture, bool allowUnsafeApis,
        IWebGpuPipelineCache? pipelineCache, ILogger? logger)
    {
        var backendType = WebGpuDevice.NativeBackend(backend);
        var log = logger ?? NullLogger.Instance;
        var instance = allowUnsafeApis
            ? DawnNative.CreateInstance("allow_unsafe_apis")
            : WgWebGPU.CreateInstance()
                ?? throw new InvalidOperationException("WebGPU.CreateInstance returned null — Dawn natives may be missing.");

        // The ONE decision, and it is construction rather than behaviour: which target to build.
        // Everything after this line asks the target and never asks which kind it is.
        if (surface.Platform == SurfacePlatform.Headless)
        {
            _device = WebGpuDevice.Create(instance, compatibleSurface: null, log, backendType, allowUnsafeApis, pipelineCache);
            _target = new OffscreenTarget(_device, surface.Width, surface.Height);
        }
        else
        {
            var nativeSurface = SurfaceFactory.Create(instance, surface);
            _device = WebGpuDevice.Create(instance, nativeSurface, log, backendType, allowUnsafeApis, pipelineCache);
            _target = new SurfaceTarget(
                new SurfaceState(_device, nativeSurface, surface.Width, surface.Height, allowCapture));
        }

        FramePacer = new FramePacer(_target.PacesFrames, WaitForPreviousFrame);
    }

    /// <summary>Creates a headless renderer with an owned BGRA8Unorm target.</summary>
    public static WebGpuRenderer CreateHeadless(uint width = 1, uint height = 1, ILogger? logger = null) =>
        new(SurfaceDescriptor.Headless(width, height), logger: logger);

    /// <summary>Creates a headless renderer as <paramref name="options"/> describe.</summary>
    public static WebGpuRenderer CreateHeadless(WebGpuRendererOptions options, uint width = 1, uint height = 1, ILogger? logger = null) =>
        Create(SurfaceDescriptor.Headless(width, height), options, logger);

    /// <summary>Creates a headless renderer using the requested native graphics backend.</summary>
    public static WebGpuRenderer CreateHeadlessWithBackend(WebGpuBackend backend, uint width = 1, uint height = 1, ILogger? logger = null) =>
        CreateWithBackend(SurfaceDescriptor.Headless(width, height), backend, logger: logger);

    /// <summary>The native swapchain format for windowed renderers, or <see cref="TextureFormat.Bgra8Unorm"/>
    /// for a headless target. Pipelines drawing to this target must match its format; explicit
    /// offscreen attachments may use other formats.</summary>
    public TextureFormat ColorFormat => _target.ColorFormat;

    /// <summary>Resize the surface (or offscreen target) to <paramref name="width"/> x
    /// <paramref name="height"/>. Zero-sized requests are clamped to 1.</summary>
    public void Resize(uint width, uint height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _target.Resize(width, height);
    }

    /// <summary>Acquire the next color attachment, run a single render pass that clears it to
    /// <paramref name="clearColor"/>, submit, and present — which for a target with no display is
    /// a no-op, leaving the frame in the texture.</summary>
    public void RenderClearFrame(in ColorRgba clearColor)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!TryAcquireBackbufferView(out var view)) return;

        var (encoder, rawEncoder) = CreateCommandEncoder();
        var clear = new RenderPassDesc(1, null);
        clear[0] = new ColorAttachmentDesc(RenderViewHandle.Invalid, LoadOp.Clear, StoreOp.Store, clearColor);
        BeginPass(rawEncoder, clear, view).End();
        // EVERY path that presents a frame serves the capture queue. Miss one and a caller that
        // happens to drive the renderer through it waits forever on a task nothing will complete.
        var pending = RecordPendingCaptures(encoder);
        SubmitAndPresent(encoder.Finish(), pending);
    }

    /// <summary>Paces, submits and presents a recorded frame, then completes its captures.</summary>
    /// <remarks>The pacing wait runs after recording, so the CPU records frame N while the GPU
    /// runs N-1. If pacing, submission or presentation throws, the captures recorded on this frame
    /// have already left the queue, so they are failed here and their staging buffers destroyed;
    /// otherwise a host awaiting one would wait forever.</remarks>
    private void SubmitAndPresent(
        WgCommandBuffer commandBuffer,
        List<(TaskCompletionSource<ColorReadback> Request, WgBuffer Staging, uint Width, uint Height, uint PaddedRow)>? pending)
    {
        try
        {
            FramePacer.BeforeFrameSubmit();
            _device.Queue.Submit(commandBuffer);
            _target.Present();
        }
        catch (Exception error)
        {
            FailPendingCaptures(pending, error);
            throw;
        }

        CompletePendingCaptures(pending);
    }

    /// <summary>Waits for the previous frame before an unpaced target's next submission.</summary>
    /// <remarks>Raw rather than <c>Queue.OnSubmittedWorkSync</c>, which allocates a closure and pins it
    /// on every call. The callback only runs inside the wait on this thread (<c>WaitAnyOnly</c>), so
    /// its status travels through a thread-static; a late call after a timeout, when the instance is
    /// dropped, writes nothing anyone reads.</remarks>
    /// <exception cref="TimeoutException">The GPU did not finish one frame within
    /// <see cref="ReadbackTimeout"/>.</exception>
    private unsafe void WaitForPreviousFrame()
    {
        t_workDone = default;
        var future = WgFfi.QueueOnSubmittedWorkDone(WgMarshal.GetHandle(_device.Queue), new WebGpuSharp.FFI.QueueWorkDoneCallbackInfoFFI
        {
            Mode = WebGpuSharp.CallbackMode.WaitAnyOnly,
            Callback = &OnSubmittedWorkDone,
        });
        var wait = new WebGpuSharp.FutureWaitInfo { Future = future };
        var status = WgFfi.InstanceWaitAny(WgMarshal.GetHandle(_device.Instance), 1, &wait, ReadbackTimeoutNs);
        if (status == WebGpuSharp.WaitStatus.TimedOut)
        {
            throw new TimeoutException(
                $"The GPU did not finish the previous frame within {ReadbackTimeout.TotalSeconds:0.#} s. "
                + "A software adapter may need PARADISE_GPU_TIMEOUT_SECONDS raised.");
        }

        if (status != WebGpuSharp.WaitStatus.Success || t_workDone != WebGpuSharp.QueueWorkDoneStatus.Success)
            throw new InvalidOperationException($"Waiting for the previous frame failed: {status}, {t_workDone}.");
    }

    [ThreadStatic]
    private static WebGpuSharp.QueueWorkDoneStatus t_workDone;

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static unsafe void OnSubmittedWorkDone(
        WebGpuSharp.QueueWorkDoneStatus status, WebGpuSharp.FFI.StringViewFFI message, void* userdata1, void* userdata2) =>
        t_workDone = status;

    /// <summary>A command encoder and its raw handle, which a backbuffer pass begins on.</summary>
    /// <remarks>The pair the managed <c>Device.CreateCommandEncoder</c> builds, keeping the handle it
    /// does not expose.</remarks>
    private (WgCommandEncoder Encoder, WgCommandEncoderHandle Raw) CreateCommandEncoder()
    {
        var raw = WgMarshal.GetHandle(_device.Device).CreateCommandEncoder(default(WebGpuSharp.CommandEncoderDescriptor));
        return (raw.ToSafeHandle(), raw);
    }

    /// <summary>Submit a stream that renders only into explicit offscreen targets.</summary>
    /// <remarks>No backbuffer is acquired or presented. Resource retirement is independent of
    /// presentation; WebGPU preserves work submitted before a resource is destroyed.</remarks>
    public void SubmitOffscreen(in RenderCommandStream stream)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        RenderCommandStreamValidator.Validate(in stream, allowBackbuffer: false, _pipelineHasDepth);

        var (encoder, rawEncoder) = CreateCommandEncoder();
        ExecuteStream(in stream, encoder, rawEncoder, backbuffer: default);
        var commandBuffer = encoder.Finish();
        _device.Queue.Submit(commandBuffer);
    }

    // -------- Resource creation / destruction --------

    /// <summary>Raw-WGSL shader creation path. <see cref="ShaderDesc.Source"/> must be the WGSL
    /// source bytes (UTF-8). Used by tests and consumers not going through Slang.</summary>
    public ShaderHandle CreateShader(in ShaderDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var wgsl = System.Text.Encoding.UTF8.GetString(desc.Source);
        return _device.CreateShader(wgsl, desc.Name ?? string.Empty);
    }

    /// <summary>Slang-output shader creation path. Carries the entry-point name forward so the
    /// pipeline build can reference the right exported function on the WebGPU shader module.</summary>
    public ShaderHandle CreateShader(in ShaderModuleDesc moduleDesc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _device.CreateShaderModule(moduleDesc);
    }

    public void DestroyShader(ShaderHandle handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // Live shaders and pipelines retain independent shares of the native module cache.
        _device.DetachShader(handle, out _);
    }

    public BufferHandle CreateBuffer(in BufferDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _device.CreateBuffer(in desc);
    }

    /// <summary>Create a buffer and immediately upload <paramref name="data"/> to it. The buffer
    /// is created with <see cref="BufferUsage.CopyDst"/> implicitly added so the upload can
    /// succeed.</summary>
    public BufferHandle CreateBufferWithData<T>(in BufferDesc desc, ReadOnlySpan<T> data) where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // Widen before multiplication so uploads larger than int.MaxValue bytes cannot wrap.
        var byteSize = (ulong)data.Length * (ulong)System.Runtime.CompilerServices.Unsafe.SizeOf<T>();
        var sized = new BufferDesc(desc.Name, byteSize > desc.Size ? byteSize : desc.Size, desc.Usage | BufferUsage.CopyDst);
        var handle = _device.CreateBuffer(in sized);
        var native = _device.ResolveBuffer(handle);
        _device.Queue.WriteBuffer(native, 0, data);
        return handle;
    }

    public void DestroyBuffer(BufferHandle handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // Destroy forbids future use; WebGPU reclaims storage after already-submitted work ends.
        // Holding the native object until a presenting frame would leak in offscreen-only hosts.
        if (!_device.DetachBuffer(handle, out var native))
            return;
        native.Destroy();
    }

    /// <summary>Write <paramref name="data"/> into an existing buffer at <paramref name="offset"/>
    /// — the per-frame uniform upload path (frame/draw UBO rings).</summary>
    public void UpdateBuffer<T>(BufferHandle handle, ulong offset, ReadOnlySpan<T> data) where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var native = _device.ResolveBuffer(handle);
        _device.Queue.WriteBuffer(native, offset, data);
    }

    /// <summary>Read <paramref name="size"/> bytes of a buffer back to the CPU. Blocks on GPU
    /// completion, so it is for tests and tooling — the way a compute pass's output (probe states,
    /// a ray buffer) is asserted on. The buffer must carry <see cref="BufferUsage.CopySrc"/>, and
    /// offset and size must be multiples of four.</summary>
    public byte[] ReadbackBuffer(BufferHandle handle, ulong offset, ulong size)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (size == 0 || size % 4 != 0 || offset % 4 != 0)
            throw new ArgumentException("Buffer readback offset and size must be non-zero multiples of four.", nameof(size));
        var native = _device.ResolveBuffer(handle);
        var staging = _device.Device.CreateBuffer(new WebGpuSharp.BufferDescriptor
        {
            Label = "ParadiseBufferReadback",
            Size = size,
            Usage = WebGpuSharp.BufferUsage.MapRead | WebGpuSharp.BufferUsage.CopyDst,
        }) ?? throw new InvalidOperationException("Readback buffer creation returned null.");
        try
        {
            var encoder = _device.Device.CreateCommandEncoder();
            encoder.CopyBufferToBuffer(native, offset, staging, 0, size);
            _device.Queue.Submit(encoder.Finish());
            _device.Queue.OnSubmittedWorkSync(ReadbackTimeoutNs);
            staging.MapSync(WebGpuSharp.MapMode.Read, 0, (nuint)size, ReadbackTimeoutNs);
            var result = new byte[size];
            staging.GetConstMappedRange(0, (nuint)size, (ReadOnlySpan<byte> mapped) => mapped.CopyTo(result));
            return result;
        }
        finally
        {
            if (staging.GetMapState() == WebGpuSharp.BufferMapState.Mapped) staging.Unmap();
            staging.Destroy();
        }
    }

    /// <inheritdoc/>
    public TextureCompressionFormats SupportedTextureCompression => _device.TextureCompression;

    /// <inheritdoc/>
    public bool SupportsIndirectFirstInstance => _device.SupportsIndirectFirstInstance;

    /// <inheritdoc/>
    /// <remarks>Only a renderer created with <see cref="WebGpuRendererOptions.AllowUnsafeApis"/> on an adapter
    /// that offers Dawn's multi-draw indirect.</remarks>
    public bool SupportsMultiDrawIndirect => _device.SupportsMultiDrawIndirect;

    /// <summary>True when per-pass GPU timing can work: the build compiled it in
    /// (<c>-p:ParadiseProfiling=true</c>) and the adapter granted timestamp queries.
    /// <see cref="PassTimingEnabled"/> has no effect otherwise.</summary>
    public bool SupportsPassTiming => _device.SupportsTimestampQuery;

    /// <summary>Enables GPU timing for up to the first 128 passes of each presenting submission.</summary>
    /// <remarks>Native host passes retain their ordinal but report zero. ReadPassTimings blocks
    /// for results; this switch has no effect without SupportsPassTiming.</remarks>
    public bool PassTimingEnabled { get; set; }

    /// <summary>GPU duration in milliseconds of each pass of the last presenting submit, in the
    /// order the passes were begun (render and compute alike). Blocks until that submit has
    /// finished. Native host passes report zero; only the first 128 pass ordinals are recorded.
    /// Empty when the last submit recorded no timings or profiling is not compiled in.</summary>
    public double[] ReadPassTimings()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
#if !PARADISE_PROFILING
        return [];
#else
        if (_timedPasses == 0 || _timingReadback is null) return [];
        var count = _timedPasses;
        var bytes = (nuint)(count * 16);
        var result = new double[count];
        try
        {
            ReadbackMapping.Map(_device.Instance, _timingReadback, bytes);
            _timingReadback.GetConstMappedRange(0, bytes, (ReadOnlySpan<byte> mapped) =>
            {
                for (var i = 0; i < count; i++)
                {
                    if (_hostTimingSlots.Contains(i)) continue;
                    var begin = BitConverter.ToUInt64(mapped.Slice(i * 16, 8));
                    var end = BitConverter.ToUInt64(mapped.Slice(i * 16 + 8, 8));
                    result[i] = end >= begin ? (end - begin) / 1_000_000.0 : 0.0;
                }
            });
        }
        finally
        {
            if (_timingReadback.GetMapState() != WebGpuSharp.BufferMapState.Unmapped)
                _timingReadback.Unmap();
        }
        return result;
#endif
    }

#if !PARADISE_PROFILING
    private static WebGpuSharp.PassTimestampWrites? TimestampsFor(int passOrdinal) => null;

    private static void ResolveTimings(WgCommandEncoder encoder, int timedPasses)
    {
    }

    private static void DisposeTimings()
    {
    }
#else
    private WebGpuSharp.PassTimestampWrites? TimestampsFor(int passOrdinal)
    {
        if (!PassTimingEnabled || !SupportsPassTiming || passOrdinal >= MaxTimedPasses) return null;
        if (_timingQueries is null)
        {
            var queryDesc = new WebGpuSharp.QuerySetDescriptor { Label = "ParadisePassTimings", Type = WebGpuSharp.QueryType.Timestamp, Count = MaxTimedPasses * 2 };
            _timingQueries = _device.Device.CreateQuerySet(in queryDesc)
                ?? throw new InvalidOperationException("Timestamp query set creation returned null.");
            _timingResolve = _device.Device.CreateBuffer(new WebGpuSharp.BufferDescriptor
            {
                Label = "ParadisePassTimingsResolve",
                Size = MaxTimedPasses * 16,
                Usage = WebGpuSharp.BufferUsage.QueryResolve | WebGpuSharp.BufferUsage.CopySrc,
            }) ?? throw new InvalidOperationException("Timing resolve buffer creation returned null.");
            _timingReadback = _device.Device.CreateBuffer(new WebGpuSharp.BufferDescriptor
            {
                Label = "ParadisePassTimingsReadback",
                Size = MaxTimedPasses * 16,
                Usage = WebGpuSharp.BufferUsage.MapRead | WebGpuSharp.BufferUsage.CopyDst,
            }) ?? throw new InvalidOperationException("Timing readback buffer creation returned null.");
        }
        return new WebGpuSharp.PassTimestampWrites
        {
            QuerySet = _timingQueries,
            BeginningOfPassWriteIndex = (uint)(passOrdinal * 2),
            EndOfPassWriteIndex = (uint)(passOrdinal * 2 + 1),
        };
    }

    /// <summary>After the stream: resolve the pass timestamps into the readback buffer.</summary>
    private void ResolveTimings(WgCommandEncoder encoder, int timedPasses)
    {
        _timedPasses = timedPasses;
        if (timedPasses == 0 || _timingQueries is null) return;
        encoder.ResolveQuerySet(_timingQueries, 0, (uint)(timedPasses * 2), _timingResolve!, 0);
        encoder.CopyBufferToBuffer(_timingResolve!, 0, _timingReadback!, 0, (ulong)(timedPasses * 16));
    }

    private void DisposeTimings()
    {
        _timingReadback?.Destroy();
        _timingResolve?.Destroy();
        _timingQueries?.Destroy();
        _timingReadback = null;
        _timingResolve = null;
        _timingQueries = null;
    }
#endif

    /// <summary>Required stride alignment for dynamic uniform-buffer offsets (≥ 256).</summary>
    public uint UniformBufferOffsetAlignment => _device.UniformBufferOffsetAlignment;

    public TextureHandle CreateTexture(in TextureDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var required = TextureFormats.RequiredCompression(desc.Format);
        if ((_device.TextureCompression & required) != required)
            throw new NotSupportedException(
                $"Texture format '{desc.Format}' requires {required} texture compression, which this " +
                "adapter did not grant. Check SupportedTextureCompression and upload a supported " +
                "format instead.");
        return _device.CreateTexture(in desc);
    }

    /// <summary>Upload one mip level. <paramref name="bytesPerRow"/> is the source row pitch in
    /// bytes (for block-compressed formats: bytes per row of 4-texel blocks); <paramref name="rowsPerImage"/>
    /// the number of rows (block rows when compressed); <paramref name="width"/>/<paramref name="height"/>
    /// the copy extent, rounded up to whole blocks for compressed formats. Block-size math stays
    /// in the asset layer, as in the source material's texture cache.</summary>
    public void WriteTexture(TextureHandle handle, uint mipLevel, ReadOnlySpan<byte> data, uint bytesPerRow, uint rowsPerImage, uint width, uint height, uint depthOrArrayLayers = 1)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var entry = _device.ResolveTexture(handle);
        _device.Queue.WriteTexture(
            new WebGpuSharp.TexelCopyTextureInfo { Texture = entry.Texture, MipLevel = mipLevel },
            data,
            new WebGpuSharp.TexelCopyBufferLayout { Offset = 0, BytesPerRow = bytesPerRow, RowsPerImage = rowsPerImage },
            new WgExtent3D(width, height, depthOrArrayLayers));
    }

    /// <inheritdoc/>
    public void WriteTextureRegion(TextureHandle handle, uint mipLevel, uint originX, uint originY, ReadOnlySpan<byte> data, uint bytesPerRow, uint width, uint height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var entry = _device.ResolveTexture(handle);
        _device.Queue.WriteTexture(
            new WebGpuSharp.TexelCopyTextureInfo { Texture = entry.Texture, MipLevel = mipLevel, Origin = new WebGpuSharp.Origin3D(originX, originY, 0) },
            data,
            new WebGpuSharp.TexelCopyBufferLayout { Offset = 0, BytesPerRow = bytesPerRow, RowsPerImage = height },
            new WgExtent3D(width, height, 1));
    }

    public void DestroyTexture(TextureHandle handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_device.DetachTexture(handle, out var native))
            return;
        native.Texture.Destroy();
    }

    /// <summary>Create an explicit view into a texture (a chosen dimension / array-layer range) —
    /// e.g. a single layer of the shadow-map array as a render target, or the whole array as a
    /// D2Array sampling view.</summary>
    public TextureViewHandle CreateTextureView(in TextureViewDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _device.CreateTextureView(in desc);
    }

    public void DestroyTextureView(TextureViewHandle handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // Views have no explicit destroy; native references preserve submitted use.
        _device.DetachTextureView(handle, out _);
    }

    public SamplerHandle CreateSampler(in SamplerDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _device.CreateSampler(in desc);
    }

    public void DestroySampler(SamplerHandle handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _device.DetachSampler(handle, out _);
    }

    public BindGroupHandle CreateBindGroup(in BindGroupDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _device.CreateBindGroup(in desc);
    }

    public void DestroyBindGroup(BindGroupHandle handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _device.DetachBindGroup(handle, out _);
    }

    /// <inheritdoc/>
    /// <remarks>Dawn builds every pipeline synchronously here, on the calling thread: the backend calls
    /// <c>wgpuDeviceCreateRenderPipeline</c> and <c>wgpuDeviceCreateComputePipeline</c>, never their async forms, and
    /// Dawn translates and compiles the shaders (FXC on D3D12) inside those calls. A pipeline's time is that whole call,
    /// shader modules and layouts included. Its cache outcome comes from the lookups Dawn made of the
    /// <see cref="WebGpuRendererOptions.PipelineCache"/> during it; without one it is unknown.</remarks>
    public PipelineCreationLog PipelineCreations { get; } = new();

    public PipelineHandle CreatePipeline(in PipelineDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var started = Stopwatch.GetTimestamp();
        var lookups = _device.CacheLookups;
        var handle = CreatePipelineCore(in desc, out var built);
        if (built)
        {
            ReportPipeline(desc.WritesColor ? PipelineKind.Render : PipelineKind.DepthOnly, null, desc.VertexEntryPoint,
                desc.FragmentShader.IsValid ? desc.FragmentEntryPoint : null, started, lookups);
        }
        return handle;
    }

    private PipelineHandle CreatePipelineCore(in PipelineDesc desc, out bool built)
    {
        // Cache the native WebGPU pipeline below the public handle layer so two calls with the
        // same content share the GPU compile, but each caller gets a distinct PipelineHandle.
        // First DestroyPipeline doesn't invalidate the second handle — matches the contract of
        // every other resource type (BufferHandle, TextureHandle, ShaderHandle).
        var vertex = _device.ResolveShader(desc.VertexShader);
        var fragment = desc.FragmentShader.IsValid ? _device.ResolveShader(desc.FragmentShader) : null;
        var descriptor = desc;
        var building = false;
        var lease = _pipelineCache.Acquire(desc, vertex, fragment, () =>
        {
            building = true;
            return _device.BuildNativePipeline(descriptor);
        });
        built = building;
        try
        {
            var handle = _device.RegisterPipeline(lease.Value.Native);
            _pipelineLeases.Add(handle, lease);
            _pipelineHasDepth[handle] = desc.DepthStencilFormat is not null;
            return handle;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    /// <summary>Creates a cached pipeline using the shader's reflected vertex layout and requested
    /// primitive topology.</summary>
    public PipelineHandle CreatePipeline(
        in ShaderProgramDesc program,
        TextureFormat colorFormat,
        PrimitiveTopology topology = PrimitiveTopology.TriangleList,
        IndexFormat stripIndexFormat = IndexFormat.Uint16,
        TextureFormat? depthStencilFormat = null,
        BlendMode blend = BlendMode.Opaque,
        bool depthWriteEnabled = true,
        CompareFunction depthCompare = CompareFunction.Less,
        // Programs can share modules across passes or provide linear and sRGB output variants.
        string? fragmentEntryPoint = null,
        // The vertex-side twin of fragmentEntryPoint, for programs authoring more than one vertex
        // entry (rigid vs skinned). Selecting the module also selects its reflected vertex layout:
        // the two must move together, or one entry point's stride is fed to another's attributes
        // and the draw produces nothing without erroring.
        string? vertexEntryPoint = null,
        CullMode cullMode = CullMode.None,
        FrontFace frontFace = FrontFace.CounterClockwise,
        ReadOnlyMemory<TextureFormat> additionalColorFormats = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var started = Stopwatch.GetTimestamp();
        var lookups = _device.CacheLookups;
        if (additionalColorFormats.Length >= RenderPassDesc.MaxColorAttachments)
            throw new ArgumentException(
                $"At most {RenderPassDesc.MaxColorAttachments} color targets per pipeline (got {additionalColorFormats.Length + 1}).",
                nameof(additionalColorFormats));

        ShaderModuleDesc? vsModule = null;
        ShaderModuleDesc? fsModule = null;
        foreach (var m in program.Modules)
        {
            if ((m.Stage & ShaderStage.Vertex) != 0)
            {
                // Match the fragment rule: adding a later entry point must not change the default selection.
                if (vertexEntryPoint is null && vsModule is null) vsModule = m;
                else if (vertexEntryPoint is not null && string.Equals(m.EntryPoint, vertexEntryPoint, StringComparison.Ordinal)) vsModule = m;
            }
            if ((m.Stage & ShaderStage.Fragment) != 0)
            {
                // Multi-fragment-entry programs (e.g. linear vs sRGB-encoding variants) select by
                // name; without a selector the first fragment module wins.
                if (fragmentEntryPoint is null && fsModule is null) fsModule = m;
                else if (fragmentEntryPoint is not null && string.Equals(m.EntryPoint, fragmentEntryPoint, StringComparison.Ordinal)) fsModule = m;
            }
        }
        if (vsModule is null)
            throw new InvalidOperationException(vertexEntryPoint is null
                ? "ShaderProgramDesc has no vertex module."
                : $"ShaderProgramDesc has no vertex module named '{vertexEntryPoint}'.");
        if (fsModule is null)
            throw new InvalidOperationException(fragmentEntryPoint is null
                ? "ShaderProgramDesc has no fragment module."
                : $"ShaderProgramDesc has no fragment module named '{fragmentEntryPoint}'.");

        // Temporary shader handles belong to this helper; release them after pipeline creation.
        // Keep both module allocations inside try so partial failures are cleaned up. Native
        // modules remain cache/pipeline-owned.
        ShaderHandle vsHandle = default;
        ShaderHandle fsHandle = default;
        try
        {
            vsHandle = _device.CreateShaderModule(vsModule);
            fsHandle = _device.CreateShaderModule(fsModule);

            var pipelineDesc = new PipelineDesc
            {
                Name = "ShaderProgramPipeline",
                VertexShader = vsHandle,
                VertexEntryPoint = vsModule.EntryPoint,
                FragmentShader = fsHandle,
                FragmentEntryPoint = fsModule.EntryPoint,
                // The chosen entry point's own layout, falling back to the program-level one for
                // single-vertex-entry programs (and for hand-built ShaderProgramDescs, which carry
                // no per-entry map).
                VertexLayouts = program.VertexBuffersByEntryPoint.TryGetValue(vsModule.EntryPoint, out var perEntry)
                    ? perEntry
                    : program.VertexBuffers,
                Topology = topology,
                StripIndexFormat = stripIndexFormat,
                ColorFormat = colorFormat,
                AdditionalColorFormats = additionalColorFormats,
                DepthStencilFormat = depthStencilFormat,
                DepthWriteEnabled = depthWriteEnabled,
                DepthCompare = depthCompare,
                Blend = blend,
                Cull = cullMode,
                FrontFace = frontFace,
                Layout = program.Layout,
            };
            var handle = CreatePipelineCore(in pipelineDesc, out var built);
            if (built) ReportPipeline(PipelineKind.Render, program.Name, vsModule.EntryPoint, fsModule.EntryPoint, started, lookups);
            return handle;
        }
        finally
        {
            if (vsHandle.IsValid) DestroyShader(vsHandle);
            if (fsHandle.IsValid) DestroyShader(fsHandle);
        }
    }

    /// <summary>Build a DEPTH-ONLY pipeline (vertex + depth-stencil, no fragment stage / no color
    /// target) — the shadow-caster path. <paramref name="vertexLayouts"/> overrides the program's
    /// reflected vertex layout so the caster can read position from the full interleaved mesh
    /// buffer (its shadow shader declares only location 0).</summary>
    public PipelineHandle CreateDepthOnlyPipeline(
        in ShaderProgramDesc program,
        TextureFormat depthStencilFormat,
        ReadOnlyMemory<VertexBufferLayoutDesc> vertexLayouts,
        CompareFunction depthCompare = CompareFunction.Less,
        // As in CreatePipeline: a depth-only program may author a rigid and a skinned caster.
        string? vertexEntryPoint = null,
        CullMode cullMode = CullMode.None,
        string? fragmentEntryPoint = null,
        FrontFace frontFace = FrontFace.CounterClockwise)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var started = Stopwatch.GetTimestamp();
        var lookups = _device.CacheLookups;

        ShaderModuleDesc? vsModule = null;
        ShaderModuleDesc? fsModule = null;
        foreach (var m in program.Modules)
        {
            if ((m.Stage & ShaderStage.Fragment) != 0 && fragmentEntryPoint is not null
                && string.Equals(m.EntryPoint, fragmentEntryPoint, StringComparison.Ordinal)) fsModule = m;
            if ((m.Stage & ShaderStage.Vertex) == 0) continue;
            // Use the same default entry point as CreatePipeline.
            if (vertexEntryPoint is null && vsModule is null) vsModule = m;
            else if (vertexEntryPoint is not null && string.Equals(m.EntryPoint, vertexEntryPoint, StringComparison.Ordinal)) vsModule = m;
        }
        if (vsModule is null)
            throw new InvalidOperationException(vertexEntryPoint is null
                ? "Depth-only program has no vertex module."
                : $"Depth-only program has no vertex module named '{vertexEntryPoint}'.");
        if (fragmentEntryPoint is not null && fsModule is null)
            throw new InvalidOperationException($"Depth-only program has no fragment module named '{fragmentEntryPoint}'.");

        ShaderHandle vsHandle = default;
        ShaderHandle fsHandle = default;
        try
        {
            vsHandle = _device.CreateShaderModule(vsModule);
            if (fsModule is not null) fsHandle = _device.CreateShaderModule(fsModule);
            var pipelineDesc = new PipelineDesc
            {
                Name = "DepthOnlyPipeline",
                VertexShader = vsHandle,
                VertexEntryPoint = vsModule.EntryPoint,
                // Without a fragment module there is no fragment stage; with one, it only discards.
                FragmentShader = fsHandle,
                FragmentEntryPoint = fsModule?.EntryPoint ?? string.Empty,
                WritesColor = false,
                VertexLayouts = vertexLayouts,
                Topology = PrimitiveTopology.TriangleList,
                StripIndexFormat = IndexFormat.Uint16,
                ColorFormat = depthStencilFormat,  // ignored (no color target)
                DepthStencilFormat = depthStencilFormat,
                DepthWriteEnabled = true,
                DepthCompare = depthCompare,
                Blend = BlendMode.Opaque,
                Cull = cullMode,
                FrontFace = frontFace,
                Layout = program.Layout,
            };
            var handle = CreatePipelineCore(in pipelineDesc, out var built);
            if (built) ReportPipeline(PipelineKind.DepthOnly, program.Name, vsModule.EntryPoint, fsModule?.EntryPoint, started, lookups);
            return handle;
        }
        finally
        {
            if (vsHandle.IsValid) DestroyShader(vsHandle);
            if (fsHandle.IsValid) DestroyShader(fsHandle);
        }
    }

    public void DestroyPipeline(PipelineHandle handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_device.DetachPipeline(handle)) return;
        if (_pipelineLeases.Remove(handle, out var lease)) lease.Dispose();
        _pipelineHasDepth.Remove(handle);
    }

    public ComputePipelineHandle CreateComputePipeline(in ShaderProgramDesc program, string? entryPoint = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var started = Stopwatch.GetTimestamp();
        var lookups = _device.CacheLookups;

        ShaderModuleDesc? csModule = null;
        foreach (var m in program.Modules)
        {
            if ((m.Stage & ShaderStage.Compute) == 0) continue;
            // Same first-wins/named-selector rule as the render path's entry points.
            if (entryPoint is null && csModule is null) csModule = m;
            else if (entryPoint is not null && string.Equals(m.EntryPoint, entryPoint, StringComparison.Ordinal)) csModule = m;
        }
        if (csModule is null)
            throw new InvalidOperationException(entryPoint is null
                ? "ShaderProgramDesc has no compute module."
                : $"ShaderProgramDesc has no compute module named '{entryPoint}'.");

        // Release the temporary shader handle after construction; the compute pipeline retains
        // its own module lease. Compute pipelines themselves are not content-cached.
        ShaderHandle csHandle = default;
        try
        {
            csHandle = _device.CreateShaderModule(csModule);
            var resource = _device.BuildNativeComputePipeline(csHandle, csModule.EntryPoint, program.Layout);
            ComputePipelineHandle handle;
            try
            {
                handle = _device.RegisterComputePipeline(resource);
            }
            catch
            {
                resource.Dispose();
                throw;
            }
            ReportPipeline(PipelineKind.Compute, program.Name, csModule.EntryPoint, null, started, lookups);
            return handle;
        }
        finally
        {
            if (csHandle.IsValid) DestroyShader(csHandle);
        }
    }

    private void ReportPipeline(PipelineKind kind, string? program, string? entryPoint, string? fragmentEntryPoint, long started,
        (long Hits, long Misses) before)
    {
        var (hits, misses) = _device.CacheLookups;
        PipelineCreations.Record(kind, program, entryPoint, fragmentEntryPoint, Stopwatch.GetElapsedTime(started),
            (hits - before.Hits, misses - before.Misses) switch
            {
                (0, 0) => PipelineCacheOutcome.Unknown,
                (_, 0) => PipelineCacheOutcome.Hit,
                (0, _) => PipelineCacheOutcome.Miss,
                _ => PipelineCacheOutcome.Partial,
            });
    }

    public void DestroyComputePipeline(ComputePipelineHandle handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // Unlike render pipelines there is no content cache: detaching drops the only managed
        // reference. Safe — WebGPU pipelines have no explicit destroy, and Dawn refcounts
        // in-flight GPU use until the queue drains.
        _device.DetachComputePipeline(handle);
    }

    // -------- Command stream submission --------

    /// <summary>The raw WebGPUSharp device, for subsystems that record their own passes through
    /// <see cref="WebGpuHostPass"/> (they need it to create pipelines/buffers/textures). Treat as
    /// read-only infrastructure — resource lifetime stays with the creating subsystem.</summary>
    public WebGpuSharp.Device NativeDevice
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _device.Device;
        }
    }

    /// <summary><see cref="ColorFormat"/> in WebGPUSharp's vocabulary — the other half of what an
    /// <see cref="WebGpuHostPass"/> subsystem needs, since its pipeline's color target must match the
    /// backbuffer or the backend rejects it at draw time. Without this a host has to maintain its
    /// own copy of the engine-to-WebGPU format table to wire up a subsystem it does not otherwise
    /// have to understand.</summary>
    public WebGpuSharp.TextureFormat NativeColorFormat
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return Internal.FormatConversions.ToWgpu(_target.ColorFormat);
        }
    }

    /// <summary>Submit a recorded <see cref="RenderCommandStream"/>. Acquires the backbuffer view,
    /// walks every <see cref="RenderCommand"/>, dispatches to WebGPU and presents (when windowed).</summary>
    public void Submit(in RenderCommandStream stream) => TrySubmit(in stream);

    /// <inheritdoc/>
    /// <remarks>False when the surface reports itself lost or outdated: it is reconfigured for the
    /// next frame, and this one is dropped without running.</remarks>
    public bool TrySubmit(in RenderCommandStream stream)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // Before acquiring: a malformed stream must not consume a swapchain image.
        RenderCommandStreamValidator.Validate(in stream, allowBackbuffer: true, _pipelineHasDepth);

        if (!TryAcquireBackbufferView(out var view)) return false;

        var (encoder, rawEncoder) = CreateCommandEncoder();
        var timedPasses = ExecuteStream(in stream, encoder, rawEncoder, view, timed: true);
        ResolveTimings(encoder, timedPasses);
        // AFTER the overlay, so a capture is what the frame actually shows rather than the scene
        // without its UI — and before Finish, so the copy rides the frame's own command buffer.
        var pending = RecordPendingCaptures(encoder);
        SubmitAndPresent(encoder.Finish(), pending);
        return true;
    }

    /// <summary>Synchronously reads a persistent headless target as top-down, tightly packed
    /// BGRA8.</summary>
    /// <remarks>Blocks on GPU completion. Swapchain textures expire at presentation; use
    /// CaptureFrameAsync for windowed captures.</remarks>
    public byte[] ReadbackColor(out uint width, out uint height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var readable = _target.Readable
            ?? throw new InvalidOperationException(
                "ReadbackColor needs a target that can be copied out of. A surface's swapchain "
                + "texture is not CopySrc; build the renderer from a headless SurfaceDescriptor.");

        width = _target.Width;
        height = _target.Height;
        const uint bytesPerPixel = 4;
        var unpaddedBytesPerRow = width * bytesPerPixel;
        // WebGPU requires a texture→buffer copy's BytesPerRow to be a multiple of 256.
        var paddedBytesPerRow = (unpaddedBytesPerRow + 255u) & ~255u;
        var bufferSize = (ulong)paddedBytesPerRow * height;

        var readback = _device.Device.CreateBuffer(new WebGpuSharp.BufferDescriptor
        {
            Label = "ParadiseReadback",
            Size = bufferSize,
            // MapRead may only be combined with CopyDst (WebGPU usage-validity rule).
            Usage = WebGpuSharp.BufferUsage.MapRead | WebGpuSharp.BufferUsage.CopyDst,
            MappedAtCreation = false,
        }) ?? throw new InvalidOperationException("Readback buffer creation returned null.");

        var encoder = _device.Device.CreateCommandEncoder();
        var source = new WebGpuSharp.TexelCopyTextureInfo { Texture = readable, MipLevel = 0 };
        var destination = new WebGpuSharp.TexelCopyBufferInfo
        {
            Buffer = readback,
            Layout = new WebGpuSharp.TexelCopyBufferLayout
            {
                Offset = 0,
                BytesPerRow = paddedBytesPerRow,
                RowsPerImage = height,
            },
        };
        var copySize = new WgExtent3D(width, height, 1);
        encoder.CopyTextureToBuffer(in source, in destination, in copySize);
        _device.Queue.Submit(encoder.Finish());

        var rows = height;
        var pixels = new byte[unpaddedBytesPerRow * rows];
        var rowStride = paddedBytesPerRow;
        var tightStride = unpaddedBytesPerRow;
        // Destroy the staging buffer no matter what — a map timeout or a copy exception in this
        // window must not leak it, since this method is called repeatedly (--screenshot, tests).
        try
        {
            // Wait for the copy to land, then synchronously map and un-pad each row into a tight buffer.
            _device.Queue.OnSubmittedWorkSync(ReadbackTimeoutNs);
            readback.MapSync(WebGpuSharp.MapMode.Read, 0, (nuint)bufferSize, ReadbackTimeoutNs);
            readback.GetConstMappedRange(0, (nuint)bufferSize, (ReadOnlySpan<byte> mapped) =>
            {
                for (var y = 0u; y < rows; y++)
                    mapped.Slice((int)(y * rowStride), (int)tightStride)
                          .CopyTo(pixels.AsSpan((int)(y * tightStride)));
            });
        }
        finally
        {
            // Release the mapped range before destroying its staging buffer.
            if (readback.GetMapState() == WebGpuSharp.BufferMapState.Mapped) readback.Unmap();
            readback.Destroy();
        }
        return pixels;
    }

    /// <summary>Queues capture of the next rendered frame, including its overlay.</summary>
    /// <remarks>Callable from any thread. The render thread records the copy before presentation;
    /// the task completes after GPU completion and staging-buffer mapping.</remarks>
    /// <exception cref="NotSupportedException">This renderer's target cannot be copied from. For a
    /// window that means it was not constructed with <c>allowCapture: true</c>, or the surface does
    /// not advertise <c>CopySrc</c>. Thrown rather than returned as a faulted task, because it is a
    /// fact about the renderer that is true before the call and will not change by
    /// retrying.</exception>
    public Task<ColorReadback> CaptureFrameAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_target.SupportsCapture)
        {
            throw new NotSupportedException(
                "This target cannot be captured. A window must be built with allowCapture: true "
                + "and the surface must advertise CopySrc.");
        }

        var request = new TaskCompletionSource<ColorReadback>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        if (cancellationToken.CanBeCanceled)
        {
            // Released when the request settles. A fresh token per call would not care, but a
            // long-lived source reused across a recording session would otherwise accumulate a
            // registration per capture for the renderer's lifetime.
            var registration = cancellationToken.Register(
                static state => ((TaskCompletionSource<ColorReadback>)state!).TrySetCanceled(), request);
            request.Task.ContinueWith(
                static (_, state) => ((CancellationTokenRegistration)state!).Dispose(),
                registration,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        // Queue acceptance is atomic with closure; checking _disposed separately could strand the
        // request. Throw from the queue result rather than an advisory flag.
#pragma warning disable CA1513
        if (!_captureRequests.TryEnqueue(request))
        {
            throw new ObjectDisposedException(nameof(WebGpuRenderer));
        }
#pragma warning restore CA1513
        return request.Task;
    }

    /// <summary>Whether this renderer may be asked for a frame — see
    /// <see cref="CaptureFrameAsync"/> for why a window has to opt in.</summary>
    public bool CanCaptureFrame => _target.SupportsCapture;

    /// <summary>Drain the request queue onto this frame's encoder. Returns the staging buffers and
    /// the requests waiting on them, or null when nothing was asked for — the common case, which
    /// costs one queue check.</summary>
    private List<(TaskCompletionSource<ColorReadback> Request, WgBuffer Staging, uint Width, uint Height, uint PaddedRow)>?
        RecordPendingCaptures(WgCommandEncoder encoder)
    {
        if (_captureRequests.IsEmpty || _target.CurrentTexture is not { } texture)
        {
            return null;
        }

        List<(TaskCompletionSource<ColorReadback>, WgBuffer, uint, uint, uint)>? pending = null;
        while (_captureRequests.TryDequeue(out var request))
        {
            // Already cancelled while queued: no copy, no buffer.
            if (request.Task.IsCompleted)
            {
                continue;
            }

            var width = _target.Width;
            var height = _target.Height;
            var paddedRow = (width * 4u + 255u) & ~255u;
            var staging = _device.Device.CreateBuffer(new WebGpuSharp.BufferDescriptor
            {
                Label = "ParadiseCaptureStaging",
                Size = (ulong)paddedRow * height,
                Usage = WebGpuSharp.BufferUsage.MapRead | WebGpuSharp.BufferUsage.CopyDst,
                MappedAtCreation = false,
            });
            if (staging is null)
            {
                request.TrySetException(new InvalidOperationException("Capture staging buffer creation returned null."));
                continue;
            }

            var source = new WebGpuSharp.TexelCopyTextureInfo { Texture = texture, MipLevel = 0 };
            var destination = new WebGpuSharp.TexelCopyBufferInfo
            {
                Buffer = staging,
                Layout = new WebGpuSharp.TexelCopyBufferLayout
                {
                    Offset = 0,
                    BytesPerRow = paddedRow,
                    RowsPerImage = height,
                },
            };
            encoder.CopyTextureToBuffer(in source, in destination, new WgExtent3D(width, height, 1));
            (pending ??= []).Add((request, staging, width, height, paddedRow));
        }

        return pending;
    }

    /// <summary>Map each staged copy and complete its request. Synchronous per capture, which is
    /// what keeps this free of a device-event pump: a capture is rare and deliberate, so paying a
    /// stall on the frame that serves one is cheaper than ticking the instance every frame forever
    /// to service callbacks that almost never exist.</summary>
    internal void CompletePendingCaptures(
        List<(TaskCompletionSource<ColorReadback> Request, WgBuffer Staging, uint Width, uint Height, uint PaddedRow)>? pending,
        Action? waitForSubmittedWork = null, Action<WgBuffer>? destroyStaging = null)
    {
        if (pending is null)
        {
            return;
        }

        // ONE wait for the whole frame: every copy in `pending` rode the same command buffer, which
        // has already been submitted, so waiting again per capture buys nothing.
        var timeoutNs = ReadbackTimeoutNs;
        try
        {
            if (waitForSubmittedWork is null) _device.Queue.OnSubmittedWorkSync(timeoutNs);
            else waitForSubmittedWork();
        }
        catch (Exception error)
        {
            FailPendingCaptures(pending, error, destroyStaging);
            throw;
        }

        foreach (var (request, staging, width, height, paddedRow) in pending)
        {
            try
            {
                var size = (nuint)((ulong)paddedRow * height);
                staging.MapSync(WebGpuSharp.MapMode.Read, 0, size, ReadbackTimeoutNs);
                var tight = width * 4u;
                var pixels = new byte[tight * height];
                staging.GetConstMappedRange(0, size, (ReadOnlySpan<byte> mapped) =>
                {
                    for (var y = 0u; y < height; y++)
                    {
                        mapped.Slice((int)(y * paddedRow), (int)tight).CopyTo(pixels.AsSpan((int)(y * tight)));
                    }
                });
                request.TrySetResult(new ColorReadback(pixels, width, height));
            }
            catch (Exception ex)
            {
                request.TrySetException(ex);
            }
            finally
            {
                if (staging.GetMapState() == WebGpuSharp.BufferMapState.Mapped) staging.Unmap();
                staging.Destroy();
            }
        }
    }

    /// <summary>Fails every capture recorded on a frame that will not complete, then destroys their
    /// staging buffers. Returns normally when cleanup succeeds, so the caller rethrows
    /// <paramref name="error"/> as it was; throws an <see cref="AggregateException"/> led by
    /// <paramref name="error"/> when a staging buffer cannot be destroyed.</summary>
    /// <remarks>These requests already left CaptureQueue, so renderer disposal cannot settle them.
    /// Every request is settled before any cleanup runs.</remarks>
    internal static void FailPendingCaptures(
        List<(TaskCompletionSource<ColorReadback> Request, WgBuffer Staging, uint Width, uint Height, uint PaddedRow)>? pending,
        Exception error, Action<WgBuffer>? destroyStaging = null)
    {
        if (pending is null)
        {
            return;
        }

        foreach (var (request, _, _, _, _) in pending) request.TrySetException(error);
        List<Exception>? failures = null;
        foreach (var (_, staging, _, _, _) in pending)
        {
            try
            {
                if (destroyStaging is null) staging.Destroy();
                else destroyStaging(staging);
            }
            catch (Exception cleanupError)
            {
                (failures ??= [error]).Add(cleanupError);
            }
        }
        if (failures is not null) throw new AggregateException("Capture completion and cleanup failed.", failures);
    }

    /// <returns>How many passes were timed (0 unless <paramref name="timed"/> and timing is on).</returns>
    /// <remarks>The stream was validated by <see cref="RenderCommandStreamValidator"/>; only native concerns
    /// (stale handles, callback types) can still throw here.</remarks>
    private int ExecuteStream(
        in RenderCommandStream stream, WgCommandEncoder encoder, WgCommandEncoderHandle rawEncoder, WgTextureViewHandle backbuffer, bool timed = false)
    {
        var passes = stream.Passes.Span;
        var commands = stream.Commands.Span;
        if (timed) _hostTimingSlots.Clear();
        var passOrdinal = 0;
        var timedPasses = 0;

        WgRenderPassEncoder? activePass = null;
        // Compute passes get a parallel local: WgComputePassEncoder is an unrelated struct type,
        // and the stream validation guarantees at most one of the two is open.
        WgComputePassEncoder? activeComputePass = null;
        try
        {
            for (var i = 0; i < commands.Length; i++)
            {
                ref readonly var cmd = ref commands[i];
                switch (cmd.Kind)
                {
                    case RenderCommandKind.HostPass:
                    {
                        var host = stream.HostPasses.Span[cmd.HostPass.CallbackIndex];
                        if (host.Callback is not WebGpuHostPass callback)
                            throw new NotSupportedException("Host callback does not support WebGPU.");
                        var target = host.Target.IsValid ? _device.ResolveTextureView(host.Target)
                            : !WgTextureViewHandle.IsNull(backbuffer) ? _target.CurrentView
                            : throw new InvalidOperationException("SubmitOffscreen host callbacks require an explicit target.");
                        // Native callbacks own their passes; preserve their ordinal but report no timing.
                        if (timed) _hostTimingSlots.Add(passOrdinal);
                        if (timed && TimestampsFor(passOrdinal) is not null) timedPasses = passOrdinal + 1;
                        passOrdinal++;
                        callback.Record(encoder, target);
                        break;
                    }
                    case RenderCommandKind.BeginPass:
                    {
                        var passIndex = cmd.BeginPass.PassIndex;
                        var timing = timed ? TimestampsFor(passOrdinal) : null;
                        if (timing is not null) timedPasses = passOrdinal + 1;
                        passOrdinal++;
                        activePass = BeginPass(rawEncoder, passes[passIndex], backbuffer, timing);
                        break;
                    }
                    case RenderCommandKind.EndPass:
                    {
                        // Clear activePass before End: if End throws, finally must not end the same
                        // native encoder twice.
                        var passToEnd = activePass;
                        activePass = null;
                        passToEnd?.End();
                        break;
                    }
                    case RenderCommandKind.SetPipeline:
                    {
                        var pass = RequireActiveRenderPass(activePass, activeComputePass);
                        pass.SetPipeline(_device.ResolvePipeline(cmd.SetPipeline.Pipeline));
                        break;
                    }
                    case RenderCommandKind.SetVertexBuffer:
                    {
                        var pass = RequireActiveRenderPass(activePass, activeComputePass);
                        var p = cmd.SetVertexBuffer;
                        pass.SetVertexBuffer(p.Slot, _device.ResolveBuffer(p.Buffer), p.Offset, p.Size);
                        break;
                    }
                    case RenderCommandKind.SetIndexBuffer:
                    {
                        var pass = RequireActiveRenderPass(activePass, activeComputePass);
                        var p = cmd.SetIndexBuffer;
                        pass.SetIndexBuffer(_device.ResolveBuffer(p.Buffer), FormatConversions.ToWgpu(p.Format), p.Offset, p.Size);
                        break;
                    }
                    case RenderCommandKind.SetBindGroup:
                    {
                        // Pass-kind agnostic: binds into whichever pass is open (the compute
                        // encoder's SetBindGroup has the same two shapes, dynamic offsets included).
                        var p = cmd.SetBindGroup;
                        var native = _device.ResolveBindGroup(p.Group);
                        if (activeComputePass is { } computePass)
                        {
                            if (p.HasDynamicOffset)
                            {
                                ReadOnlySpan<uint> offsets = [p.DynamicOffset];
                                computePass.SetBindGroup(p.GroupIndex, native, offsets);
                            }
                            else
                            {
                                computePass.SetBindGroup(p.GroupIndex, native);
                            }
                            break;
                        }
                        var pass = RequireActiveRenderPass(activePass, activeComputePass);
                        if (p.HasDynamicOffset)
                        {
                            ReadOnlySpan<uint> offsets = [p.DynamicOffset];
                            pass.SetBindGroup(p.GroupIndex, native, offsets);
                        }
                        else
                        {
                            pass.SetBindGroup(p.GroupIndex, native);
                        }
                        break;
                    }
                    case RenderCommandKind.Draw:
                    {
                        var pass = RequireActiveRenderPass(activePass, activeComputePass);
                        var d = cmd.Draw;
                        pass.Draw(d.VertexCount, d.InstanceCount, d.FirstVertex, d.FirstInstance);
                        break;
                    }
                    case RenderCommandKind.DrawIndexed:
                    {
                        var pass = RequireActiveRenderPass(activePass, activeComputePass);
                        var d = cmd.DrawIndexed;
                        pass.DrawIndexed(d.IndexCount, d.InstanceCount, d.FirstIndex, d.BaseVertex, d.FirstInstance);
                        break;
                    }
                    case RenderCommandKind.DrawIndexedIndirect:
                    {
                        var pass = RequireActiveRenderPass(activePass, activeComputePass);
                        var d = cmd.DrawIndexedIndirect;
                        pass.DrawIndexedIndirect(_device.ResolveBuffer(d.Buffer), d.Offset);
                        break;
                    }
                    case RenderCommandKind.MultiDrawIndexedIndirect:
                    {
                        var pass = RequireActiveRenderPass(activePass, activeComputePass);
                        if (!_device.SupportsMultiDrawIndirect)
                            throw new NotSupportedException("The device was not granted multi-draw indirect; check SupportsMultiDrawIndirect.");
                        var d = cmd.MultiDrawIndexedIndirect;
                        DawnNative.MultiDrawIndexedIndirect(pass, _device.ResolveBuffer(d.Buffer), d.Offset, d.DrawCount);
                        break;
                    }
                    case RenderCommandKind.SetViewport:
                    {
                        var pass = RequireActiveRenderPass(activePass, activeComputePass);
                        var v = cmd.SetViewport;
                        pass.SetViewport((uint)v.X, (uint)v.Y, (uint)v.Width, (uint)v.Height, v.MinDepth, v.MaxDepth);
                        break;
                    }
                    case RenderCommandKind.SetScissorRect:
                    {
                        var pass = RequireActiveRenderPass(activePass, activeComputePass);
                        var s = cmd.SetScissorRect;
                        pass.SetScissorRect(s.X, s.Y, s.Width, s.Height);
                        break;
                    }
                    case RenderCommandKind.BeginComputePass:
                    {
                        var computeTiming = timed ? TimestampsFor(passOrdinal) : null;
                        if (computeTiming is not null) timedPasses = passOrdinal + 1;
                        passOrdinal++;
                        if (computeTiming is { } writes)
                        {
                            var computeDesc = new WebGpuSharp.ComputePassDescriptor { Label = "ParadiseComputePass", TimestampWrites = writes };
                            activeComputePass = encoder.BeginComputePass(in computeDesc);
                        }
                        else
                        {
                            activeComputePass = encoder.BeginComputePass();
                        }
                        break;
                    }
                    case RenderCommandKind.EndComputePass:
                    {
                        // Null-before-End for the same double-End reason as EndPass above.
                        var computeToEnd = activeComputePass;
                        activeComputePass = null;
                        computeToEnd?.End();
                        break;
                    }
                    case RenderCommandKind.SetComputePipeline:
                    {
                        var pass = RequireActiveComputePass(activeComputePass, activePass);
                        pass.SetPipeline(_device.ResolveComputePipeline(cmd.SetComputePipeline.Pipeline));
                        break;
                    }
                    case RenderCommandKind.Dispatch:
                    {
                        var pass = RequireActiveComputePass(activeComputePass, activePass);
                        var d = cmd.Dispatch;
                        pass.DispatchWorkgroups(d.WorkgroupCountX, d.WorkgroupCountY, d.WorkgroupCountZ);
                        break;
                    }
                    case RenderCommandKind.MultiDrawIndexedIndirectCount:
                    case RenderCommandKind.DrawMeshTasks:
                    case RenderCommandKind.SetRayTracingPipeline:
                    case RenderCommandKind.TraceRays:
                        throw new NotSupportedException($"WebGPU cannot execute {cmd.Kind}; check the matching IRenderer capability.");
                    default:
                        throw new InvalidOperationException($"Unknown RenderCommandKind '{cmd.Kind}'.");
                }
            }

            activePass = null;
        }
        finally
        {
            // Defensive close on exception so a stale-handle / NotSupportedException mid-pass
            // doesn't leave the native render-pass encoder un-Ended (Dawn requires every
            // BeginRenderPass to be matched with End before the encoder is finished). On the
            // happy path activePass was nulled before the try-block exited.
            activePass?.End();
            activeComputePass?.End();
        }
        return timedPasses;
    }

    private static WgRenderPassEncoder RequireActiveRenderPass(WgRenderPassEncoder? pass, WgComputePassEncoder? computePass) =>
        pass ?? throw new InvalidOperationException(computePass is not null
            ? "Render command issued inside a compute pass — use SetComputePipeline/Dispatch there."
            : "Render command issued outside of an active BeginPass/EndPass scope.");

    private static WgComputePassEncoder RequireActiveComputePass(WgComputePassEncoder? pass, WgRenderPassEncoder? renderPass) =>
        pass ?? throw new InvalidOperationException(renderPass is not null
            ? "Compute command issued inside a render pass — compute commands need a BeginComputePass scope."
            : "Compute command issued outside of an active BeginComputePass/EndComputePass scope.");

    /// <remarks>Begun through the raw descriptor, which every attachment, including a backbuffer known
    /// only by its handle, enters as a handle. It is what WebGPUSharp's managed descriptor marshals to.</remarks>
    private unsafe WgRenderPassEncoder BeginPass(
        WgCommandEncoderHandle encoder, RenderPassDesc pass, WgTextureViewHandle backbuffer, WebGpuSharp.PassTimestampWrites? timing = null)
    {
        // Zero color attachments (a depth-only pass, e.g. a shadow layer fill), or up to
        // MaxColorAttachments, each targeting either the backbuffer (ColorView invalid) or an
        // offscreen texture view (ColorView valid, e.g. the SSAO position pre-pass).
        var colorCount = pass.ColorAttachmentCount;

        // Every attachment stays on the stack instead of an array per pass.
        var colors = stackalloc WebGpuSharp.FFI.RenderPassColorAttachmentFFI[RenderPassDesc.MaxColorAttachments];
        for (var slot = 0; slot < colorCount; slot++)
        {
            var src = pass[slot];
            // Offscreen color target when a ColorView is supplied; otherwise the backbuffer.
            var colorView = src.ColorView.IsValid
            ? WgMarshal.GetHandle(_device.ResolveTextureView(src.ColorView))
            : !WgTextureViewHandle.IsNull(backbuffer) ? backbuffer : throw new InvalidOperationException(
                "SubmitOffscreen streams must render only into explicit ColorView targets — " +
                "this pass targets the backbuffer. Use Submit for the frame's presenting stream.");
            // Reject unmapped enum values instead of silently treating them as Clear/Discard.
            colors[slot] = new WebGpuSharp.FFI.RenderPassColorAttachmentFFI
            {
                View = colorView,
                LoadOp = src.Load switch
                {
                    LoadOp.Load => WgLoadOp.Load,
                    LoadOp.Clear => WgLoadOp.Clear,
                    _ => throw new NotSupportedException($"LoadOp '{src.Load}' has no WebGPU mapping."),
                },
                StoreOp = src.Store switch
                {
                    StoreOp.Store => WgStoreOp.Store,
                    StoreOp.Discard => WgStoreOp.Discard,
                    _ => throw new NotSupportedException($"StoreOp '{src.Store}' has no WebGPU mapping."),
                },
                ClearValue = new WgColor(src.ClearValue.R, src.ClearValue.G, src.ClearValue.B, src.ClearValue.A),
            };
        }

        var depthAttachment = default(WebGpuSharp.FFI.RenderPassDepthStencilAttachmentFFI);
        var hasDepth = false;
        if (pass.Depth is { } depth)
        {
            hasDepth = true;
            // Render into an explicit view when provided (one layer of a depth array), else the
            // texture's default view. DepthTexture always identifies the underlying resource.
            var depthView = depth.DepthView.IsValid
                ? _device.ResolveTextureView(depth.DepthView)
                : _device.ResolveTexture(depth.DepthTexture).View;
            depthAttachment = new WebGpuSharp.FFI.RenderPassDepthStencilAttachmentFFI
            {
                View = WgMarshal.GetHandle(depthView),
                DepthLoadOp = depth.DepthLoad switch
                {
                    LoadOp.Load => WgLoadOp.Load,
                    LoadOp.Clear => WgLoadOp.Clear,
                    _ => throw new NotSupportedException($"LoadOp '{depth.DepthLoad}' has no WebGPU mapping."),
                },
                DepthStoreOp = depth.DepthStore switch
                {
                    StoreOp.Store => WgStoreOp.Store,
                    StoreOp.Discard => WgStoreOp.Discard,
                    _ => throw new NotSupportedException($"StoreOp '{depth.DepthStore}' has no WebGPU mapping."),
                },
                DepthClearValue = depth.ClearDepth,
            };
        }

        var timestamps = default(WebGpuSharp.FFI.PassTimestampWritesFFI);
        if (timing is { } writes)
        {
            timestamps = new WebGpuSharp.FFI.PassTimestampWritesFFI
            {
                QuerySet = WgMarshal.GetHandle(writes.QuerySet),
                BeginningOfPassWriteIndex = writes.BeginningOfPassWriteIndex,
                EndOfPassWriteIndex = writes.EndOfPassWriteIndex,
            };
        }

        var label = colorCount == 0 ? "ParadiseDepthPass"u8 : "ParadiseRenderPass"u8;
        fixed (byte* labelBytes = label)
        {
            var desc = new WebGpuSharp.FFI.RenderPassDescriptorFFI
            {
                Label = WebGpuSharp.FFI.StringViewFFI.CreateExplicitlySized(labelBytes, label.Length),
                ColorAttachmentCount = (nuint)colorCount,
                ColorAttachments = colorCount == 0 ? null : colors,
                DepthStencilAttachment = hasDepth ? &depthAttachment : null,
                TimestampWrites = timing is null ? null : &timestamps,
            };
            return encoder.BeginRenderPass(in desc).ToSafeHandle();
        }
    }

    private bool TryAcquireBackbufferView(out WgTextureViewHandle view) => _target.TryAcquireView(out view);

    /// <summary>Source-compatible forwarder to <see cref="ShaderProgramLoader.Load"/>.</summary>
    /// <remarks>New callers should use the backend-neutral loader directly.</remarks>
    public static ShaderProgramDesc LoadShaderProgram(Assembly assembly, string logicalNamePrefix) =>
        ShaderProgramLoader.Load(assembly, logicalNamePrefix);

    /// <summary>Exposes live shader slots to tests that check repeated pipeline creation for leaks.</summary>
    internal int ShaderSlotCountForTest => _device.Shaders.Count;

    internal int PipelineCacheCountForTest => _pipelineCache.Count;

    /// <summary>Test-only access to observe detached native wrappers without rooting them.</summary>
    internal WebGpuDevice DeviceForTest => _device;

    public void Dispose()
    {
        DisposeTimings();
        // Gate the main resource teardown; timing-resource cleanup above is outside this gate.
        // _disposed remains the advisory flag used by public guards.
        if (Interlocked.Exchange(ref _disposeGate, 1) != 0) return;
        _disposed = true;
        // Closed before anything else is torn down: nothing queued can ever be served now, and the
        // queue refuses arrivals from here on, so no request can be stranded by landing late.
        _captureRequests.CloseAndFault(new ObjectDisposedException(
            nameof(WebGpuRenderer), "The renderer was disposed before a frame could serve this capture."));
        foreach (var lease in _pipelineLeases.Values) lease.Dispose();
        _pipelineLeases.Clear();
        _pipelineHasDepth.Clear();
        _pipelineCache.Clear();
        _target.Dispose();
        _device.Dispose();
    }
}
