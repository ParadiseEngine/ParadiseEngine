using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using WebGpuSharp;
using WebGpuSharp.FFI;
using WgMarshal = WebGpuSharp.Marshalling.WebGPUMarshal;

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>Dawn entry points and descriptors WebGPUSharp does not wrap.</summary>
internal static unsafe partial class DawnNative
{
    /// <summary>Dawn's <c>WGPUFeatureName_MultiDrawIndirect</c>, which WebGPUSharp's enum does not name.</summary>
    public const FeatureName MultiDrawIndirect = (FeatureName)0x50031;

    [StructLayout(LayoutKind.Sequential)]
    private struct DawnTogglesDescriptor
    {
        public ChainedStruct Chain;
        public nuint EnabledToggleCount;
        public byte** EnabledToggles;
        public nuint DisabledToggleCount;
        public byte** DisabledToggles;
    }

    [LibraryImport("webgpu_dawn", EntryPoint = "wgpuRenderPassEncoderMultiDrawIndexedIndirect")]
    private static partial void RenderPassEncoderMultiDrawIndexedIndirect(nuint pass, nuint indirectBuffer, ulong indirectOffset,
        uint maxDrawCount, nuint drawCountBuffer, ulong drawCountBufferOffset);

    /// <summary>Issues <paramref name="drawCount"/> indexed indirect draws from consecutive records, without a GPU-written count.</summary>
    public static void MultiDrawIndexedIndirect(RenderPassEncoder pass, WebGpuSharp.Buffer buffer, ulong offset, uint drawCount) =>
        RenderPassEncoderMultiDrawIndexedIndirect(WgMarshal.GetHandle(pass).GetAddress(),
            WgMarshal.GetHandle<WebGpuSharp.FFI.BufferHandle>(buffer).GetAddress(), offset, drawCount, 0, 0);

    // WebGPUSharp wraps a native instance only inside WebGPU.CreateInstance, which takes no chained
    // descriptor; these reach the same internal constructors it calls, without reflection.
    private const string NativeEventHandler = "WebGPUSharp.Internal.WebGPUEventHandlerNative, WebGpuSharp";

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType(NativeEventHandler)]
    private static extern object NewEventHandler(InstanceHandle instance, int timedWaitAnyMaxCount);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Start")]
    private static extern void Start([UnsafeAccessorType(NativeEventHandler)] object handler);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern Instance NewInstance(InstanceHandle handle,
        [UnsafeAccessorType("WebGPUSharp.Internal.WebGPUEventHandlerBase, WebGpuSharp")] object handler);

    /// <summary>Creates a Dawn instance with timed waits and the named toggle enabled.</summary>
    public static Instance CreateInstance(string toggle)
    {
        var name = Marshal.StringToHGlobalAnsi(toggle);
        try
        {
            var toggles = stackalloc byte*[1];
            toggles[0] = (byte*)name;
            var chain = new DawnTogglesDescriptor
            {
                Chain = new ChainedStruct { SType = SType.DawnTogglesDescriptor },
                EnabledToggleCount = 1,
                EnabledToggles = toggles,
            };
            var feature = InstanceFeatureName.TimedWaitAny;
            var descriptor = new InstanceDescriptorFFI
            {
                NextInChain = (ChainedStruct*)&chain,
                RequiredFeatureCount = 1,
                RequiredFeatures = &feature,
            };
            var handle = WebGPU_FFI.CreateInstance(&descriptor);
            if (handle == InstanceHandle.Null)
                throw new InvalidOperationException($"Dawn refused to create an instance with the '{toggle}' toggle.");
            var limits = WebGpuSharp.WebGPU.GetInstanceLimits() ?? default;
            var handler = NewEventHandler(handle, (int)limits.TimedWaitAnyMaxCount);
            Start(handler);
            return NewInstance(handle, handler);
        }
        finally
        {
            Marshal.FreeHGlobal(name);
        }
    }
}
