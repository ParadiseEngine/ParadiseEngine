using Paradise.WebGPU;
using WgColorTargetState = Paradise.WebGPU.ColorTargetState;
using WgComputePipeline = Paradise.WebGPU.ComputePipeline;
using WgDevice = Paradise.WebGPU.Device;
using WgPipelineLayout = Paradise.WebGPU.PipelineLayout;
using WgRenderPipeline = Paradise.WebGPU.RenderPipeline;
using WgShaderModule = Paradise.WebGPU.ShaderModule;
using WgVertexBufferLayout = Paradise.WebGPU.VertexBufferLayout;

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>What a render pipeline is built from, kept so it can be built after the call that asked for it.</summary>
/// <remarks>The binding's descriptor is a <c>ref struct</c> and cannot be kept; its parts can. The handles are borrowed:
/// the <see cref="NativeResource{T}"/> that owns the pipeline holds the modules and the layout for as long as it can
/// still be built.</remarks>
internal sealed class RenderPipelineRecipe
{
    public required WgDevice Device { get; init; }
    public byte[] Label { get; init; } = [];

    /// <summary>The explicit layout, or none for the one Dawn derives from the shaders.</summary>
    public WgPipelineLayout Layout { get; init; }

    public required WgShaderModule VertexModule { get; init; }
    public required byte[] VertexEntryPoint { get; init; }
    public required WgVertexBufferLayout[] VertexBuffers { get; init; }
    public PrimitiveState Primitive { get; init; } = new();
    public DepthStencilState? DepthStencil { get; init; }

    /// <summary>The fragment stage's module, or null for a depth-only pipeline without one.</summary>
    public WgShaderModule? FragmentModule { get; init; }

    public byte[] FragmentEntryPoint { get; init; } = [];
    public WgColorTargetState[] ColorTargets { get; init; } = [];
    public uint SampleCount { get; init; } = 1;

    public WgRenderPipeline CreateNow() => Device.CreateRenderPipeline(Describe());

    /// <summary>Asks Dawn to build it on a worker thread; the task completes inside a wait on <paramref name="future"/>.</summary>
    public Task<CreateRenderPipelineResult> Request(out Future future) => Device.CreateRenderPipelineAsync(Describe(), out future);

    private RenderPipelineDescriptor Describe()
    {
        var descriptor = new RenderPipelineDescriptor
        {
            Label = Label,
            Layout = Layout,
            Vertex = new VertexState { Module = VertexModule, EntryPoint = VertexEntryPoint, Buffers = VertexBuffers },
            Primitive = Primitive,
            DepthStencil = DepthStencil,
            Multisample = new MultisampleState { Count = SampleCount, Mask = uint.MaxValue },
        };
        return FragmentModule is { } fragment
            ? descriptor with { Fragment = new FragmentState { Module = fragment, EntryPoint = FragmentEntryPoint, Targets = ColorTargets } }
            : descriptor;
    }
}

/// <summary>What a compute pipeline is built from, kept so it can be built after the call that asked for it.</summary>
/// <inheritdoc cref="RenderPipelineRecipe" path="/remarks"/>
internal sealed class ComputePipelineRecipe(WgDevice device, WgPipelineLayout layout, WgShaderModule module, byte[] entryPoint)
{
    public WgComputePipeline CreateNow() => device.CreateComputePipeline(Describe());

    /// <inheritdoc cref="RenderPipelineRecipe.Request"/>
    public Task<CreateComputePipelineResult> Request(out Future future) => device.CreateComputePipelineAsync(Describe(), out future);

    private ComputePipelineDescriptor Describe() => new()
    {
        Layout = layout,
        Compute = new ComputeState { Module = module, EntryPoint = entryPoint },
    };
}
