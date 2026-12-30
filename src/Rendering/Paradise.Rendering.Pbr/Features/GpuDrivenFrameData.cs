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

    /// <summary>The groups in the order of a shadow view's records, <see cref="GpuScene.ShadowOrder"/>.</summary>
    public ReadOnlyMemory<GpuDrawGroup> ShadowGroups { get; init; }

    /// <summary>The runs a shadow view draws <see cref="ShadowGroups"/> in.</summary>
    public int ShadowRuns { get; init; }

    /// <summary>Slots the store's buffers have room for.</summary>
    public int SlotCapacity { get; init; }

    /// <summary>Whether the cull passes count what they leave out (<see cref="GpuDrivenFeature.CountCulled"/>).</summary>
    public bool CountCulled { get; init; }

    /// <summary>The backend's <see cref="IRenderer.MergesIndirectDraws"/>.</summary>
    public bool MergedDraws { get; init; }

    /// <summary>The backend's <see cref="IRenderer.MaxIndirectCallsPerPass"/>; zero says none.</summary>
    public int MaxCallsPerPass { get; init; }

    /// <summary>Where <see cref="DrawGroups{TPipelines}(ref RenderCommandEncoder, int, TPipelines, MaterialResourceCache?)"/>
    /// counts the runs it forms, for <see cref="PbrPathReport"/>.</summary>
    public GpuRunStatistics? Runs { get; init; }

    /// <summary>Where any group's material is read from its record: for every place of every view's visible list, the
    /// record of the group that owns it, which the main pass binds as its record programs' per-instance vertex buffer.</summary>
    public BufferHandle RecordIndexBuffer { get; init; }

    public ulong RecordIndexBytes { get; init; }

    /// <summary>The indirect draw of group <paramref name="group"/> in <paramref name="view"/>.</summary>
    public DrawIndexedIndirectCommand Command(int view, int group) =>
        new(ArgumentBuffer, ((ulong)view * (ulong)GroupCount + (ulong)group) * OcclusionCullingFeature.IndirectStride);

    /// <summary>Draws every group of <paramref name="view"/> from <see cref="ArgumentBuffer"/>, or with
    /// <see cref="Counted"/> one count draw per segment that skips its empty groups; see
    /// <see cref="DrawGroups{TPipelines}(ref RenderCommandEncoder, BufferHandle, int, TPipelines, MaterialResourceCache?)"/>.</summary>
    public int DrawGroups<TPipelines>(ref RenderCommandEncoder encoder, int view, TPipelines pipelines, MaterialResourceCache? materials = null)
        where TPipelines : struct, IGpuGroupPipelines =>
        DrawGroups(ref encoder, Groups.Span, ArgumentBuffer, view, pipelines, materials, Counted);

    /// <summary>Draws every group of shadow view <paramref name="view"/> from the indirect records in
    /// <paramref name="arguments"/>, which hold a view's groups in the order of <see cref="ShadowGroups"/>.</summary>
    /// <returns>The calls issued.</returns>
    public int DrawShadowGroups<TPipelines>(ref RenderCommandEncoder encoder, BufferHandle arguments, int view, TPipelines pipelines)
        where TPipelines : struct, IGpuGroupPipelines =>
        DrawGroups(ref encoder, ShadowGroups.Span, arguments, view, pipelines, null, default);

    /// <summary>Draws every group of <paramref name="view"/> from the indirect records in <paramref name="arguments"/>,
    /// laid out like <see cref="ArgumentBuffer"/>, with the pipeline <paramref name="pipelines"/> chooses for each.</summary>
    /// <remarks>Consecutive groups that share a pipeline and buffers, and with <paramref name="materials"/> what they bind
    /// as their material (<see cref="GpuDrawGroup.MaterialKey"/>), draw as one run: one multi-draw call where
    /// <see cref="MultiDraw"/>, one indirect call per group otherwise. With <paramref name="materials"/> each run binds
    /// group 2: its material's own, or the table's for groups read from their records, whatever their materials. A group
    /// whose pipeline is invalid is skipped. The caller binds every other group the pipelines read.</remarks>
    /// <returns>The calls issued.</returns>
    public int DrawGroups<TPipelines>(ref RenderCommandEncoder encoder, BufferHandle arguments, int view, TPipelines pipelines,
        MaterialResourceCache? materials = null)
        where TPipelines : struct, IGpuGroupPipelines =>
        DrawGroups(ref encoder, Groups.Span, arguments, view, pipelines, materials, default);

    private int DrawGroups<TPipelines>(ref RenderCommandEncoder encoder, ReadOnlySpan<GpuDrawGroup> groups, BufferHandle arguments, int view,
        TPipelines pipelines, MaterialResourceCache? materials, in GpuDrawCounts counts)
        where TPipelines : struct, IGpuGroupPipelines
    {
        var activePipeline = default(PipelineHandle);
        var boundMaterial = int.MinValue;
        var calls = 0;
        Runs?.CountView(TPipelines.Pass);
        for (var first = 0; first < groups.Length;)
        {
            var group = groups[first];
            var pipeline = pipelines.Pipeline(group);
            var material = group.MaterialKey;
            var end = first + 1;
            var boundary = GpuRunBreak.None;
            for (; end < groups.Length; end++)
            {
                boundary = BreakBetween(group, pipeline, groups[end], pipelines.Pipeline(groups[end]), materials is not null);
                if (boundary != GpuRunBreak.None) break;
            }
            Runs?.CountRun(TPipelines.Pass, pipeline.IsValid, boundary);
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
                encoder.SetBindGroup(2, material == GpuDrawGroup.RecordsKey ? materials.RecordBindGroup : materials.GetBindGroup(material));
                boundMaterial = material;
            }
            encoder.SetGeometry(group);
            calls += counts.Active ? DrawCountedRun(ref encoder, counts, view, start, count) : DrawRun(ref encoder, arguments, view, start, count);
        }
        return calls;
    }

    /// <summary>What ends a run of groups that starts with <paramref name="run"/> before <paramref name="next"/>, if anything.</summary>
    private static GpuRunBreak BreakBetween(in GpuDrawGroup run, PipelineHandle pipeline, in GpuDrawGroup next, PipelineHandle nextPipeline,
        bool bindsMaterials) =>
        nextPipeline != pipeline ? GpuRunBreak.Pipeline
        : bindsMaterials && next.MaterialKey != run.MaterialKey ? GpuRunBreak.Material
        : next.VertexBuffer != run.VertexBuffer || next.IndexBuffer != run.IndexBuffer ? GpuRunBreak.Buffers
        : GpuRunBreak.None;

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
    /// <summary>The pass that draws with these pipelines, which <see cref="PbrPathReport"/> counts the runs under.</summary>
    static abstract PbrGeometryPass Pass { get; }

    /// <summary>The pipeline <paramref name="group"/> draws with; an invalid handle skips it.</summary>
    PipelineHandle Pipeline(in GpuDrawGroup group);
}

/// <summary>What ends a run of GPU-driven groups: the first difference of the next group, in this order.</summary>
internal enum GpuRunBreak : byte
{
    None,
    Pipeline,
    Material,
    Buffers,
}

/// <summary>The runs the GPU-driven groups formed in each pass of a frame, which <see cref="PbrPathReport.Runs"/> reports.</summary>
internal sealed class GpuRunStatistics
{
    private readonly int[] _views = new int[PbrPathReport.PassCount];
    private readonly int[] _runs = new int[PbrPathReport.PassCount];
    private readonly int[] _breaks = new int[PbrPathReport.PassCount * 4];

    public void Reset()
    {
        Array.Clear(_views);
        Array.Clear(_runs);
        Array.Clear(_breaks);
    }

    public void CountView(PbrGeometryPass pass) => _views[(int)pass]++;

    /// <summary>Counts a run, if <paramref name="drawn"/>, and what ended it.</summary>
    public void CountRun(PbrGeometryPass pass, bool drawn, GpuRunBreak boundary)
    {
        if (drawn) _runs[(int)pass]++;
        _breaks[(int)pass * 4 + (int)boundary]++;
    }

    public PbrRunCounts Of(PbrGeometryPass pass)
    {
        var breaks = (int)pass * 4;
        return new PbrRunCounts(_views[(int)pass], _runs[(int)pass], _breaks[breaks + (int)GpuRunBreak.Material],
            _breaks[breaks + (int)GpuRunBreak.Pipeline], _breaks[breaks + (int)GpuRunBreak.Buffers]);
    }
}
