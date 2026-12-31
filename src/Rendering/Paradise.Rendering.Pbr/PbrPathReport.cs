using System.Runtime.CompilerServices;

namespace Paradise.Rendering.Pbr;

/// <summary>Why frame extraction leaves an instance off the GPU-driven path; <see cref="None"/> for one the path draws.</summary>
/// <remarks>An instance gets one reason, the first that applies in the order of the values: the frame's, then the
/// instance's, then its mesh's. A mesh takes the earliest reason of any primitive of any of its levels. They come from
/// the predicates extraction decides by (<c>PbrFrameData.Extract</c>), so the report follows the behaviour.</remarks>
public enum PbrPathReason : byte
{
    /// <summary>Drawn by the GPU-driven path.</summary>
    None,

    /// <summary>The mesh has no primitives at level 0, so no path draws the instance.</summary>
    NoPrimitives,

    /// <summary>The frame does not ask for the path: <see cref="PbrVisibility.GpuDriven"/> is false or the
    /// <c>rendering.gpuDriven</c> switch is off.</summary>
    PathOff,

    /// <summary>The backend does not honour a non-zero indirect first instance (<see cref="IRenderer.SupportsIndirectFirstInstance"/>).</summary>
    NoIndirectFirstInstance,

    /// <summary>Instancing is off: <see cref="PbrInstancing.Enabled"/> is false or the <c>rendering.instancing</c> switch is off.</summary>
    InstancingOff,

    /// <summary>The instance only casts shadows (<see cref="PbrInstance.ShadowsOnly"/>).</summary>
    ShadowsOnly,

    /// <summary>The mesh has more levels of detail than the path's level state holds.</summary>
    TooManyLevels,

    /// <summary>A primitive is skinned.</summary>
    Skinned,

    /// <summary>A primitive's vertices are rewritten by the host (<c>dynamic: true</c> at upload).</summary>
    DynamicGeometry,

    /// <summary>A primitive has no bounds (both corners zero).</summary>
    MissingBounds,

    /// <summary>A primitive's program does not promise to keep its vertices inside the mesh's bounds
    /// (<see cref="MaterialProgramOptions.PreservesMeshBounds"/>), as a wind or wave shader would not, or is a
    /// surface shader with a vertex hook.</summary>
    Deforming,

    /// <summary>A primitive's material is alpha-blended.</summary>
    Blended,

    /// <summary>A primitive's material is alpha-tested (cutout).</summary>
    Cutout,

    /// <summary>A primitive's program has no instanced entry point.</summary>
    NoInstancedProgram,
}

/// <summary>Why the GPU-driven path's main pass binds a material's own group instead of reading its record
/// (<see cref="PbrVisibility.MaterialRecords"/>); <see cref="None"/> for one it reads.</summary>
/// <remarks>A material gets one reason, the first that applies in the order of the values: the frame's, then the
/// material's own. They come from what the path decides by when its groups form (<c>GpuScene.RebuildGroups</c>,
/// <c>MaterialResourceCache.DrawRecordOf</c>), so the report follows the behaviour.</remarks>
public enum PbrRecordReason : byte
{
    /// <summary>Read from its record.</summary>
    None,

    /// <summary>The backend has no bindless tables (<see cref="PbrRenderer.SupportsMaterialRecords"/> is false).</summary>
    NoBindlessTables,

    /// <summary><see cref="PbrVisibility.MaterialRecords"/> is <see cref="PbrMaterialRecords.Off"/>.</summary>
    RecordsOff,

    /// <summary><see cref="PbrVisibility.MaterialRecords"/> is <see cref="PbrMaterialRecords.Automatic"/> and the groups hold
    /// fewer distinct materials with a record than <see cref="PbrVisibility.MaterialRecordThreshold"/>.</summary>
    BelowThreshold,

    /// <summary>The material binds something a record does not hold: an extra entry or a frame target, or bindings of its
    /// program's own that are more than one uniform block and plain 2D textures.</summary>
    OwnBindings,

    /// <summary>The material's program has no record program, or none of the variant that draws the material.</summary>
    /// <remarks>Now, or when the material was made: a record is given then and never later, so a material made while its
    /// program had no record program keeps this reason after a reload brings one.</remarks>
    NoRecordProgram,

    /// <summary>The table had no room when the material was made: <see cref="PbrRenderer.MaxMaterialRecords"/> materials had a
    /// record, or its textures found no slot.</summary>
    TableFull,
}

/// <summary>Materials of the GPU-driven groups and the groups that draw them.</summary>
/// <param name="Materials">Distinct materials.</param>
/// <param name="Groups">Groups, one per primitive and winding in use, at every level of detail.</param>
public readonly record struct PbrRecordCounts(int Materials, int Groups);

/// <summary>The raster passes that draw scene geometry, as <see cref="PbrPathReport"/> counts them.</summary>
public enum PbrGeometryPass : byte
{
    /// <summary><c>Main</c>, or <c>Main.Opaque</c> and <c>Main.Blend</c> where scene colour capture splits it.</summary>
    Main,

    /// <summary><c>Main.DepthPrime</c> and, with GPU-driven occlusion, <c>Main.DepthPrime.Late</c>.</summary>
    DepthPrime,

    /// <summary><c>Prepass.DepthNormal</c>.</summary>
    Prepass,

    /// <summary>The shadow atlas, every shadow view in it.</summary>
    Shadows,

    /// <summary><c>MotionVectors.Geometry</c>.</summary>
    MotionVectors,

    /// <summary><c>Visibility.OccluderDepth</c>, CPU-path occlusion's occluders.</summary>
    OccluderDepth,
}

/// <summary>The kinds of view that cull, as <see cref="PbrCullCounts"/> counts them.</summary>
public enum PbrCullView : byte
{
    /// <summary>The camera, whose verdict its every pass shares.</summary>
    Camera,

    /// <summary>A sun's cascades.</summary>
    Cascades,

    /// <summary>Spot lights' views and point lights' faces.</summary>
    LocalShadows,
}

/// <summary>Why a view leaves a draw out, the first that applies in the order of the values.</summary>
public enum PbrCullReason : byte
{
    /// <summary>Outside the view.</summary>
    Frustum,

    /// <summary>Too small on it (<see cref="PbrVisibility.MinScreenPixels"/>, <see cref="PbrVisibility.MinShadowTexels"/>).</summary>
    Size,

    /// <summary>Behind other geometry; the camera's views alone.</summary>
    Occlusion,
}

/// <summary>Draws the culling left out, one a primitive of an instance's level and a view it was left out of.</summary>
/// <remarks>A shadow view that keeps its tile (see SHADOWS.md) culls nothing, so it counts nothing.</remarks>
public struct PbrCullCounts
{
    public const int ViewCount = (int)PbrCullView.LocalShadows + 1;
    public const int ReasonCount = (int)PbrCullReason.Occlusion + 1;

    private Table _counts;

    /// <summary>The draws <paramref name="view"/> left out for <paramref name="reason"/>.</summary>
    public readonly int this[PbrCullView view, PbrCullReason reason] => _counts[(int)view * ReasonCount + (int)reason];

    internal void Add(PbrCullView view, PbrCullReason reason, int draws) => _counts[(int)view * ReasonCount + (int)reason] += draws;

    [InlineArray(ViewCount * ReasonCount)]
    private struct Table
    {
        private int _element;
    }
}

/// <summary>How a draw call reaches the GPU.</summary>
public enum PbrDrawPath : byte
{
    /// <summary>An indirect or multi-draw call of the GPU-driven path's groups.</summary>
    GpuDriven,

    /// <summary>A CPU-path call that draws more than one instance, or an occlusion-culled batch's indirect call.</summary>
    CpuInstanced,

    /// <summary>A CPU-path call that draws one instance, or an occlusion-culled draw's indirect call.</summary>
    CpuPerDraw,
}

/// <summary>Draw calls and what they draw.</summary>
/// <param name="Calls">Every call, a multi-draw counting once.</param>
/// <param name="IndirectCalls">The calls among <paramref name="Calls"/> whose instance count the GPU decides, which
/// <paramref name="Instances"/> and <paramref name="Triangles"/> leave out.</param>
/// <param name="Instances">Instances the direct calls draw: one per primitive drawn.</param>
/// <param name="Triangles">Triangles the direct calls draw, every instance's.</param>
public readonly record struct PbrDrawCounts(long Calls, long IndirectCalls, long Instances, long Triangles)
{
    public static PbrDrawCounts operator +(PbrDrawCounts a, PbrDrawCounts b) =>
        new(a.Calls + b.Calls, a.IndirectCalls + b.IndirectCalls, a.Instances + b.Instances, a.Triangles + b.Triangles);
}

/// <summary>Scene content as frame extraction sees it.</summary>
/// <param name="Instances">Scene instances.</param>
/// <param name="Primitives">The primitives extraction lists for them: the camera's level, or for a shadows-only
/// instance the shadow level's opaque primitives. For GPU-driven instances, whose level the GPU selects, level 0.</param>
/// <param name="Triangles">The triangles of those primitives.</param>
public readonly record struct PbrContentCounts(int Instances, int Primitives, long Triangles)
{
    public static PbrContentCounts operator +(PbrContentCounts a, PbrContentCounts b) =>
        new(a.Instances + b.Instances, a.Primitives + b.Primitives, a.Triangles + b.Triangles);
}

/// <summary>How the GPU-driven groups of a pass formed runs: consecutive groups that share their pipeline, buffers and,
/// in the main pass, material, which one multi-draw call draws.</summary>
/// <param name="Views">The times the pass drew its groups: once per view (shadow views, occlusion phases).</param>
/// <param name="Runs">Runs drawn, over every view: the multi-draw calls a backend with multi-draw indirect issues.</param>
/// <param name="MaterialBreaks">Boundaries between runs where the material changes and the pipeline does not.</param>
/// <param name="PipelineBreaks">Boundaries where the pipeline changes: a program or facing (cull mode and winding).
/// Groups a pass does not draw, such as non-occluders in depth priming, form runs of their own that are not drawn.</param>
/// <param name="BufferBreaks">Boundaries where only the vertex or index buffer changes: another page of the geometry
/// pool, or another primitive on a backend that neither multi-draws nor merges indirect draws, where geometry is not
/// pooled.</param>
public readonly record struct PbrRunCounts(int Views, int Runs, int MaterialBreaks, int PipelineBreaks, int BufferBreaks)
{
    public int Breaks => MaterialBreaks + PipelineBreaks + BufferBreaks;

    public static PbrRunCounts operator +(PbrRunCounts a, PbrRunCounts b) =>
        new(a.Views + b.Views, a.Runs + b.Runs, a.MaterialBreaks + b.MaterialBreaks, a.PipelineBreaks + b.PipelineBreaks,
            a.BufferBreaks + b.BufferBreaks);
}

/// <summary>The pipelines a geometry pass binds, on every path.</summary>
/// <param name="Binds">The times the pass binds a pipeline. A pass binds one only where it differs from the last, so on
/// the CPU path this is how often consecutive draws change pipeline.</param>
/// <param name="Unused">Those among <paramref name="Binds"/> that no draw follows before the next bind or the pass's end.</param>
public readonly record struct PbrPipelineCounts(long Binds, long Unused)
{
    public static PbrPipelineCounts operator +(PbrPipelineCounts a, PbrPipelineCounts b) => new(a.Binds + b.Binds, a.Unused + b.Unused);
}

/// <summary>What one frame left off the GPU-driven path and why, and what each geometry pass drew on each path.</summary>
/// <remarks>Read it from <see cref="PbrRenderer.LastPathReport"/> between frames. Content by reason comes from frame
/// extraction; draws and pipeline binds by pass from the frame's recorded commands, so they count what was submitted,
/// before any GPU culling; runs from the GPU-driven path's draw loop.</remarks>
public struct PbrPathReport
{
    public const int PassCount = (int)PbrGeometryPass.OccluderDepth + 1;
    public const int PathCount = (int)PbrDrawPath.CpuPerDraw + 1;
    public const int ReasonCount = (int)PbrPathReason.NoInstancedProgram + 1;
    public const int RecordReasonCount = (int)PbrRecordReason.TableFull + 1;

    private DrawTable _draws;
    private ReasonTable _content;
    private RunTable _runs;
    private RecordTable _records;
    private PipelineTable _pipelines;

    /// <summary>What the frame's views left out on the CPU path. What the GPU decides, for GPU-driven instances and by occlusion,
    /// is <see cref="PbrRenderer.TryReadGpuCulled"/>'s.</summary>
    public PbrCullCounts Culled { get; internal set; }

    /// <summary>Whether the frame ran the GPU-driven path: the scene asked for it and the backend and instancing allow it.</summary>
    public bool GpuDriven { get; internal set; }

    /// <summary>Every scene instance of the frame, whatever its reason.</summary>
    public readonly int Instances
    {
        get
        {
            var instances = 0;
            for (var r = 0; r < ReasonCount; r++) instances += _content[r].Instances;
            return instances;
        }
    }

    /// <summary>The content left off the GPU-driven path, for every reason but <see cref="PbrPathReason.None"/>.</summary>
    public readonly PbrContentCounts OffPath
    {
        get
        {
            var total = default(PbrContentCounts);
            for (var r = 1; r < ReasonCount; r++) total += _content[r];
            return total;
        }
    }

    /// <summary>The content extraction gave <paramref name="reason"/>.</summary>
    public readonly PbrContentCounts Content(PbrPathReason reason) => _content[(int)reason];

    /// <summary>What <paramref name="pass"/> drew on <paramref name="path"/>.</summary>
    public readonly PbrDrawCounts Draws(PbrGeometryPass pass, PbrDrawPath path) => _draws[DrawIndex(pass, path)];

    /// <summary>What <paramref name="pass"/> drew on every path.</summary>
    public readonly PbrDrawCounts Draws(PbrGeometryPass pass)
    {
        var total = default(PbrDrawCounts);
        for (var p = 0; p < PathCount; p++) total += _draws[DrawIndex(pass, (PbrDrawPath)p)];
        return total;
    }

    /// <summary>What every geometry pass drew on <paramref name="path"/>.</summary>
    public readonly PbrDrawCounts Draws(PbrDrawPath path)
    {
        var total = default(PbrDrawCounts);
        for (var p = 0; p < PassCount; p++) total += _draws[DrawIndex((PbrGeometryPass)p, path)];
        return total;
    }

    /// <summary>The runs the GPU-driven groups formed in <paramref name="pass"/>; none on a frame without the path.</summary>
    public readonly PbrRunCounts Runs(PbrGeometryPass pass) => _runs[(int)pass];

    /// <summary>The materials of the GPU-driven groups, and those groups, that the main pass draws for
    /// <paramref name="reason"/>: from their records for <see cref="PbrRecordReason.None"/>, binding each material's own group
    /// for any other. None on a frame without the path.</summary>
    public readonly PbrRecordCounts Records(PbrRecordReason reason) => _records[(int)reason];

    /// <summary>Whether the frame's main pass read any material from its record.</summary>
    public readonly bool MaterialRecords => _records[(int)PbrRecordReason.None].Groups > 0;

    internal void SetRecords(PbrRecordReason reason, PbrRecordCounts counts) => _records[(int)reason] = counts;

    /// <summary>The pipelines <paramref name="pass"/> bound.</summary>
    public readonly PbrPipelineCounts Pipelines(PbrGeometryPass pass) => _pipelines[(int)pass];

    internal void AddPipelines(PbrGeometryPass pass, PbrPipelineCounts counts) => _pipelines[(int)pass] += counts;

    internal void SetContent(PbrPathReason reason, PbrContentCounts counts) => _content[(int)reason] = counts;

    internal void SetRuns(PbrGeometryPass pass, PbrRunCounts counts) => _runs[(int)pass] = counts;

    internal void AddDraw(PbrGeometryPass pass, PbrDrawPath path, PbrDrawCounts counts) => _draws[DrawIndex(pass, path)] += counts;

    private static int DrawIndex(PbrGeometryPass pass, PbrDrawPath path) => (int)pass * PathCount + (int)path;

    [InlineArray(PassCount * PathCount)]
    private struct DrawTable
    {
        private PbrDrawCounts _element;
    }

    [InlineArray(ReasonCount)]
    private struct ReasonTable
    {
        private PbrContentCounts _element;
    }

    [InlineArray(PassCount)]
    private struct RunTable
    {
        private PbrRunCounts _element;
    }

    [InlineArray(RecordReasonCount)]
    private struct RecordTable
    {
        private PbrRecordCounts _element;
    }

    [InlineArray(PassCount)]
    private struct PipelineTable
    {
        private PbrPipelineCounts _element;
    }
}
