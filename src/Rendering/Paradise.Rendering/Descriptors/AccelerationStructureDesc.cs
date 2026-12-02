using System.Numerics;

namespace Paradise.Rendering;

/// <summary>One triangle mesh for a bottom-level acceleration structure: positions read as three floats at the
/// start of every <paramref name="VertexStride"/>-byte vertex, and a triangle list of indices.</summary>
/// <remarks>The buffers need <see cref="BufferUsage.Vertex"/>, <see cref="BufferUsage.Index"/> or
/// <see cref="BufferUsage.Storage"/> usage, which is what a backend makes readable by acceleration-structure builds.</remarks>
public readonly record struct BottomLevelAccelerationStructureDesc(
    string? Name,
    BufferHandle VertexBuffer,
    ulong VertexOffset,
    uint VertexStride,
    uint VertexCount,
    BufferHandle IndexBuffer,
    ulong IndexOffset,
    uint IndexCount,
    IndexFormat IndexFormat,
    bool Opaque = true);

/// <summary>One instance of a bottom-level acceleration structure in a top-level one.</summary>
/// <param name="Transform">Object to world, in the engine's row-vector convention; its translation is the fourth row.</param>
/// <param name="InstanceId">The 24-bit value shaders read as the hit's instance ID.</param>
/// <param name="Mask">Rays whose cull mask shares no bit with it skip the instance.</param>
public readonly record struct AccelerationStructureInstanceDesc(
    Matrix4x4 Transform,
    uint InstanceId,
    AccelerationStructureHandle BottomLevel,
    byte Mask = 0xFF,
    bool Opaque = true);
