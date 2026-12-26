using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using WebGpuSharp;
using WebGpuSharp.FFI;
using WgMarshal = WebGpuSharp.Marshalling.WebGPUMarshal;

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>Requests a device through Dawn's C API rather than WebGPUSharp's, with the uncaptured-error
/// and device-lost callbacks delivered and an optional <see cref="IWebGpuPipelineCache"/>.</summary>
/// <remarks>
/// WebGPUSharp 0.5.8 stores <see cref="DeviceDescriptor.UncapturedErrorCallback"/> and
/// <see cref="DeviceDescriptor.DeviceLostCallback"/>, but its native callbacks cast them to delegate
/// types that take the device as well, so the casts fail and the exceptions are swallowed: no error
/// or lost device ever reached the logger. Nor does its descriptor take Dawn's chained
/// <c>DawnCacheDeviceDescriptor</c>.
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

    // Dawn's WGPUDawnCacheDeviceDescriptor and its two callback infos (webgpu.h of Dawn 42d0e90,
    // the build WebGPUSharp 0.5.8 ships).
    [StructLayout(LayoutKind.Sequential)]
    private struct LoadCallbackInfo
    {
        public ChainedStruct* NextInChain;
        public delegate* unmanaged[Cdecl]<nuint, byte*, nuint, byte*, void*, void*, nuint> Callback;
        public void* Userdata1;
        public void* Userdata2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StoreCallbackInfo
    {
        public ChainedStruct* NextInChain;
        public delegate* unmanaged[Cdecl]<nuint, byte*, nuint, byte*, void*, void*, void> Callback;
        public void* Userdata1;
        public void* Userdata2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CacheDeviceDescriptor
    {
        public ChainedStruct Chain;
        public StringViewFFI IsolationKey;
        public LoadCallbackInfo Load;
        public StoreCallbackInfo Store;
    }

    private sealed class Requested
    {
        public RequestDeviceStatus Status;
        public DeviceHandle Device;
        public string? Message;
    }

    private static readonly ConcurrentDictionary<nint, Sink> s_sinks = new();
    private static readonly ConcurrentDictionary<nint, Requested> s_requests = new();
    private static long s_nextId;

    /// <summary>Requests the device; returns it with the id of its sink, which <see cref="Release"/> frees.</summary>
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
                // Limits' constructor leaves every other limit undefined, which asks for its default.
                var limits = new Limits { MaxSampledTexturesPerShaderStage = maxSampledTexturesPerShaderStage };
                var descriptor = new DeviceDescriptorFFI
                {
                    Label = new StringViewFFI { Data = labelPtr, Length = (nuint)label.Length },
                    RequiredFeatureCount = (nuint)features.Length,
                    RequiredFeatures = featurePtr,
                    RequiredLimits = &limits,
                };
                descriptor.DeviceLostCallbackInfo.Mode = CallbackMode.AllowSpontaneous;
                descriptor.DeviceLostCallbackInfo.Callback = &OnDeviceLost;
                descriptor.DeviceLostCallbackInfo.Userdata1 = (void*)id;
                descriptor.UncapturedErrorCallbackInfo.Callback = &OnUncapturedError;
                descriptor.UncapturedErrorCallbackInfo.Userdata1 = (void*)id;

                var cache = new CacheDeviceDescriptor
                {
                    Chain = new ChainedStruct { SType = SType.DawnCacheDeviceDescriptor },
                    IsolationKey = StringViewFFI.NullValue,
                    Load = new LoadCallbackInfo { Callback = &OnLoad, Userdata1 = (void*)id },
                    Store = new StoreCallbackInfo { Callback = &OnStore, Userdata1 = (void*)id },
                };
                if (sink.Cache is not null) descriptor.NextInChain = &cache.Chain;

                // use_dxc is an adapter's toggle, which a device may set for itself unless the adapter forced it.
                var enabledToggles = stackalloc byte*[2];
                var disabledToggles = stackalloc byte*[1];
                nuint enabled = 0, disabled = 0;
                if (skipShaderOptimizations) enabledToggles[enabled++] = skipOptimizationsPtr;
                if (useDxc == true) enabledToggles[enabled++] = dxcPtr;
                if (useDxc == false) disabledToggles[disabled++] = dxcPtr;
                var toggles = new DawnNative.DawnTogglesDescriptor
                {
                    Chain = new ChainedStruct { SType = SType.DawnTogglesDescriptor, Next = descriptor.NextInChain },
                    EnabledToggleCount = enabled,
                    EnabledToggles = enabledToggles,
                    DisabledToggleCount = disabled,
                    DisabledToggles = disabledToggles,
                };
                if (enabled + disabled > 0) descriptor.NextInChain = &toggles.Chain;

                var future = WebGPU_FFI.AdapterRequestDevice(WgMarshal.GetHandle(adapter), &descriptor, new RequestDeviceCallbackInfoFFI
                {
                    Mode = CallbackMode.WaitAnyOnly,
                    Callback = &OnRequested,
                    Userdata1 = (void*)id,
                });
                var wait = new FutureWaitInfo { Future = future };
                var status = WebGPU_FFI.InstanceWaitAny(WgMarshal.GetHandle(instance), 1, &wait, timeoutNs);
                GC.KeepAlive(adapter);
                if (status != WaitStatus.Success)
                    throw new InvalidOperationException($"WebGPU device request did not complete: {status}.");
            }
            if (requested.Status != RequestDeviceStatus.Success || DeviceHandle.IsNull(requested.Device))
                throw new InvalidOperationException($"WebGPU device creation failed ({requested.Status}): {requested.Message}");
            var device = WgMarshal.ToSafeHandle<Device, DeviceHandle>(requested.Device, instance)
                ?? throw new InvalidOperationException("WebGPU device creation returned null.");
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

    private static string Decode(StringViewFFI message)
    {
        if (message.Data == null) return string.Empty;
        return message.Length == WebGPU_FFI.STRLEN
            ? Marshal.PtrToStringUTF8((nint)message.Data) ?? string.Empty
            : Encoding.UTF8.GetString(message.Data, checked((int)message.Length));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnRequested(RequestDeviceStatus status, DeviceHandle device, StringViewFFI message, void* userdata1, void* userdata2)
    {
        try
        {
            if (!s_requests.TryGetValue((nint)userdata1, out var requested))
            {
                // The request timed out and its caller gave up: the device is nobody's.
                if (!DeviceHandle.IsNull(device)) WebGPU_FFI.DeviceRelease(device);
                return;
            }
            requested.Status = status;
            requested.Device = device;
            requested.Message = Decode(message);
        }
        catch
        {
            // An exception must not unwind into Dawn.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnUncapturedError(DeviceHandle* device, ErrorType type, StringViewFFI message, void* userdata1, void* userdata2)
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
    private static void OnDeviceLost(DeviceHandle* device, DeviceLostReason reason, StringViewFFI message, void* userdata1, void* userdata2)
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
