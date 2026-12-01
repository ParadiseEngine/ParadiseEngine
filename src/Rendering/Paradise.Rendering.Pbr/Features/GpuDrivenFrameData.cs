using System.Numerics;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>This frame's GPU-driven instances: the store and group tables the GPU culls from and, for
/// the camera, one indexed-indirect record per group and the visible list its instances read.</summary>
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
    GraphBuffer LodStates,
    ulong LodStateBytes,
    GpuTables Tables,
    ReadOnlyMemory<GpuDrawGroup> Groups,
    int GroupCount,
    int SlotCount,
    int VisibleCapacity,
    uint Frame,
    Vector3 WorldMin,
    Vector3 WorldMax,
    bool Occlusion)
{
    public static FrameDataKey<GpuDrivenFrameData> Key { get; } = new("Pbr.GpuDriven");

    /// <summary>The camera's view: every instance its frustum keeps, which the prepass and motion vectors draw,
    /// and depth priming and the main pass without <see cref="Occlusion"/>.</summary>
    public const int CameraView = 0;

    /// <summary>With <see cref="Occlusion"/>: the instances visible last frame, drawn by the first depth priming pass.</summary>
    public const int FirstPhaseView = 1;

    /// <summary>With <see cref="Occlusion"/>: the instances the depth pyramid shows visible that the first phase did not draw.</summary>
    public const int SecondPhaseView = 2;

    public const int ViewCount = 1;
    public const int OcclusionViewCount = 3;

    /// <summary>The first phase's depth priming, relative to <see cref="RenderPassEvent.Opaque"/>: before the pyramid and its cull.</summary>
    public const int FirstPhaseOffset = -10;

    /// <summary>The second phase's depth priming, relative to <see cref="RenderPassEvent.Opaque"/>: after the second cull, before the main pass.</summary>
    public const int SecondPhaseOffset = -1;

    public bool Active => ArgumentBuffer.IsValid;

    /// <summary>The indirect draw of group <paramref name="group"/> in <paramref name="view"/>.</summary>
    public DrawIndexedIndirectCommand Command(int view, int group) =>
        new(ArgumentBuffer, ((ulong)view * (ulong)GroupCount + (ulong)group) * OcclusionCullingFeature.IndirectStride);
}
