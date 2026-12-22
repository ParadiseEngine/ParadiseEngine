using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using WebGpuSharp;
using WebGpuSharp.FFI;
using WebGpuSharp.Marshalling;
using WgComputePipeline = WebGpuSharp.ComputePipeline;
using WgComputePipelineHandle = WebGpuSharp.FFI.ComputePipelineHandle;
using WgDevice = WebGpuSharp.Device;
using WgPipelineLayout = WebGpuSharp.PipelineLayout;
using WgRenderPipeline = WebGpuSharp.RenderPipeline;
using WgShaderModule = WebGpuSharp.ShaderModule;

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>What a render pipeline is built from, kept so it can be built after the call that asked for it.</summary>
/// <remarks>WebGPUSharp's descriptor is a <c>ref struct</c> and cannot be kept; its parts can.</remarks>
internal sealed class RenderPipelineRecipe(
    WgDevice device,
    string label,
    WgPipelineLayout? layout,
    VertexState vertex,
    PrimitiveState primitive,
    DepthStencilState? depthStencil,
    MultisampleState multisample,
    FragmentState? fragment)
{
    private readonly FragmentState? _fragment = fragment;
    private readonly DepthStencilState? _depthStencil = depthStencil;

    public WgRenderPipeline CreateNow()
    {
        var descriptor = new RenderPipelineDescriptor
        {
            Label = label,
            Layout = layout,
            Vertex = vertex,
            Primitive = primitive,
            DepthStencil = _depthStencil,
            Multisample = multisample,
            Fragment = _fragment,
        };
        return device.CreateRenderPipelineSync(in descriptor)
            ?? throw new InvalidOperationException("RenderPipeline creation returned null.");
    }

    /// <summary>Asks Dawn to build it on a worker thread; <paramref name="owner"/> receives the result inside a wait.</summary>
    /// <remarks>Marshalled as WebGPUSharp's private <c>CreateRenderPipelineAsync</c> does, through its public
    /// marshallers, but in <c>WaitAnyOnly</c> mode with a callback of this backend's own.</remarks>
    [SkipLocalsInit]
    public unsafe Future Request(DeferredPipeline owner)
    {
        WebGpuAllocatorLogicBlock logicBlock = default;
        var stackMemory = stackalloc byte[256];
        using var allocator = WebGpuMarshallingMemory.GetAllocatorHandle(ref logicBlock, stackMemory, 256u);
        var labelBytes = WebGPUMarshal.ToUtf8Span(label.AsSpan(), allocator, addNullTerminator: false);
        var depthStencil = _depthStencil.GetValueOrDefault();
        fixed (byte* labelData = labelBytes)
        {
            var native = new RenderPipelineDescriptorFFI
            {
                Label = StringViewFFI.CreateExplicitlySized(labelData, labelBytes.Length),
                Layout = WebGPUMarshal.GetHandle(layout),
                Vertex = default,
                Primitive = primitive,
                DepthStencil = _depthStencil.HasValue ? &depthStencil : null,
                Multisample = multisample,
            };
            WebGPUMarshal.ToFFI<VertexState, VertexStateFFI>(in vertex, allocator, out native.Vertex);
            WebGPUMarshal.ToFFI<FragmentState, FragmentStateFFI>(in _fragment, allocator, out native.Fragment);
            var id = DawnPipelineRequests.Register(owner);
            var future = WebGPU_FFI.DeviceCreateRenderPipelineAsync(WebGPUMarshal.GetHandle(device), &native,
                new CreateRenderPipelineAsyncCallbackInfoFFI
                {
                    Mode = CallbackMode.WaitAnyOnly,
                    Callback = &DawnPipelineRequests.OnRenderPipeline,
                    Userdata1 = (void*)id,
                });
            GC.KeepAlive(device);
            GC.KeepAlive(layout);
            GC.KeepAlive(vertex.Module);
            GC.KeepAlive(_fragment?.Module);
            return future;
        }
    }
}

/// <summary>What a compute pipeline is built from, kept so it can be built after the call that asked for it.</summary>
internal sealed class ComputePipelineRecipe(WgDevice device, string label, WgPipelineLayout? layout, WgShaderModule module, string entryPoint)
{
    public WgComputePipeline CreateNow()
    {
        var descriptor = new ComputePipelineDescriptor
        {
            Label = label,
            Layout = layout!,
            Compute = new ComputeState { Module = module, EntryPoint = entryPoint },
        };
        return device.CreateComputePipelineSync(in descriptor)
            ?? throw new InvalidOperationException("ComputePipeline creation returned null.");
    }

    /// <inheritdoc cref="RenderPipelineRecipe.Request"/>
    public unsafe Future Request(DeferredPipeline owner)
    {
        var labelBytes = Encoding.UTF8.GetBytes(label);
        var entryBytes = Encoding.UTF8.GetBytes(entryPoint);
        fixed (byte* labelData = labelBytes)
        fixed (byte* entryData = entryBytes)
        {
            var native = new ComputePipelineDescriptorFFI
            {
                Label = StringViewFFI.CreateExplicitlySized(labelData, labelBytes.Length),
                Layout = WebGPUMarshal.GetHandle(layout),
                Compute = new ComputeStateFFI
                {
                    Module = WebGPUMarshal.GetHandle(module),
                    EntryPoint = StringViewFFI.CreateExplicitlySized(entryData, entryBytes.Length),
                },
            };
            var id = DawnPipelineRequests.Register(owner);
            var future = WebGPU_FFI.DeviceCreateComputePipelineAsync(WebGPUMarshal.GetHandle(device), &native,
                new CreateComputePipelineAsyncCallbackInfoFFI
                {
                    Mode = CallbackMode.WaitAnyOnly,
                    Callback = &DawnPipelineRequests.OnComputePipeline,
                    Userdata1 = (void*)id,
                });
            GC.KeepAlive(device);
            GC.KeepAlive(layout);
            GC.KeepAlive(module);
            return future;
        }
    }
}

/// <summary>The pipelines Dawn is building, by the id their callbacks carry.</summary>
/// <remarks>Requested in <c>WaitAnyOnly</c> mode, so Dawn runs a callback, and completes the pipeline on its device,
/// only inside a wait on the thread that owns the device (<see cref="PipelineBuilder"/>), as <see cref="FrameFences"/>
/// does: WebGPUSharp's own asynchronous calls hand their futures to its event task, which waits on the thread pool, and
/// Dawn's device is not thread-safe without <c>implicit_device_synchronization</c>. A callback whose request was
/// forgotten (the device was disposed) finds nothing and releases what Dawn built.</remarks>
internal static unsafe class DawnPipelineRequests
{
    private static readonly ConcurrentDictionary<nint, DeferredPipeline> s_requests = new();
    private static long s_nextId;

    public static nint Register(DeferredPipeline owner)
    {
        var id = (nint)Interlocked.Increment(ref s_nextId);
        s_requests[id] = owner;
        return id;
    }

    /// <summary>Stops a request's callback from reaching its pipeline.</summary>
    public static void Forget(DeferredPipeline owner)
    {
        foreach (var (id, pipeline) in s_requests)
        {
            if (ReferenceEquals(pipeline, owner)) s_requests.TryRemove(id, out _);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static void OnRenderPipeline(CreatePipelineAsyncStatus status, RenderPipelineHandle pipeline, StringViewFFI message,
        void* userdata1, void* userdata2)
    {
        try
        {
            if (s_requests.TryRemove((nint)userdata1, out var owner)) owner.Complete(status, pipeline.GetAddress(), Decode(status, message));
            else if (!RenderPipelineHandle.IsNull(pipeline)) pipeline.Release();
        }
        catch
        {
            // An exception must not unwind into Dawn.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static void OnComputePipeline(CreatePipelineAsyncStatus status, WgComputePipelineHandle pipeline, StringViewFFI message,
        void* userdata1, void* userdata2)
    {
        try
        {
            if (s_requests.TryRemove((nint)userdata1, out var owner)) owner.Complete(status, pipeline.GetAddress(), Decode(status, message));
            else if (!WgComputePipelineHandle.IsNull(pipeline)) pipeline.Release();
        }
        catch
        {
            // An exception must not unwind into Dawn.
        }
    }

    private static string? Decode(CreatePipelineAsyncStatus status, StringViewFFI message)
    {
        if (status == CreatePipelineAsyncStatus.Success || message.Data == null) return null;
        return message.Length == WebGPU_FFI.STRLEN
            ? Marshal.PtrToStringUTF8((nint)message.Data)
            : Encoding.UTF8.GetString(message.Data, checked((int)message.Length));
    }
}
