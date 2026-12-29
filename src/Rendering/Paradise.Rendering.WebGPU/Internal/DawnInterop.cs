using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Paradise.WebGPU;

// The assembly's P/Invokes, DawnInterop's and AutoreleasePool's, pass only what the native functions take.
[assembly: DisableRuntimeMarshalling]

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>The part of Dawn's C API that Paradise.WebGPU does not map: its toggles and pipeline cache descriptors, the
/// requests that take them, and a completion callback that allocates nothing.</summary>
/// <remarks>The binding keeps its native structs internal and lets no caller chain one of its own, so the requests that
/// need a chain are declared here again with the structs they take. <c>DawnInteropTests</c> compares each struct that
/// the binding also has with the binding's, whose own CI compares them with the C compiler's. The two chained structs
/// it has no counterpart for are Dawn's <c>DawnTogglesDescriptor</c> and <c>DawnCacheDeviceDescriptor</c> of
/// <c>dawn.json</c>: read them there when the package moves to another Dawn.</remarks>
internal static unsafe partial class DawnInterop
{
    private const string Library = "webgpu_dawn";

    /// <summary>Dawn's <c>WGPUSType_DawnCacheDeviceDescriptor</c>, which the binding's enum does not name.</summary>
    public const SType CacheDeviceDescriptorType = (SType)0x00050007;

    /// <summary>Dawn's <c>WGPUSType_DawnTogglesDescriptor</c>, which the binding's enum does not name.</summary>
    public const SType TogglesDescriptorType = (SType)0x0005000A;

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeChainedStruct
    {
        public NativeChainedStruct* Next;
        public SType SType;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeStringView
    {
        public byte* Data;
        public nuint Length;

        /// <summary>webgpu.h's "no string".</summary>
        public static NativeStringView Null => new() { Length = Wgpu.Strlen };
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeFuture
    {
        public ulong Id;

        public readonly Future ToFuture() => new() { Id = Id };
    }

    /// <summary>The callback info of every request and of a lost device: they share one layout.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeCallbackInfo
    {
        public NativeChainedStruct* NextInChain;
        public CallbackMode Mode;
        public void* Callback;
        public void* Userdata1;
        public void* Userdata2;
    }

    /// <summary>The callback info of an uncaptured error and of the two cache callbacks, which have no mode.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeModelessCallbackInfo
    {
        public NativeChainedStruct* NextInChain;
        public void* Callback;
        public void* Userdata1;
        public void* Userdata2;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeRequestAdapterOptions
    {
        public NativeChainedStruct* NextInChain;
        public FeatureLevel FeatureLevel;
        public PowerPreference PowerPreference;
        public uint ForceFallbackAdapter;
        public BackendType BackendType;
        public nint CompatibleSurface;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeQueueDescriptor
    {
        public NativeChainedStruct* NextInChain;
        public NativeStringView Label;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeDeviceDescriptor
    {
        public NativeChainedStruct* NextInChain;
        public NativeStringView Label;
        public nuint RequiredFeatureCount;
        public FeatureName* RequiredFeatures;
        public NativeLimits* RequiredLimits;
        public NativeQueueDescriptor DefaultQueue;
        public NativeCallbackInfo DeviceLostCallbackInfo;
        public NativeModelessCallbackInfo UncapturedErrorCallbackInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeLimits
    {
        public NativeChainedStruct* NextInChain;
        public uint MaxTextureDimension1D;
        public uint MaxTextureDimension2D;
        public uint MaxTextureDimension3D;
        public uint MaxTextureArrayLayers;
        public uint MaxBindGroups;
        public uint MaxBindGroupsPlusVertexBuffers;
        public uint MaxBindingsPerBindGroup;
        public uint MaxDynamicUniformBuffersPerPipelineLayout;
        public uint MaxDynamicStorageBuffersPerPipelineLayout;
        public uint MaxSampledTexturesPerShaderStage;
        public uint MaxSamplersPerShaderStage;
        public uint MaxStorageBuffersPerShaderStage;
        public uint MaxStorageTexturesPerShaderStage;
        public uint MaxUniformBuffersPerShaderStage;
        public ulong MaxUniformBufferBindingSize;
        public ulong MaxStorageBufferBindingSize;
        public uint MinUniformBufferOffsetAlignment;
        public uint MinStorageBufferOffsetAlignment;
        public uint MaxVertexBuffers;
        public ulong MaxBufferSize;
        public uint MaxVertexAttributes;
        public uint MaxVertexBufferArrayStride;
        public uint MaxInterStageShaderVariables;
        public uint MaxColorAttachments;
        public uint MaxColorAttachmentBytesPerSample;
        public uint MaxComputeWorkgroupStorageSize;
        public uint MaxComputeInvocationsPerWorkgroup;
        public uint MaxComputeWorkgroupSizeX;
        public uint MaxComputeWorkgroupSizeY;
        public uint MaxComputeWorkgroupSizeZ;
        public uint MaxComputeWorkgroupsPerDimension;
        public uint MaxImmediateSize;

        /// <summary>Limits that ask for every default: each member is webgpu.h's "undefined", all bits set.</summary>
        public static NativeLimits Undefined
        {
            get
            {
                NativeLimits limits;
                new Span<byte>(&limits, sizeof(NativeLimits)).Fill(0xFF);
                limits.NextInChain = null;
                return limits;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeTogglesDescriptor
    {
        public NativeChainedStruct Chain;
        public nuint EnabledToggleCount;
        public byte** EnabledToggles;
        public nuint DisabledToggleCount;
        public byte** DisabledToggles;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeCacheDeviceDescriptor
    {
        public NativeChainedStruct Chain;
        public NativeStringView IsolationKey;
        public NativeModelessCallbackInfo Load;
        public NativeModelessCallbackInfo Store;
    }

    [LibraryImport(Library, EntryPoint = "wgpuInstanceRequestAdapter")]
    public static partial NativeFuture InstanceRequestAdapter(nint instance, NativeRequestAdapterOptions* options, NativeCallbackInfo callbackInfo);

    [LibraryImport(Library, EntryPoint = "wgpuAdapterRequestDevice")]
    public static partial NativeFuture AdapterRequestDevice(nint adapter, NativeDeviceDescriptor* descriptor, NativeCallbackInfo callbackInfo);

    [LibraryImport(Library, EntryPoint = "wgpuQueueOnSubmittedWorkDone")]
    private static partial NativeFuture QueueOnSubmittedWorkDone(nint queue, NativeCallbackInfo callbackInfo);

    /// <summary>A future that resolves once the queue has done the work submitted so far.</summary>
    /// <remarks><c>Queue.OnSubmittedWorkDoneAsync</c> makes a task for each call, which a headless frame, asking once a
    /// frame, must not allocate.</remarks>
    public static Future OnSubmittedWorkDone(Queue queue) => QueueOnSubmittedWorkDone(queue.Handle, new NativeCallbackInfo
    {
        Mode = CallbackMode.WaitAnyOnly,
        Callback = (delegate* unmanaged[Cdecl]<QueueWorkDoneStatus, NativeStringView, void*, void*, void>)&OnWorkDone,
    }).ToFuture();

    /// <summary>The status of the last <see cref="OnSubmittedWorkDone"/> future that a wait on this thread completed.</summary>
    [ThreadStatic]
    public static QueueWorkDoneStatus LastWorkDoneStatus;

    // WaitAnyOnly: Dawn calls it inside the wait on the thread that waits.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnWorkDone(QueueWorkDoneStatus status, NativeStringView message, void* userdata1, void* userdata2) =>
        LastWorkDoneStatus = status;

    public static string Decode(NativeStringView message)
    {
        if (message.Data == null) return string.Empty;
        return message.Length == Wgpu.Strlen
            ? Marshal.PtrToStringUTF8((nint)message.Data) ?? string.Empty
            : Encoding.UTF8.GetString(message.Data, checked((int)message.Length));
    }
}
