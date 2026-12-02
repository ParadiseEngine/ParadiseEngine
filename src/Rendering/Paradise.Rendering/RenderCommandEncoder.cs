using System;
using System.Buffers;

namespace Paradise.Rendering;

/// <summary>Append-only encoder for <see cref="RenderCommand"/>s. Writes through a caller-owned
/// <see cref="IBufferWriter{T}"/> so the buffer/pool strategy stays a host concern.</summary>
public ref struct RenderCommandEncoder
{
    private readonly IBufferWriter<RenderCommand> _writer;

    public RenderCommandEncoder(IBufferWriter<RenderCommand> writer)
    {
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
    }

    private void Write(in RenderCommand cmd)
    {
        var span = _writer.GetSpan(1);
        span[0] = cmd;
        _writer.Advance(1);
    }

    public void BeginPass(int passIndex) =>
        Write(RenderCommand.FromBeginPass(passIndex));

    /// <summary>Execute a native callback outside any render or compute pass.</summary>
    public void HostPass(int callbackIndex) =>
        Write(RenderCommand.FromHostPass(callbackIndex));

    public void EndPass() =>
        Write(RenderCommand.FromEndPass());

    public void SetPipeline(PipelineHandle pipeline) =>
        Write(RenderCommand.FromSetPipeline(pipeline));

    public void SetVertexBuffer(uint slot, BufferHandle buffer, ulong offset, ulong size) =>
        Write(RenderCommand.FromSetVertexBuffer(slot, buffer, offset, size));

    public void SetIndexBuffer(BufferHandle buffer, IndexFormat format, ulong offset, ulong size) =>
        Write(RenderCommand.FromSetIndexBuffer(buffer, format, offset, size));

    /// <summary>Bind a group in the CURRENT pass — render or compute; the payload is pass-kind
    /// agnostic and both backends route it to whichever pass is open.</summary>
    public void SetBindGroup(uint groupIndex, BindGroupHandle group) =>
        Write(RenderCommand.FromSetBindGroup(groupIndex, group));

    /// <summary>Bind with a dynamic byte offset — the group's layout must carry exactly one
    /// <c>HasDynamicOffset</c> buffer entry (the draw-UBO-ring pattern).</summary>
    public void SetBindGroup(uint groupIndex, BindGroupHandle group, uint dynamicOffset) =>
        Write(RenderCommand.FromSetBindGroup(groupIndex, group, dynamicOffset));

    public void Draw(in DrawCommand cmd) =>
        Write(RenderCommand.FromDraw(cmd));

    public void MultiDrawIndexedIndirect(in MultiDrawIndexedIndirectCommand cmd) =>
        Write(RenderCommand.FromMultiDrawIndexedIndirect(cmd));

    public void DrawIndexedIndirect(in DrawIndexedIndirectCommand cmd) =>
        Write(RenderCommand.FromDrawIndexedIndirect(cmd));

    public void DrawIndexed(in DrawIndexedCommand cmd) =>
        Write(RenderCommand.FromDrawIndexed(cmd));

    /// <summary>Restrict rasterization to a pixel-space rectangle of the current pass's attachment
    /// (the shadow-atlas tile a light renders into). Depth range defaults to [0, 1].</summary>
    public void SetViewport(float x, float y, float width, float height, float minDepth = 0f, float maxDepth = 1f) =>
        Write(RenderCommand.FromSetViewport(x, y, width, height, minDepth, maxDepth));

    /// <summary>Discard fragments outside a pixel-space rectangle of the current pass's attachments
    /// (an immediate-mode UI's clip rectangle). The rectangle must lie inside the attachments; each
    /// pass starts with the scissor covering them whole.</summary>
    public void SetScissorRect(uint x, uint y, uint width, uint height) =>
        Write(RenderCommand.FromSetScissorRect(x, y, width, height));

    /// <summary>Open a compute pass. Compute passes have no attachments, so there is no pass-table
    /// entry — close with <see cref="EndComputePass"/>, never <see cref="EndPass"/>.</summary>
    public void BeginComputePass() =>
        Write(RenderCommand.FromBeginComputePass());

    /// <summary>Open a compute pass that may run on an asynchronous compute queue when the backend has one
    /// (<see cref="IRenderer.SupportsAsyncCompute"/>), overlapping graphics work that does not touch its resources.</summary>
    public void BeginComputePass(bool async) =>
        Write(RenderCommand.FromBeginComputePass(async));

    /// <summary>Indexed indirect draws whose count the GPU wrote; see <see cref="MultiDrawIndexedIndirectCountCommand"/>.</summary>
    public void MultiDrawIndexedIndirectCount(in MultiDrawIndexedIndirectCountCommand cmd) =>
        Write(RenderCommand.FromMultiDrawIndexedIndirectCount(cmd));

    /// <summary>Launch mesh (or task) shader workgroups with the bound mesh pipeline.</summary>
    public void DrawMeshTasks(in DrawMeshTasksCommand cmd) =>
        Write(RenderCommand.FromDrawMeshTasks(cmd));

    /// <summary>Bind a ray-tracing pipeline inside a compute pass.</summary>
    public void SetRayTracingPipeline(RayTracingPipelineHandle pipeline) =>
        Write(RenderCommand.FromSetRayTracingPipeline(pipeline));

    /// <summary>Launch the bound ray-tracing pipeline's ray generation shader.</summary>
    public void TraceRays(in TraceRaysCommand cmd) =>
        Write(RenderCommand.FromTraceRays(cmd));

    public void EndComputePass() =>
        Write(RenderCommand.FromEndComputePass());

    public void SetComputePipeline(ComputePipelineHandle pipeline) =>
        Write(RenderCommand.FromSetComputePipeline(pipeline));

    public void Dispatch(in DispatchCommand cmd) =>
        Write(RenderCommand.FromDispatch(cmd));
}
