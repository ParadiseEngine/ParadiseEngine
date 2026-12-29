using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.WebGPU;
using static Paradise.Rendering.WebGPU.Internal.DawnInterop;

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>Requests an adapter, with Dawn's <c>allow_unsafe_apis</c> toggle where the host asked for it.</summary>
/// <remarks>The toggle is an instance's, but Dawn takes it from an adapter request as well and a device inherits it from
/// its adapter, so the instance needs no chained descriptor beside the one that names its search paths
/// (<see cref="DawnInstance"/>).</remarks>
internal static unsafe class DawnAdapter
{
    private sealed class Requested
    {
        public RequestAdapterResult Result;
    }

    private static readonly ConcurrentDictionary<nint, Requested> s_requests = new();
    private static long s_nextId;

    /// <summary>Requests the adapter and waits for it; the caller releases the one a successful result carries.</summary>
    /// <param name="compatibleSurface">The surface the adapter must present to, or none.</param>
    public static RequestAdapterResult Request(Instance instance, Surface compatibleSurface, BackendType backend,
        bool allowUnsafeApis, ulong timeoutNs)
    {
        var id = (nint)Interlocked.Increment(ref s_nextId);
        var requested = new Requested();
        s_requests[id] = requested;
        try
        {
            fixed (byte* unsafeApis = "allow_unsafe_apis\0"u8)
            {
                var toggle = unsafeApis;
                var toggles = new NativeTogglesDescriptor
                {
                    Chain = new NativeChainedStruct { SType = TogglesDescriptorType },
                    EnabledToggleCount = 1,
                    EnabledToggles = &toggle,
                };
                var options = new NativeRequestAdapterOptions
                {
                    NextInChain = allowUnsafeApis ? &toggles.Chain : null,
                    FeatureLevel = FeatureLevel.Core,
                    PowerPreference = PowerPreference.HighPerformance,
                    BackendType = backend,
                    CompatibleSurface = compatibleSurface.Handle,
                };
                var future = InstanceRequestAdapter(instance.Handle, &options, new NativeCallbackInfo
                {
                    Mode = CallbackMode.WaitAnyOnly,
                    Callback = (delegate* unmanaged[Cdecl]<RequestAdapterStatus, nint, NativeStringView, void*, void*, void>)&OnRequested,
                    Userdata1 = (void*)id,
                });
                return NativeWait.Poll(instance, future.ToFuture(), timeoutNs)
                    ? requested.Result
                    : new RequestAdapterResult(RequestAdapterStatus.CallbackCancelled, default, $"No answer within {timeoutNs / 1e9:0.#} s.");
            }
        }
        finally
        {
            s_requests.TryRemove(id, out _);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnRequested(RequestAdapterStatus status, nint adapter, NativeStringView message, void* userdata1, void* userdata2)
    {
        try
        {
            if (s_requests.TryGetValue((nint)userdata1, out var requested))
                requested.Result = new RequestAdapterResult(status, new Adapter(adapter), Decode(message));
            else
                // The request timed out and its caller gave up: the adapter is nobody's.
                new Adapter(adapter).Dispose();
        }
        catch
        {
            // An exception must not unwind into Dawn.
        }
    }
}
