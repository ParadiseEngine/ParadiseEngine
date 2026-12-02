using System.Numerics;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>This frame's GPU-driven instances: the store and group tables the GPU culls from and, for
/// the camera, one indexed-indirect record per group and the visible list its instances read.</summary>
/// <remarks>Passes that draw the groups bind <see cref="Draws"/> and <see cref="Visible"/> as their
/// group 0 storage and declare a read of <see cref="Arguments"/>. Each view owns a slice of
/// <see cref="Visible"/>, and a group's record already points its first instance into its view's
/// slice. With <see cref="Counted"/>, <see cref="Arguments"/> is the counted copy of the records the camera's views
/// draw from.</remarks>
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

    /// <summary>Where the backend draws with indirect counts: the records and counts the camera's views draw from.</summary>
    public GpuDrawCounts Counted { get; init; }

    /// <summary>The indirect draw of group <paramref name="group"/> in <paramref name="view"/>.</summary>
    public DrawIndexedIndirectCommand Command(int view, int group) =>
        new(ArgumentBuffer, ((ulong)view * (ulong)GroupCount + (ulong)group) * OcclusionCullingFeature.IndirectStride);

    /// <summary>Draws every group of <paramref name="view"/> from <see cref="ArgumentBuffer"/>, or with
    /// <see cref="Counted"/> one count draw per segment that skips its empty groups; see
    /// <see cref="DrawGroups{TPipelines}(ref RenderCommandEncoder, BufferHandle, int, TPipelines, MaterialResourceCache?)"/>.</summary>
    public int DrawGroups<TPipelines>(ref RenderCommandEncoder encoder, int view, TPipelines pipelines, MaterialResourceCache? materials = null)
        where TPipelines : struct, IGpuGroupPipelines =>
        DrawGroups(ref encoder, ArgumentBuffer, view, pipelines, materials, Counted);

    /// <summary>Draws every group of <paramref name="view"/> from the indirect records in <paramref name="arguments"/>,
    /// laid out like <see cref="ArgumentBuffer"/>, with the pipeline <paramref name="pipelines"/> chooses for each.</summary>
    /// <remarks>Consecutive groups that share a pipeline and buffers, and with <paramref name="materials"/> a material,
    /// draw as one run: one multi-draw call where <see cref="MultiDraw"/>, one indirect call per group otherwise.
    /// With <paramref name="materials"/> each run binds its material in group 2. A group whose pipeline is
    /// invalid is skipped. The caller binds every other group the pipelines read.</remarks>
    /// <returns>The calls issued.</returns>
    public int DrawGroups<TPipelines>(ref RenderCommandEncoder encoder, BufferHandle arguments, int view, TPipelines pipelines,
        MaterialResourceCache? materials = null)
        where TPipelines : struct, IGpuGroupPipelines =>
        DrawGroups(ref encoder, arguments, view, pipelines, materials, default);

    private int DrawGroups<TPipelines>(ref RenderCommandEncoder encoder, BufferHandle arguments, int view, TPipelines pipelines,
        MaterialResourceCache? materials, in GpuDrawCounts counts)
        where TPipelines : struct, IGpuGroupPipelines
    {
        var groups = Groups.Span;
        var activePipeline = default(PipelineHandle);
        var boundMaterial = -1;
        var calls = 0;
        for (var first = 0; first < groups.Length;)
        {
            var group = groups[first];
            var pipeline = pipelines.Pipeline(group);
            var material = group.Primitive.MaterialId;
            var end = first + 1;
            while (end < groups.Length && pipelines.Pipeline(groups[end]) == pipeline
                && (materials is null || groups[end].Primitive.MaterialId == material)
                && groups[end].VertexBuffer == group.VertexBuffer && groups[end].IndexBuffer == group.IndexBuffer)
                end++;
            var count = end - first;
            var start = first;
            first = end;
            if (!pipeline.IsValid) continue;
            if (activePipeline != pipeline)
            {
                encoder.SetPipeline(pipeline);
                activePipeline = pipeline;
            }
            if (materials is not null && boundMaterial != material)
            {
                encoder.SetBindGroup(2, materials.GetBindGroup(material));
                boundMaterial = material;
            }
            encoder.SetGeometry(group);
            calls += counts.Active ? DrawCountedRun(ref encoder, counts, view, start, count) : DrawRun(ref encoder, arguments, view, start, count);
        }
        return calls;
    }

    /// <summary>One count draw per segment of the run, each as many of the segment's records as drew instances.</summary>
    /// <remarks>A run never splits a segment: every pass chooses its pipeline, material and buffers by what a segment's
    /// groups share.</remarks>
    private int DrawCountedRun(ref RenderCommandEncoder encoder, in GpuDrawCounts counts, int view, int first, int count)
    {
        var calls = 0;
        for (var group = first; group < first + count; calls++)
        {
            var segment = counts.GroupSegments[group];
            var end = counts.SegmentStarts[segment + 1];
            encoder.MultiDrawIndexedIndirectCount(new MultiDrawIndexedIndirectCountCommand(counts.Arguments,
                ((ulong)view * (ulong)GroupCount + (ulong)group) * OcclusionCullingFeature.IndirectStride,
                counts.Counts, (uint)((view * counts.SegmentCount + segment) * sizeof(uint)), (uint)(end - group)));
            group = end;
        }
        return calls;
    }

    private int DrawRun(ref RenderCommandEncoder encoder, BufferHandle arguments, int view, int first, int count)
    {
        var offset = ((ulong)view * (ulong)GroupCount + (ulong)first) * OcclusionCullingFeature.IndirectStride;
        if (MultiDraw && count > 1)
        {
            encoder.MultiDrawIndexedIndirect(new MultiDrawIndexedIndirectCommand(arguments, offset, (uint)count));
            return 1;
        }
        for (var i = 0; i < count; i++)
            encoder.DrawIndexedIndirect(new DrawIndexedIndirectCommand(arguments, offset + (ulong)i * OcclusionCullingFeature.IndirectStride));
        return count;
    }
}

/// <summary>The counted records the camera's views draw from where the backend has indirect count draws, and the
/// segments they are counted by: runs of consecutive groups that share buffers, material, program and winding.</summary>
/// <param name="Arguments">The cull's records with each segment's drawing records moved to its front.</param>
/// <param name="Counts">One <c>uint</c> per view and segment: <c>view * SegmentCount + segment</c>.</param>
/// <param name="GroupSegments">The segment of each group.</param>
/// <param name="SegmentStarts">Each segment's first group, then the group count.</param>
internal readonly record struct GpuDrawCounts(BufferHandle Arguments, BufferHandle Counts, int[] GroupSegments, int[] SegmentStarts,
    uint SegmentCount)
{
    public bool Active => Arguments.IsValid;
}

/// <summary>Chooses the pipeline each GPU-driven group draws with in one pass, for
/// <see cref="GpuDrivenFrameData.DrawGroups{TPipelines}(ref RenderCommandEncoder, BufferHandle, int, TPipelines, MaterialResourceCache?)"/>.</summary>
/// <remarks>Implemented by a struct, so the draw loop is specialised and allocates nothing.</remarks>
internal interface IGpuGroupPipelines
{
    /// <summary>The pipeline <paramref name="group"/> draws with; an invalid handle skips it.</summary>
    PipelineHandle Pipeline(in GpuDrawGroup group);
}
