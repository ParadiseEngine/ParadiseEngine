using System.Runtime.InteropServices;

namespace Paradise.Rendering;

/// <summary>Non-indexed draw call parameters.</summary>
public readonly record struct DrawCommand(
    uint VertexCount,
    uint InstanceCount,
    uint FirstVertex,
    uint FirstInstance);

/// <summary>Indexed draw call parameters.</summary>
public readonly record struct DrawIndexedCommand(
    uint IndexCount,
    uint InstanceCount,
    uint FirstIndex,
    int BaseVertex,
    uint FirstInstance);

/// <summary>Compute dispatch parameters.</summary>
public readonly record struct DispatchCommand(
    uint WorkgroupCountX,
    uint WorkgroupCountY,
    uint WorkgroupCountZ);

/// <summary>Indexed draw arguments read by the GPU from a 20-byte indirect buffer record.</summary>
public readonly record struct DrawIndexedIndirectCommand(BufferHandle Buffer, ulong Offset);

/// <summary><paramref name="DrawCount"/> indexed indirect draws from consecutive 20-byte records starting at
/// <paramref name="Offset"/>, issued as one call.</summary>
/// <remarks>Only for a backend whose <see cref="IRenderer.SupportsMultiDrawIndirect"/> is true. Every draw shares
/// the pass's pipeline, bind groups and vertex and index buffers.</remarks>
public readonly record struct MultiDrawIndexedIndirectCommand(BufferHandle Buffer, ulong Offset, uint DrawCount);

/// <summary>Indexed indirect draws from consecutive 20-byte records at <see cref="Offset"/>, as many as the
/// <c>uint</c> at <see cref="CountOffset"/> in <see cref="CountBuffer"/> says, at most <see cref="MaxDrawCount"/>.</summary>
/// <remarks>Only for a backend whose <see cref="IRenderer.SupportsMultiDrawIndirectCount"/> is true. The GPU writes
/// the count, so a culling pass can compact its records and skip empty ones. The count buffer is held as its index
/// and generation so the payload stays within the command's 40 bytes.</remarks>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct MultiDrawIndexedIndirectCountCommand
{
    private readonly uint _countIndex;
    private readonly uint _countGeneration;

    public MultiDrawIndexedIndirectCountCommand(BufferHandle buffer, ulong offset, BufferHandle countBuffer, uint countOffset, uint maxDrawCount)
    {
        Buffer = buffer;
        Offset = offset;
        _countIndex = countBuffer.Index;
        _countGeneration = countBuffer.Generation;
        CountOffset = countOffset;
        MaxDrawCount = maxDrawCount;
    }

    public BufferHandle Buffer { get; }

    public ulong Offset { get; }

    public BufferHandle CountBuffer => new(_countIndex, _countGeneration);

    public uint CountOffset { get; }

    public uint MaxDrawCount { get; }
}

/// <summary>Mesh shader workgroups to launch, or task shader workgroups when the pipeline has a task stage.</summary>
/// <remarks>Only for a backend whose <see cref="IRenderer.SupportsMeshShaders"/> is true, with a pipeline from
/// <see cref="IRenderer.CreateMeshPipeline"/>.</remarks>
public readonly record struct DrawMeshTasksCommand(uint GroupCountX, uint GroupCountY, uint GroupCountZ);

/// <summary>Ray generation invocations to launch with the bound ray-tracing pipeline.</summary>
/// <remarks>Only for a backend whose <see cref="IRenderer.SupportsRayTracingPipeline"/> is true, inside a compute
/// pass.</remarks>
public readonly record struct TraceRaysCommand(uint Width, uint Height, uint Depth);
