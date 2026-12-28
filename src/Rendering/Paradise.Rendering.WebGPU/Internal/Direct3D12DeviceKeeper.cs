using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using WebGpuSharp;
using WebGpuSharp.FFI;

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>An instance that sets Direct3D 12 up before the process asks Dawn for any adapter, kept for the life of
/// the process.</summary>
/// <remarks>
/// <para>A disposed renderer's instance is freed once its wrappers are (<see cref="NativeReferences"/>), and with it
/// the devices its backends made. In a process that makes renderers on two threads that cost the Direct3D 12 device:
/// a new renderer's device creation failed with <c>DXGI_ERROR_DEVICE_REMOVED</c>, and <c>D3D12CreateDevice</c> went on
/// failing for a while. On an RX 6900 XT, this backend's tests, two at a time, lost it in 4 or 5 of every 10 runs; in
/// none of 10 with one test at a time, and in none of 8 before #612, when no instance was ever freed.</para>
/// <para>What prevents it, in 38 runs of 38, is one instance that asks for a Direct3D 12 adapter before the process
/// first asks Dawn for an adapter on any backend, and is never released. Taking it later does not: after the first
/// renderer's device exists, 9 of 12 runs lost the device; before the first request that could land on Direct3D 12
/// but after a renderer on Dawn's Vulkan backend, 12 of 16. Nor does making renderers one at a time under a lock
/// (3 of 10). Why the order matters is not known: the loss was not reproduced through Dawn's C API alone, in some
/// 3,500 instance, adapter and device chains made and released across threads. So this is a measured remedy, not an
/// explained one, and it is taken for every backend: a process on Windows that only ever uses Dawn's Vulkan backend
/// carries a Direct3D 12 device it does not draw with.</para>
/// <para>Where a renderer runs on Direct3D 12 it adds no device: Direct3D 12 has one an adapter for the process. Once
/// Dawn reports a device removed, the instance is released before the next adapter request and made again, since
/// Direct3D 12 hands out a removed device for as long as anything holds it.</para>
/// </remarks>
internal static unsafe class Direct3D12DeviceKeeper
{
    private const ulong TimeoutNs = 10_000_000_000UL;
    private static readonly Lock s_gate = new();
    private static InstanceHandle s_instance;
    private static AdapterHandle s_adapter;
    private static AdapterHandle s_requested;
    private static bool s_unavailable;
    private static volatile bool s_removed;

    /// <summary>Whether the instance is held now.</summary>
    public static bool IsKept
    {
        get
        {
            lock (s_gate) return !InstanceHandle.IsNull(s_instance);
        }
    }

    /// <summary>How many times it was made: once, and once more after each removal.</summary>
    public static int TimesTaken { get; private set; }

    /// <summary>Makes the instance where there is none, before the caller asks Dawn for an adapter; lets go of it first
    /// where a device was removed since.</summary>
    public static void Keep()
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (s_gate)
        {
            if (s_removed)
            {
                s_removed = false;
                Release();
            }
            if (s_unavailable || !InstanceHandle.IsNull(s_instance)) return;
            var feature = InstanceFeatureName.TimedWaitAny;
            var descriptor = new InstanceDescriptorFFI { RequiredFeatureCount = 1, RequiredFeatures = &feature };
            var instance = WebGPU_FFI.CreateInstance(&descriptor);
            if (InstanceHandle.IsNull(instance)) return;
            s_requested = default;
            var options = new RequestAdapterOptionsFFI { PowerPreference = PowerPreference.HighPerformance, BackendType = BackendType.D3D12 };
            var future = WebGPU_FFI.InstanceRequestAdapter(instance, &options,
                new RequestAdapterCallbackInfoFFI { Mode = CallbackMode.WaitAnyOnly, Callback = &OnAdapter });
            var wait = new FutureWaitInfo { Future = future };
            WebGPU_FFI.InstanceWaitAny(instance, 1, &wait, TimeoutNs);
            if (AdapterHandle.IsNull(s_requested))
            {
                // Never had one: no Direct3D 12 here, and no reason to ask again. Had one: after a removal
                // D3D12CreateDevice fails for a while, so the next request asks again.
                s_unavailable = TimesTaken == 0;
                WebGPU_FFI.InstanceRelease(instance);
                return;
            }
            s_instance = instance;
            s_adapter = s_requested;
            s_requested = default;
            TimesTaken++;
        }
    }

    /// <summary>Notes that Dawn reported a device removed; callable from Dawn's threads.</summary>
    public static void MarkRemoved() => s_removed = true;

    /// <summary>Whether a device-lost report says the Direct3D device itself is gone, rather than one Dawn device.</summary>
    public static bool IsRemoval(DeviceLostReason reason, string message) =>
        reason is not (DeviceLostReason.Destroyed or DeviceLostReason.CallbackCancelled)
        && message.Contains("DEVICE_REMOVED", StringComparison.Ordinal);

    private static void Release()
    {
        if (InstanceHandle.IsNull(s_instance)) return;
        WebGPU_FFI.AdapterRelease(s_adapter);
        WebGPU_FFI.InstanceRelease(s_instance);
        s_adapter = default;
        s_instance = default;
    }

    // WaitAnyOnly: Dawn calls it inside Keep's wait, under the lock.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnAdapter(RequestAdapterStatus status, AdapterHandle adapter, StringViewFFI message, void* userdata1, void* userdata2)
    {
        if (status == RequestAdapterStatus.Success) s_requested = adapter;
        else if (!AdapterHandle.IsNull(adapter)) WebGPU_FFI.AdapterRelease(adapter);
    }
}
