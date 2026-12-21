using System.Diagnostics.CodeAnalysis;
using System.Reflection;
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
    internal struct DawnTogglesDescriptor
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
    // descriptor, so Wrap calls the internal constructors it calls. Not through [UnsafeAccessor]:
    // Coyote's rewriter (the WebGPU Coyote runner rewrites this assembly) fails on their empty bodies.
    private const string NativeEventHandler = "WebGPUSharp.Internal.WebGPUEventHandlerNative";
    private const string WebGpuSharpAssembly = "WebGpuSharp";

    [DynamicDependency(DynamicallyAccessedMemberTypes.NonPublicConstructors | DynamicallyAccessedMemberTypes.PublicConstructors
        | DynamicallyAccessedMemberTypes.NonPublicMethods | DynamicallyAccessedMemberTypes.PublicMethods, NativeEventHandler, WebGpuSharpAssembly)]
    [DynamicDependency(DynamicallyAccessedMemberTypes.NonPublicConstructors, typeof(Instance))]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "The DynamicDependency attributes keep the constructors and Start.")]
    private static Instance Wrap(InstanceHandle handle, int timedWaitAnyMaxCount)
    {
        const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var handlerType = Type.GetType($"{NativeEventHandler}, {WebGpuSharpAssembly}", throwOnError: true)!;
        var handler = (handlerType.GetConstructor(Members, [typeof(InstanceHandle), typeof(int)])
                ?? throw new MissingMethodException(NativeEventHandler, ".ctor"))
            .Invoke([handle, timedWaitAnyMaxCount]);
        (handlerType.GetMethod("Start", Members, Type.EmptyTypes) ?? throw new MissingMethodException(NativeEventHandler, "Start"))
            .Invoke(handler, null);
        var constructor = typeof(Instance).GetConstructors(Members)
            .SingleOrDefault(c => c.GetParameters() is [{ ParameterType: var first }, { ParameterType: var second }]
                && first == typeof(InstanceHandle) && second.IsAssignableFrom(handlerType))
            ?? throw new MissingMethodException(nameof(Instance), ".ctor");
        return (Instance)constructor.Invoke([handle, handler]);
    }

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
            return Wrap(handle, (int)limits.TimedWaitAnyMaxCount);
        }
        finally
        {
            Marshal.FreeHGlobal(name);
        }
    }
}
