using System.Numerics;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>This frame's GPU-driven instances: the store the GPU culled from and, per view, one
/// indexed-indirect record per group and the visible list its instances read.</summary>
/// <remarks>Passes that draw the groups bind <see cref="Draws"/> and <see cref="Visible"/> as their
/// group 0 storage and declare a read of <see cref="Arguments"/>. Each view owns a slice of
/// <see cref="Visible"/>, and a group's record already points its first instance into its view's
/// slice.</remarks>
internal readonly record struct GpuDrivenFrameData(
    GraphBuffer Arguments,
    BufferHandle ArgumentBuffer,
    GraphBuffer Draws,
    BufferHandle DrawBuffer,
    ulong DrawBytes,
    GraphBuffer Visible,
    BufferHandle VisibleBuffer,
    ulong VisibleBytes,
    BufferHandle InstanceBuffer,
    ulong InstanceBytes,
    BufferHandle PreviousModelBuffer,
    ulong PreviousModelBytes,
    ReadOnlyMemory<GpuDrawGroup> Groups,
    int GroupCount,
    uint Frame,
    Vector3 WorldMin,
    Vector3 WorldMax)
{
    public static FrameDataKey<GpuDrivenFrameData> Key { get; } = new("Pbr.GpuDriven");

    /// <summary>The camera's view: the prepass, motion vectors, depth priming and the main pass draw it.</summary>
    public const int CameraView = 0;

    /// <summary>The shadow casters' view, drawn into every shadow view.</summary>
    public const int ShadowView = 1;

    public const int ViewCount = 2;

    public bool Active => ArgumentBuffer.IsValid;

    /// <summary>The indirect draw of group <paramref name="group"/> in <paramref name="view"/>.</summary>
    public DrawIndexedIndirectCommand Command(int view, int group) =>
        new(ArgumentBuffer, ((ulong)view * (ulong)GroupCount + (ulong)group) * OcclusionCullingFeature.IndirectStride);
}
