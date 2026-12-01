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
    bool Occlusion,
    bool MultiDraw)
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

    /// <summary>Draws the run of <paramref name="count"/> groups from <paramref name="first"/> in <paramref name="view"/>; see <see cref="Draw(ref RenderCommandEncoder, BufferHandle, int, int, int, int, bool)"/>.</summary>
    public int Draw(ref RenderCommandEncoder encoder, int view, int first, int count) =>
        Draw(ref encoder, ArgumentBuffer, GroupCount, view, first, count, MultiDraw);

    /// <summary>Draws a run of groups from consecutive indirect records: one multi-draw call where
    /// <paramref name="multiDraw"/>, one indirect call per group otherwise.</summary>
    /// <remarks>Every group of the run must share the pipeline, bind groups and buffers bound for it.</remarks>
    /// <returns>The calls issued.</returns>
    public static int Draw(ref RenderCommandEncoder encoder, BufferHandle arguments, int groupCount, int view, int first, int count, bool multiDraw)
    {
        var offset = ((ulong)view * (ulong)groupCount + (ulong)first) * OcclusionCullingFeature.IndirectStride;
        if (multiDraw && count > 1)
        {
            encoder.MultiDrawIndexedIndirect(new MultiDrawIndexedIndirectCommand(arguments, offset, (uint)count));
            return 1;
        }
        for (var i = 0; i < count; i++)
            encoder.DrawIndexedIndirect(new DrawIndexedIndirectCommand(arguments, offset + (ulong)i * OcclusionCullingFeature.IndirectStride));
        return count;
    }

    /// <summary>Whether two groups read the same buffers, which a run of groups drawn by one multi-draw call must.</summary>
    public static bool SameGeometry(in GpuDrawGroup a, in GpuDrawGroup b) =>
        a.VertexBuffer == b.VertexBuffer && a.IndexBuffer == b.IndexBuffer;
}
