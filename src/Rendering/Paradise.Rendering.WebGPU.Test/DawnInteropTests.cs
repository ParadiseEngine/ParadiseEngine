using System.Reflection;
using System.Runtime.InteropServices;
using Paradise.Rendering.WebGPU.Internal;
using Paradise.WebGPU;

namespace Paradise.Rendering.WebGPU.Test;

/// <summary>The native structs the engine declares by hand are the binding's, field by field.</summary>
/// <remarks>The binding's CI compares its own with the C compiler's. A failure here after the package moved to another
/// Dawn means <see cref="DawnInterop"/> has to follow.</remarks>
public class DawnInteropTests
{
    [Test]
    [Arguments(nameof(DawnInterop.NativeChainedStruct), "WGPUChainedStruct")]
    [Arguments(nameof(DawnInterop.NativeStringView), "WGPUStringView")]
    [Arguments(nameof(DawnInterop.NativeFuture), "WGPUFuture")]
    [Arguments(nameof(DawnInterop.NativeLimits), "WGPULimits")]
    [Arguments(nameof(DawnInterop.NativeQueueDescriptor), "WGPUQueueDescriptor")]
    [Arguments(nameof(DawnInterop.NativeDeviceDescriptor), "WGPUDeviceDescriptor")]
    [Arguments(nameof(DawnInterop.NativeRequestAdapterOptions), "WGPURequestAdapterOptions")]
    [Arguments(nameof(DawnInterop.NativeCallbackInfo), "WGPURequestAdapterCallbackInfo")]
    [Arguments(nameof(DawnInterop.NativeCallbackInfo), "WGPURequestDeviceCallbackInfo")]
    [Arguments(nameof(DawnInterop.NativeCallbackInfo), "WGPUDeviceLostCallbackInfo")]
    [Arguments(nameof(DawnInterop.NativeCallbackInfo), "WGPUQueueWorkDoneCallbackInfo")]
    [Arguments(nameof(DawnInterop.NativeModelessCallbackInfo), "WGPUUncapturedErrorCallbackInfo")]
    public async Task a_struct_declared_by_hand_has_the_bindings_layout(string engine, string binding)
    {
        var ours = typeof(DawnInterop).GetNestedType(engine, BindingFlags.NonPublic)!;
        var theirs = typeof(Wgpu).Assembly.GetType($"Paradise.WebGPU.Native.{binding}", throwOnError: true)!;

        await Assert.That(Describe(ours)).IsEqualTo(Describe(theirs));
    }

    [Test]
    public async Task limits_nobody_set_are_what_webgpu_calls_undefined()
    {
        var limits = DawnInterop.NativeLimits.Undefined;

        await Assert.That(limits.MaxTextureDimension1D).IsEqualTo(Wgpu.LimitU32Undefined);
        await Assert.That(limits.MaxBufferSize).IsEqualTo(Wgpu.LimitU64Undefined);
        await Assert.That(limits.MaxImmediateSize).IsEqualTo(Wgpu.LimitU32Undefined);
    }

    private static string Describe(Type type) => $"{Marshal.SizeOf(type)} bytes: " + string.Join(", ",
        type.GetFields(BindingFlags.Instance | BindingFlags.Public).Select(field => $"{field.Name} at {Marshal.OffsetOf(type, field.Name)}"));
}
