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
