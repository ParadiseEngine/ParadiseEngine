using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Draws eligible opaque instances from a persistent GPU instance store, grouped by primitive
/// and drawn with one indexed-indirect call per group and view.</summary>
/// <remarks>Active when <see cref="PbrVisibility.GpuDriven"/> asks for it, instancing is on and the
/// backend honours a non-zero indirect first instance. Instances whose every level is rigid, static,
/// bounded and drawn by an instanced opaque program leave the CPU draw lists; the rest keep the CPU
/// path in the same frame. A compute pass selects each instance's levels of detail by projected size or error,
/// as <see cref="PbrLod"/> describes and the CPU path's selection does, with the hysteresis state kept
/// per slot, and lists each instance the camera's frustum keeps in the groups of its level;
/// <see cref="ShadowFeature"/> culls the same store for each shadow view at the shadow level.
/// With <see cref="PbrVisibility.OcclusionEnabled"/> the camera's shading draws split into two phases:
/// depth priming draws the instances visible last frame, a hierarchical depth pyramid is built from
/// that depth, and the instances it does not hide that were not drawn yet are drawn after it. This
/// replaces <see cref="OcclusionCullingFeature"/> for the frame, so the instances left on the CPU path
/// are not occlusion-culled in it (#466).
/// <para>Where the backend draws with an indirect count (<see cref="IRenderer.SupportsMultiDrawIndirectCount"/>), a
/// compute pass after each cull moves every segment's drawing records to its front and counts them, and the camera's
/// views draw each segment with one count draw that skips the groups the cull left empty.</para></remarks>
public sealed class GpuDrivenFeature : IRenderFeature, IEngineProgramUser
{
    private readonly PbrContext _ctx;
    private readonly GpuScene _scene;
    private BindGroupLayoutDesc? _compactGroup;
    private ComputePipelineHandle _compact;
    private BufferHandle _compactUniforms;
    private GpuCompactUniformsGpu _compactCounts;
    private GrowableBuffer _countedArguments;
    private GrowableBuffer _drawCounts;
    private GrowableBuffer _segmentTable;
    private int[] _groupSegments = [];
    private int[] _segmentStarts = [];
    private uint[] _segmentRanges = [];
    private BindGroupLayoutDesc? _cullGroup;
    private ComputePipelineHandle _reset;
    private ComputePipelineHandle _cullCamera;
    private ComputePipelineHandle _cullOcclusion;
    private GpuDepthPyramid? _pyramid;
    private BufferHandle _uniforms;
    private GpuCullUniformsGpu _cull;
    private GrowableBuffer _arguments;
    private GrowableBuffer _visible;
    private GrowableBuffer _recordIndices;
    private int _recordIndexRebuild = -1;
    private int _recordIndexViews;
    private bool _wasActive;
    private PbrScene? _source;
    // Whether the last frame culled by size, so that the slots' states say what it decided.
    private bool _culledBySize;

    internal GpuDrivenFeature(PbrContext ctx)
    {
        _ctx = ctx;
        _scene = new GpuScene(ctx.Renderer);
    }

    public FeatureDefinition Definition => PbrFeatures.GpuDriven;
    public FrameRequirements Requires => FrameRequirements.None;

    /// <summary>Whether this frame drew instances through the GPU-driven path.</summary>
    public bool Active { get; private set; }

    /// <summary>Instances the store holds.</summary>
    public int InstanceCount => _scene.LiveCount;

    /// <summary>Groups each view draws, one indirect call each.</summary>
    public int GroupCount => _scene.GroupCount;

    /// <summary>Instance slots uploaded this frame; zero for a frame in which nothing changed.</summary>
    public int UploadedInstances => _scene.UploadedSlots;

    /// <summary>Whether the cull passes count, on the GPU, what they leave out, for <see cref="PbrRenderer.TryReadGpuCulled"/>;
    /// false by default, as every instance left out then costs an atomic addition.</summary>
    public bool CountCulled { get; set; }

    /// <summary>Whether this frame's camera views draw with indirect counts, skipping empty groups.</summary>
    public bool CountedDraws { get; private set; }

    /// <summary>Bytes of the counts a cull pass keeps past its indirect records, one word a <see cref="PbrCullReason"/> (and,
    /// for shadows, kind of view): what it left out, where <see cref="CountCulled"/> asks.</summary>
    internal const ulong CulledCountBytes = 8 * sizeof(uint);

    /// <summary>Whether the last frame's cull passes counted, whatever <see cref="CountCulled"/> says since.</summary>
    internal bool CountedCulled { get; private set; }

    /// <summary>Where <see cref="ArgumentBuffer"/> holds the camera's.</summary>
    internal ulong CulledCountOffset { get; private set; }

    internal GpuScene Scene => _scene;
    internal BufferHandle ArgumentBuffer => _arguments.Buffer;
    internal BufferHandle VisibleBuffer => _visible.Buffer;
    internal GpuDepthPyramid? Pyramid => _pyramid;

    public void Resize(uint width, uint height) { }

    public void OnEnabledChanged(bool enabled)
    {
        Active = false;
        _scene.Clear();
        _wasActive = false;
    }

    public void Setup(in FrameContext frame)
    {
        Active = false;
        CountedDraws = false;
        if (!_ctx.Frame.GpuDriven)
        {
            if (_wasActive) _scene.Clear();
            _wasActive = false;
            return;
        }
        _wasActive = true;
        // Another scene starts without remembered levels, as the CPU path's selection does.
        if (!ReferenceEquals(_source, _ctx.Scene))
        {
            _source = _ctx.Scene;
            _scene.Clear();
        }
        EnsurePipelines();
        _scene.Sync(_ctx.Frame.GpuInstances, _ctx.Materials, GpuRecordUse.Of(_ctx.Scene.Visibility, _ctx.Programs.SupportsRecords));
        if (_scene.LiveCount == 0 || _scene.GroupCount == 0) return;
        Active = true;

        var occlusion = _ctx.Frame.GpuOcclusion;
        var views = occlusion ? GpuDrivenFrameData.OcclusionViewCount : GpuDrivenFrameData.ViewCount;
        var groups = _scene.GroupCount;
        var pyramid = _pyramid!;
        pyramid.Ensure(_ctx.RenderSize.Width, _ctx.RenderSize.Height);
        var visibleCapacity = Math.Max(1, _scene.VisibleCapacity);
        EnsureOutputs(views * groups, views * visibleCapacity);
        CulledCountOffset = (ulong)(views * groups) * OcclusionCullingFeature.IndirectStride;
        if (_scene.UsesRecords) PrepareRecords(views);
        var culls = frame.Blackboard.TryGet(VisibilityFrameData.Key, out var visibility);
        _cull = new GpuCullUniformsGpu
        {
            ViewProj = _ctx.ViewProjection,
            Slots = (uint)_scene.SlotCount,
            Groups = (uint)groups,
            Views = (uint)views,
            VisibleCapacity = (uint)visibleCapacity,
            Tables = _scene.Tables.Offsets,
            Lod = LodParameters(_ctx.Scene.Lod, _ctx.Scene.Camera.Projection.M22),
            LodError = new Vector4(LodSelection.PixelScale(_ctx.Scene.Camera.Projection.M22, _ctx.OutputSize.Height),
                LodSelection.DepthPerUnit(_ctx.ViewProjection), LodSelection.Finite(_ctx.Scene.Lod.MaxErrorPixels), visibility.Size.Minimum),
            FrustumCulling = culls && !visibility.FrustumSkipped ? 1u : 0u,
            ForcedLevel = _ctx.Scene.Lod.ForcedLevel >= 0 ? (uint)_ctx.Scene.Lod.ForcedLevel : uint.MaxValue,
            Occlusion = occlusion ? 1u : 0u,
            PyramidLevels = (uint)pyramid.LevelCount,
            Width = _ctx.RenderSize.Width,
            Height = _ctx.RenderSize.Height,
            TilesX = pyramid.TilesX,
            TilesY = pyramid.TilesY,
            CountCulled = CountCulled ? 1u : 0u,
            RemembersSmall = _culledBySize ? 1u : 0u,
        };
        _culledBySize = visibility.Size.Active;
        CountedCulled = CountCulled;
        _ctx.Renderer.UpdateBuffer<GpuCullUniformsGpu>(_uniforms, 0, MemoryMarshal.CreateReadOnlySpan(ref _cull, 1));

        var graph = frame.Graph;
        var arguments = graph.ImportBuffer(_arguments.Buffer, GraphResourceScope.GraphOnly);
        var visible = graph.ImportBuffer(_visible.Buffer, GraphResourceScope.GraphOnly);
        var draws = graph.ImportBuffer(_scene.DrawBuffer, GraphResourceScope.GraphOnly);
        var lodStates = graph.ImportBuffer(_scene.LodStateBuffer, GraphResourceScope.GraphOnly);
        var argumentBytes = CulledCountOffset;
        var cullBytes = argumentBytes + CulledCountBytes;
        var visibleBytes = (ulong)(views * visibleCapacity) * sizeof(uint);
        // This pass's group binds the pyramid untracked: only cullOcclusion reads it, after it is built.
        graph.AddComputePass("GpuDriven.Cull", RenderPassEvent.BeforeShadows)
            .BindGroup(0, "PbrGpuCull", _cullGroup!,
            [
                GraphBinding.Buffer(0, _uniforms, 0, (ulong)Unsafe.SizeOf<GpuCullUniformsGpu>()),
                GraphBinding.Buffer(1, _scene.InstanceBuffer, 0, _scene.InstanceBytes),
                GraphBinding.Buffer(2, _scene.Tables.Buffer, 0, _scene.Tables.Bytes),
                GraphBinding.TrackedBuffer(3, draws, 0, _scene.DrawBytes, write: true),
                GraphBinding.TrackedBuffer(4, arguments, 0, cullBytes, write: true),
                GraphBinding.TrackedBuffer(5, visible, 0, visibleBytes, write: true),
                GraphBinding.TrackedBuffer(6, lodStates, 0, _scene.LodStateBytes, write: true),
                GraphBinding.Buffer(7, pyramid.Buffer, 0, pyramid.Bytes),
            ])
            .Record(this, RecordCull);
        var counted = CountsDraws;
        var drawArguments = arguments;
        GraphBuffer drawCounts = default;
        if (counted)
        {
            PrepareCounting(views, groups);
            drawArguments = graph.ImportBuffer(_countedArguments.Buffer, GraphResourceScope.GraphOnly);
            drawCounts = graph.ImportBuffer(_drawCounts.Buffer, GraphResourceScope.GraphOnly);
            DeclareCompaction(graph, "GpuDriven.Count", RenderPassEvent.BeforeShadows, 1, arguments, argumentBytes, drawArguments, drawCounts);
            CountedDraws = true;
        }
        if (occlusion)
        {
            var depthPyramid = graph.ImportBuffer(pyramid.Buffer, GraphResourceScope.GraphOnly);
            pyramid.Declare(graph, graph.Texture(PbrTargets.Depth), depthPyramid, RenderPassEvent.Opaque, PyramidOffset);
            graph.AddComputePass("GpuDriven.CullOcclusion", RenderPassEvent.Opaque, PyramidOffset + 1)
                .BindGroup(0, "PbrGpuCull", _cullGroup!,
                [
                    GraphBinding.Buffer(0, _uniforms, 0, (ulong)Unsafe.SizeOf<GpuCullUniformsGpu>()),
                    GraphBinding.Buffer(1, _scene.InstanceBuffer, 0, _scene.InstanceBytes),
                    GraphBinding.Buffer(2, _scene.Tables.Buffer, 0, _scene.Tables.Bytes),
                    GraphBinding.TrackedBuffer(3, draws, 0, _scene.DrawBytes),
                    GraphBinding.TrackedBuffer(4, arguments, 0, cullBytes, write: true),
                    GraphBinding.TrackedBuffer(5, visible, 0, visibleBytes, write: true),
                    GraphBinding.TrackedBuffer(6, lodStates, 0, _scene.LodStateBytes, write: true),
                    GraphBinding.TrackedBuffer(7, depthPyramid, 0, pyramid.Bytes),
                ])
                .Record(this, RecordOcclusion);
            if (counted)
                DeclareCompaction(graph, "GpuDriven.CountOcclusion", RenderPassEvent.Opaque, PyramidOffset + 2, arguments, argumentBytes,
                    drawArguments, drawCounts);
        }
        _scene.TryGetWorldBounds(out var worldMin, out var worldMax);
        frame.Blackboard.Publish(GpuDrivenFrameData.Key, new GpuDrivenFrameData(
            drawArguments, _arguments.Buffer, draws, _scene.DrawBuffer, _scene.DrawBytes, visible, _visible.Buffer, visibleBytes,
            _scene.InstanceBuffer, _scene.InstanceBytes, _scene.PreviousModelBuffer, _scene.PreviousModelBytes,
            lodStates, _scene.LodStateBytes, _scene.Tables, _scene.DrawOrder, groups, _scene.SlotCount, visibleCapacity, _scene.Frame,
            worldMin, worldMax, occlusion, _ctx.Renderer.SupportsMultiDrawIndirect)
        {
            SlotCapacity = _scene.SlotCapacity,
            CountCulled = CountCulled,
            ShadowGroups = _scene.ShadowOrder,
            ShadowRuns = _scene.ShadowRuns,
            MergedDraws = _ctx.Renderer.MergesIndirectDraws,
            MaxCallsPerPass = _ctx.Renderer.MaxIndirectCallsPerPass,
            Counted = counted
                ? new GpuDrawCounts(_countedArguments.Buffer, _drawCounts.Buffer, _groupSegments, _segmentStarts, _compactCounts.Segments)
                : default,
            Runs = _ctx.Frame.GpuRuns,
            RecordIndexBuffer = _scene.UsesRecords ? _recordIndices.Buffer : default,
            RecordIndexBytes = (ulong)(views * _scene.VisibleRecords.Length) * sizeof(uint),
        });
    }

    /// <summary>Builds the material table's bind group if it changed, and uploads each group's record over its slice of
    /// every view's visible list when the groups, the views or the buffer changed.</summary>
    /// <remarks>A record program's instance reads the element its place in the visible list names, the indirect record's
    /// first instance included, so every view's slice holds the same records.</remarks>
    private void PrepareRecords(int views)
    {
        _ctx.Materials.PrepareRecordGroup();
        var records = _scene.VisibleRecords;
        var before = _recordIndices.Buffer;
        _recordIndices.Ensure(_ctx.Renderer, "PbrGpuRecordIndices", (ulong)(views * records.Length) * sizeof(uint), BufferUsage.Vertex);
        if (_recordIndices.Buffer == before && _recordIndexRebuild == _scene.GroupRebuilds && _recordIndexViews == views) return;
        for (var view = 0; view < views; view++)
            _ctx.Renderer.UpdateBuffer(_recordIndices.Buffer, (ulong)(view * records.Length) * sizeof(uint), records);
        _recordIndexRebuild = _scene.GroupRebuilds;
        _recordIndexViews = views;
    }

    /// <summary>Splits the groups into segments and uploads them, and sizes the counted records and counts.</summary>
    /// <remarks>A segment is a run of consecutive groups with the same buffers, material (or all read from their records,
    /// <see cref="GpuDrawGroup.MaterialKey"/>), program and winding: all a pass chooses a pipeline or binds by, so every
    /// pass's draw runs are whole segments.</remarks>
    private void PrepareCounting(int views, int groups)
    {
        EnsureCompactPipeline();
        var order = _scene.DrawOrder.Span;
        if (_groupSegments.Length < groups) _groupSegments = new int[DrawBufferCapacity.Grow(_groupSegments.Length, groups)];
        if (_segmentStarts.Length < groups + 1) _segmentStarts = new int[DrawBufferCapacity.Grow(_segmentStarts.Length, groups + 1)];
        if (_segmentRanges.Length < groups * 2) _segmentRanges = new uint[DrawBufferCapacity.Grow(_segmentRanges.Length, groups * 2)];
        var segments = 0;
        for (var g = 0; g < groups; g++)
        {
            if (g == 0 || !SameSegment(order[g - 1], order[g]))
            {
                if (segments > 0) _segmentRanges[segments * 2 - 1] = (uint)(g - _segmentStarts[segments - 1]);
                _segmentStarts[segments] = g;
                _segmentRanges[segments * 2] = (uint)g;
                segments++;
            }
            _groupSegments[g] = segments - 1;
        }
        _segmentStarts[segments] = groups;
        _segmentRanges[segments * 2 - 1] = (uint)(groups - _segmentStarts[segments - 1]);

        _compactCounts = new GpuCompactUniformsGpu { Groups = (uint)groups, Views = (uint)views, Segments = (uint)segments };
        _ctx.Renderer.UpdateBuffer<GpuCompactUniformsGpu>(_compactUniforms, 0, MemoryMarshal.CreateReadOnlySpan(ref _compactCounts, 1));
        _segmentTable.Write<uint>(_ctx.Renderer, "PbrGpuSegments", _segmentRanges.AsSpan(0, segments * 2));
        _countedArguments.Ensure(_ctx.Renderer, "PbrGpuCountedArguments", (ulong)(views * groups) * OcclusionCullingFeature.IndirectStride,
            BufferUsage.Indirect);
        _drawCounts.Ensure(_ctx.Renderer, "PbrGpuDrawCounts", (ulong)(views * segments) * sizeof(uint), BufferUsage.Indirect);
    }

    private static bool SameSegment(in GpuDrawGroup a, in GpuDrawGroup b) =>
        a.VertexBuffer == b.VertexBuffer && a.IndexBuffer == b.IndexBuffer && a.MaterialKey == b.MaterialKey
        && a.ProgramId == b.ProgramId && a.Facing == b.Facing;

    private void DeclareCompaction(FrameGraph graph, string name, RenderPassEvent when, int offset, GraphBuffer arguments, ulong argumentBytes,
        GraphBuffer countedArguments, GraphBuffer drawCounts)
    {
        graph.AddComputePass(name, when, offset)
            .BindGroup(0, "PbrGpuCount", _compactGroup!,
            [
                GraphBinding.Buffer(0, _compactUniforms, 0, (ulong)Unsafe.SizeOf<GpuCompactUniformsGpu>()),
                GraphBinding.TrackedBuffer(1, arguments, 0, argumentBytes),
                GraphBinding.Buffer(2, _segmentTable.Buffer, 0, (ulong)_compactCounts.Segments * 8),
                GraphBinding.TrackedBuffer(3, countedArguments, 0, argumentBytes, write: true),
                GraphBinding.TrackedBuffer(4, drawCounts, 0, (ulong)(_compactCounts.Views * _compactCounts.Segments) * sizeof(uint), write: true),
            ])
            .Record(this, RecordCompaction);
    }

    private static void RecordCompaction(GpuDrivenFeature self, ref PassRecording pass, int _)
    {
        pass.Encoder.SetComputePipeline(self._compact);
        pass.SetBindGroup(0);
        pass.Encoder.Dispatch(new DispatchCommand((self._compactCounts.Views * self._compactCounts.Segments + 63) / 64, 1, 1));
    }

    /// <summary>Where, after the first phase's depth priming at <see cref="RenderPassEvent.Opaque"/> plus
    /// <see cref="GpuDrivenFrameData.FirstPhaseOffset"/>, the pyramid is built; the second phase's cull
    /// follows it, and the second phase's priming at <see cref="GpuDrivenFrameData.SecondPhaseOffset"/>.</summary>
    private const int PyramidOffset = GpuDrivenFrameData.FirstPhaseOffset + 1;

    private static void RecordOcclusion(GpuDrivenFeature self, ref PassRecording pass, int _)
    {
        pass.Encoder.SetComputePipeline(self._cullOcclusion);
        pass.SetBindGroup(0);
        pass.Encoder.Dispatch(new DispatchCommand((self._cull.Slots + 63) / 64, 1, 1));
    }

    /// <summary>The selection settings as LodSelection applies them: biases and hysteresis made finite, and the projection's Y scale.</summary>
    private static Vector4 LodParameters(PbrLod lod, float projectionScaleY) => new(LodSelection.Finite(lod.Bias),
        LodSelection.Finite(lod.ShadowBias), Math.Clamp(LodSelection.Finite(lod.Hysteresis), 0f, 0.9f), projectionScaleY);

    private static void RecordCull(GpuDrivenFeature self, ref PassRecording pass, int _)
    {
        ref var encoder = ref pass.Encoder;
        pass.SetBindGroup(0);
        var cull = self._cull;
        encoder.SetComputePipeline(self._reset);
        encoder.Dispatch(new DispatchCommand((cull.Groups * cull.Views + 63) / 64, 1, 1));
        encoder.SetComputePipeline(self._cullCamera);
        encoder.Dispatch(new DispatchCommand((cull.Slots + 63) / 64, 1, 1));
    }

    private bool CountsDraws => _ctx.Renderer.SupportsMultiDrawIndirectCount && _ctx.Renderer.SupportsMultiDrawIndirect;

    private void EnsureCompactPipeline()
    {
        if (_compact.IsValid) return;
        var program = _ctx.Shaders.Load(CompactProgram);
        ShaderStruct.VerifyUniform<GpuCompactUniformsGpu>(program, "compact");
        _compactGroup = ShaderPrograms.FindGroup(program, 0);
        _compact = _ctx.Renderer.CreateComputePipeline(program, "compactArguments");
        _compactUniforms = _ctx.Renderer.CreateBuffer(new BufferDesc("PbrGpuCountUniforms",
            (ulong)Unsafe.SizeOf<GpuCompactUniformsGpu>(), BufferUsage.Uniform | BufferUsage.CopyDst));
    }

    void IEngineProgramUser.WarmUp()
    {
        if (!_ctx.Renderer.SupportsIndirectFirstInstance) return;
        EnsurePipelines();
        if (CountsDraws) EnsureCompactPipeline();
    }

    private void EnsurePipelines()
    {
        if (_reset.IsValid) return;
        var program = _ctx.Shaders.Load(CullProgram);
        ValidateLayout(program);
        _cullGroup = ShaderPrograms.FindGroup(program, 0);
        _uniforms = _ctx.Renderer.CreateBuffer(new BufferDesc("PbrGpuCullUniforms",
            (ulong)Unsafe.SizeOf<GpuCullUniformsGpu>(), BufferUsage.Uniform | BufferUsage.CopyDst));
        CreateCullPipelines(program);
        _pyramid = new GpuDepthPyramid(_ctx.Renderer, _ctx.Shaders);
    }

    private const string CompactProgram = "Shaders.gpuCompact";
    private const string CullProgram = "Shaders.gpuCull";

    private void CreateCullPipelines(ShaderProgramDesc program)
    {
        var renderer = _ctx.Renderer;
        EnginePrograms.Swap(renderer, ref _reset, renderer.CreateComputePipeline(program, "resetArguments"));
        EnginePrograms.Swap(renderer, ref _cullCamera, renderer.CreateComputePipeline(program, "cullCamera"));
        EnginePrograms.Swap(renderer, ref _cullOcclusion, renderer.CreateComputePipeline(program, "cullOcclusion"));
    }

    /// <summary>Rebuilds the pipelines built so far from a replaced program; those not built yet load it when first needed.</summary>
    void IEngineProgramUser.ProgramReplaced(string name, ShaderProgramDesc program)
    {
        var renderer = _ctx.Renderer;
        if (name == CompactProgram && _compact.IsValid)
            EnginePrograms.Swap(renderer, ref _compact, renderer.CreateComputePipeline(program, "compactArguments"));
        else if (name == CullProgram && _reset.IsValid)
            CreateCullPipelines(program);
        _pyramid?.ProgramReplaced(name, program);
    }

    private static void ValidateLayout(ShaderProgramDesc program)
    {
        ShaderStruct.VerifyUniform<GpuCullUniformsGpu>(program, "cull");
        ValidateInstances(program);
    }

    /// <summary>Checks the instance store's records against a cull program.</summary>
    /// <remarks>The packed tables have no reflected layout; <c>GpuTablesTests</c> decodes them on the GPU.</remarks>
    internal static void ValidateInstances(ShaderProgramDesc program)
    {
        ShaderStruct.VerifyStorage<GpuInstanceGpu>(program, "instances");
        UniformLayoutValidator.ValidateInstanceDraws(program, "instanceDraws");
    }

    private void EnsureOutputs(int records, int visibleSlots)
    {
        _arguments.Ensure(_ctx.Renderer, "PbrGpuArguments", (ulong)records * OcclusionCullingFeature.IndirectStride + CulledCountBytes,
            BufferUsage.Indirect);
        _visible.Ensure(_ctx.Renderer, "PbrGpuVisible", (ulong)visibleSlots * sizeof(uint));
    }

    public void Dispose()
    {
        _scene.Dispose();
        _arguments.Dispose(_ctx.Renderer);
        _visible.Dispose(_ctx.Renderer);
        _recordIndices.Dispose(_ctx.Renderer);
        _countedArguments.Dispose(_ctx.Renderer);
        _drawCounts.Dispose(_ctx.Renderer);
        _segmentTable.Dispose(_ctx.Renderer);
        if (_compact.IsValid) _ctx.Renderer.DestroyComputePipeline(_compact);
        if (_compactUniforms.IsValid) _ctx.Renderer.DestroyBuffer(_compactUniforms);
        if (_reset.IsValid) _ctx.Renderer.DestroyComputePipeline(_reset);
        if (_cullCamera.IsValid) _ctx.Renderer.DestroyComputePipeline(_cullCamera);
        if (_cullOcclusion.IsValid) _ctx.Renderer.DestroyComputePipeline(_cullOcclusion);
        _pyramid?.Dispose();
        if (_uniforms.IsValid) _ctx.Renderer.DestroyBuffer(_uniforms);
    }
}
