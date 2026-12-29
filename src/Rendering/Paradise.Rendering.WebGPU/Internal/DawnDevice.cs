using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Paradise.WebGPU;
using static Paradise.Rendering.WebGPU.Internal.DawnInterop;

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>Requests a device with Dawn's toggles and an optional <see cref="IWebGpuPipelineCache"/>, and logs its
/// uncaptured errors and its loss.</summary>
/// <remarks>
/// Through Dawn's C API (<see cref="DawnInterop"/>), since Paradise.WebGPU's descriptor takes neither of Dawn's chained
/// <c>DawnTogglesDescriptor</c> and <c>DawnCacheDeviceDescriptor</c>.
/// Dawn may call these callbacks on any thread. Each device's sink is looked up by an id rather than
/// a <see cref="GCHandle"/>, so a callback after the device is disposed finds nothing instead of a
/// freed handle.
/// </remarks>
internal static unsafe class DawnDevice
{
    /// <summary>What one device's callbacks reach.</summary>
    internal sealed class Sink(ILogger logger, IWebGpuPipelineCache? cache)
    {
        public ILogger Logger { get; } = logger;
        public IWebGpuPipelineCache? Cache { get; } = cache;
        public int CacheFailures;

        // Lookups the cache answered and lookups it could not, which pipeline reports tell apart. Dawn looks
        // up on the thread that builds the pipeline: the render thread, or one of Dawn's workers for an
        // asynchronous build (PipelineBuilder).
        public long CacheHits;
        public long CacheMisses;
    }

    private sealed class Requested
    {
        public RequestDeviceResult Result;
    }

    private static readonly ConcurrentDictionary<nint, Sink> s_sinks = new();
    private static readonly ConcurrentDictionary<nint, Requested> s_requests = new();
    private static long s_nextId;

    /// <summary>Requests the device; returns it, for the caller to release, with the id of its sink, which
    /// <see cref="Release"/> frees.</summary>
    /// <param name="skipShaderOptimizations">Enables Dawn's <c>d3d_skip_shader_optimizations</c> device toggle, which has
    /// FXC compile with <c>D3DCOMPILE_SKIP_OPTIMIZATION</c>.</param>
    /// <param name="maxSampledTexturesPerShaderStage">The one limit raised over WebGPU's defaults: Dawn refuses the device
    /// when it is more than the adapter offers.</param>
    /// <param name="useDxc">Sets Dawn's <c>use_dxc</c> toggle on (true) or off (false) for this device; null leaves it as
    /// the adapter has it. A library built without DXC forces it off whatever is asked.</param>
    public static (Device Device, nint SinkId) Request(Instance instance, Adapter adapter, ReadOnlySpan<FeatureName> features,
        Sink sink, ulong timeoutNs, uint maxSampledTexturesPerShaderStage, bool skipShaderOptimizations = false, bool? useDxc = null)
    {
        var id = (nint)Interlocked.Increment(ref s_nextId);
        s_sinks[id] = sink;
        var requested = new Requested();
        s_requests[id] = requested;
        try
        {
            var label = "Paradise.Rendering.WebGPU"u8;
            var skipOptimizations = "d3d_skip_shader_optimizations\0"u8;
            var dxc = "use_dxc\0"u8;
            fixed (byte* labelPtr = label)
            fixed (FeatureName* featurePtr = features)
            fixed (byte* skipOptimizationsPtr = skipOptimizations)
            fixed (byte* dxcPtr = dxc)
            {
                // Every other limit stays undefined, which asks for its default.
                var limits = NativeLimits.Undefined;
                limits.MaxSampledTexturesPerShaderStage = maxSampledTexturesPerShaderStage;
                var descriptor = new NativeDeviceDescriptor
                {
                    Label = new NativeStringView { Data = labelPtr, Length = (nuint)label.Length },
                    RequiredFeatureCount = (nuint)features.Length,
                    RequiredFeatures = featurePtr,
                    RequiredLimits = &limits,
                    DefaultQueue = new NativeQueueDescriptor { Label = NativeStringView.Null },
                    DeviceLostCallbackInfo = new NativeCallbackInfo
                    {
                        Mode = CallbackMode.AllowSpontaneous,
                        Callback = (delegate* unmanaged[Cdecl]<nint*, DeviceLostReason, NativeStringView, void*, void*, void>)&OnDeviceLost,
                        Userdata1 = (void*)id,
                    },
                    UncapturedErrorCallbackInfo = new NativeModelessCallbackInfo
                    {
                        Callback = (delegate* unmanaged[Cdecl]<nint*, ErrorType, NativeStringView, void*, void*, void>)&OnUncapturedError,
                        Userdata1 = (void*)id,
                    },
                };

                var cache = new NativeCacheDeviceDescriptor
                {
                    Chain = new NativeChainedStruct { SType = CacheDeviceDescriptorType },
                    IsolationKey = NativeStringView.Null,
                    Load = new NativeModelessCallbackInfo
                    {
                        Callback = (delegate* unmanaged[Cdecl]<nuint, byte*, nuint, byte*, void*, void*, nuint>)&OnLoad,
                        Userdata1 = (void*)id,
                    },
                    Store = new NativeModelessCallbackInfo
                    {
                        Callback = (delegate* unmanaged[Cdecl]<nuint, byte*, nuint, byte*, void*, void*, void>)&OnStore,
                        Userdata1 = (void*)id,
                    },
                };
                if (sink.Cache is not null) descriptor.NextInChain = &cache.Chain;

                // use_dxc is an adapter's toggle, which a device may set for itself unless the adapter forced it.
                var enabledToggles = stackalloc byte*[2];
                var disabledToggles = stackalloc byte*[1];
                nuint enabled = 0, disabled = 0;
                if (skipShaderOptimizations) enabledToggles[enabled++] = skipOptimizationsPtr;
                if (useDxc == true) enabledToggles[enabled++] = dxcPtr;
                if (useDxc == false) disabledToggles[disabled++] = dxcPtr;
                var toggles = new NativeTogglesDescriptor
                {
                    Chain = new NativeChainedStruct { SType = TogglesDescriptorType, Next = descriptor.NextInChain },
                    EnabledToggleCount = enabled,
                    EnabledToggles = enabledToggles,
                    DisabledToggleCount = disabled,
                    DisabledToggles = disabledToggles,
                };
                if (enabled + disabled > 0) descriptor.NextInChain = &toggles.Chain;

                var future = AdapterRequestDevice(adapter.Handle, &descriptor, new NativeCallbackInfo
                {
                    Mode = CallbackMode.WaitAnyOnly,
                    Callback = (delegate* unmanaged[Cdecl]<RequestDeviceStatus, nint, NativeStringView, void*, void*, void>)&OnRequested,
                    Userdata1 = (void*)id,
                });
                if (!NativeWait.Poll(instance, future.ToFuture(), timeoutNs))
                    throw new InvalidOperationException($"WebGPU device request did not complete within {timeoutNs / 1e9:0.#} s.");
            }
            if (!requested.Result.TryGetValue(out var device))
                throw new InvalidOperationException($"WebGPU device creation failed ({requested.Result.Status}): {requested.Result.Message}");
            return (device, id);
        }
        catch
        {
            s_sinks.TryRemove(id, out _);
            throw;
        }
        finally
        {
            s_requests.TryRemove(id, out _);
        }
    }

    /// <summary>Stops a device's callbacks from reaching its sink.</summary>
    public static void Release(nint sinkId) => s_sinks.TryRemove(sinkId, out _);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnRequested(RequestDeviceStatus status, nint device, NativeStringView message, void* userdata1, void* userdata2)
    {
        try
        {
            if (s_requests.TryGetValue((nint)userdata1, out var requested))
                requested.Result = new RequestDeviceResult(status, new Device(device), Decode(message));
            else
                // The request timed out and its caller gave up: the device is nobody's.
                new Device(device).Dispose();
        }
        catch
        {
            // An exception must not unwind into Dawn.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnUncapturedError(nint* device, ErrorType type, NativeStringView message, void* userdata1, void* userdata2)
    {
        try
        {
            if (!s_sinks.TryGetValue((nint)userdata1, out var sink) || !sink.Logger.IsEnabled(LogLevel.Error)) return;
            var text = Decode(message);
            WebGpuDevice.LogUncapturedError(sink.Logger, type, text.Length == 0 ? "(no message)" : text);
        }
        catch
        {
            // An exception must not unwind into Dawn.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDeviceLost(nint* device, DeviceLostReason reason, NativeStringView message, void* userdata1, void* userdata2)
    {
        try
        {
            if (reason is DeviceLostReason.Destroyed or DeviceLostReason.CallbackCancelled) return;
            var text = Decode(message);
            if (Direct3D12DeviceKeeper.IsRemoval(reason, text)) Direct3D12DeviceKeeper.MarkRemoved();
            if (!s_sinks.TryGetValue((nint)userdata1, out var sink) || !sink.Logger.IsEnabled(LogLevel.Critical)) return;
            WebGpuDevice.LogDeviceLost(sink.Logger, reason, text.Length == 0 ? "(no message)" : text);
        }
        catch
        {
            // An exception must not unwind into Dawn.
        }
    }

    // Dawn asks for a value's size with no room for it (value null, valueSize 0), then again with room.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nuint OnLoad(nuint keySize, byte* key, nuint valueSize, byte* value, void* userdata1, void* userdata2)
    {
        if (!s_sinks.TryGetValue((nint)userdata1, out var sink) || sink.Cache is not { } cache) return 0;
        try
        {
            var room = value == null ? Span<byte>.Empty : new Span<byte>(value, checked((int)valueSize));
            var loaded = Math.Max(0, cache.Load(new ReadOnlySpan<byte>(key, checked((int)keySize)), room));
            // A hit is counted when the value is copied, not when Dawn first asks for its size.
            if (loaded == 0) Interlocked.Increment(ref sink.CacheMisses);
            else if (value != null) Interlocked.Increment(ref sink.CacheHits);
            return (nuint)loaded;
        }
        catch (Exception error)
        {
            Interlocked.Increment(ref sink.CacheMisses);
            CacheFailed(sink, error);
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnStore(nuint keySize, byte* key, nuint valueSize, byte* value, void* userdata1, void* userdata2)
    {
        if (!s_sinks.TryGetValue((nint)userdata1, out var sink) || sink.Cache is not { } cache) return;
        try
        {
            cache.Store(new ReadOnlySpan<byte>(key, checked((int)keySize)), new ReadOnlySpan<byte>(value, checked((int)valueSize)));
        }
        catch (Exception error)
        {
            CacheFailed(sink, error);
        }
    }

    // A failing cache costs compile time, not correctness: report the first failure and carry on.
    private static void CacheFailed(Sink sink, Exception error)
    {
        try
        {
            if (Interlocked.Increment(ref sink.CacheFailures) == 1) WebGpuDevice.LogPipelineCacheFailed(sink.Logger, error);
        }
        catch
        {
            // An exception must not unwind into Dawn.
        }
    }
}
