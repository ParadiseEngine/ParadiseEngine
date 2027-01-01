using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>The GPU-driven instances as shadow casters, for <see cref="ShadowFeature"/>: culls the
/// instance store against every admitted shadow view on the GPU and draws each view's groups in the
/// atlas pass.</summary>
/// <remarks><c>Shadow.CullGpu</c> is the GPU twin of the CPU caster test: one thread per slot and view
/// lists the slots inside the view, at their shadow level, in that view's records and visible list.
/// The atlas pass binds the store, the visible lists and every view's projection in group 0, the
/// projection selected per view by dynamic offset.</remarks>
internal sealed class GpuShadowCasters : IDisposable
{
    private readonly PbrContext _ctx;
    private GpuDrivenFrameData _gpu;
    private ShaderProgramDesc? _program;
    private PipelineHandle _pipeline;
    private BufferHandle _views;
    private int _viewCapacity;
    private byte[] _viewStaging = [];
    private ShadowCullViewGpu[] _cullViews = [];
    private BindGroupLayoutDesc? _cullGroup;
    private ComputePipelineHandle _reset;
    private ComputePipelineHandle _cull;
    // The program that also culls by size or counts, built when a frame first asks for either.
    private ComputePipelineHandle _cullBySize;
    private bool _bySize;
    private BufferHandle _cullUniforms;
    private ShadowCullUniformsGpu _counts;
    private GrowableBuffer _viewProjections;
    private GrowableBuffer _arguments;
    private GrowableBuffer _visible;
    // A bit for each slot in a row for each view: the slots the view left out for their size (ShadowSizeMemory).
    private GrowableBuffer _small;
    private int _smallWordsPerRow;
    // By row, whether a submitted frame's cull wrote it.
    private bool[] _smallWritten = [];
    private readonly List<int> _smallRows = [];

    public GpuShadowCasters(PbrContext ctx) => _ctx = ctx;

    /// <summary>The most the visible lists may take: WebGPU's default <c>maxStorageBufferBindingSize</c>.</summary>
    internal const long MaxVisibleBytes = 128L << 20;

    /// <summary>The most indirect records, one per view and group, <c>resetArguments</c> fills in one dispatch: a thread
    /// each, 64 a workgroup, and WebGPU's default <c>maxComputeWorkgroupsPerDimension</c> of workgroups.</summary>
    internal const long MaxRecords = 65535L * 64;

    /// <summary>The most draws the atlas pass records, a multi-draw counting once.</summary>
    /// <remarks>Each costs the CPU half a microsecond or so on Dawn, whether or not it draws anything, and memory:
    /// millions of them ended in an <see cref="OutOfMemoryException"/> (#632).</remarks>
    internal const long MaxDraws = 1L << 19;

    public static int MaxViews(in GpuDrivenFrameData gpu) => MaxViews(gpu, out _);

    /// <summary>The most views the casters serve: their visible lists, each with room for every instance at every level,
    /// fit one storage binding, their records one dispatch, and their draws one pass. A frame that asks for more leaves
    /// its least important lights without a shadow.</summary>
    /// <param name="holds">What allows no more, as the log names it.</param>
    public static int MaxViews(in GpuDrivenFrameData gpu, out string holds)
    {
        holds = ListsAndRecords;
        if (!gpu.Active) return int.MaxValue;
        var groups = Math.Max(1L, gpu.GroupCount);
        var runs = Math.Max(1L, gpu.ShadowRuns);
        var stored = Math.Min(MaxVisibleBytes / (sizeof(uint) * Math.Max(1L, gpu.VisibleCapacity)), MaxRecords / groups);
        var draws = MaxDraws / (gpu.MultiDraw ? runs : groups);
        if (gpu.MaxCallsPerPass > 0) draws = Math.Min(draws, gpu.MaxCallsPerPass / (gpu.MultiDraw || gpu.MergedDraws ? runs : groups));
        if (draws < stored) holds = Draws;
        return (int)Math.Clamp(Math.Min(stored, draws), 1, int.MaxValue);
    }

    private const string ListsAndRecords = "what the GPU-driven casters' lists and records hold";
    private const string Draws = "the indirect draws one pass of GPU-driven casters may hold";

    /// <summary>The indirect records, one per view and group.</summary>
    public BufferHandle ArgumentBuffer => _arguments.Buffer;

    /// <summary>The slots each view left out for their size, <see cref="SmallWordsPerRow"/> words a row of <see cref="ShadowSizeMemory"/>.</summary>
    internal BufferHandle SmallBuffer => _small.Buffer;
    internal int SmallWordsPerRow => _smallWordsPerRow;

    /// <summary>The visible lists, one per view.</summary>
    public BufferHandle VisibleBuffer => _visible.Buffer;

    /// <summary>Declares this frame's cull over <paramref name="views"/> and binds group 0 of the caster
    /// program on <paramref name="atlas"/>; nothing when <paramref name="gpu"/> is inactive.</summary>
    public void Declare(FrameGraph graph, FrameGraph.PassBuilder atlas, in GpuDrivenFrameData gpu, List<ShadowView> views,
        bool casterCulling, SizeCulling size, ShadowSizeMemory memory)
    {
        _gpu = gpu;
        _smallRows.Clear();
        if (!gpu.Active || !size.Active) Array.Clear(_smallWritten);
        if (!gpu.Active) return;
        var (arguments, visible) = DeclareCull(graph, views, casterCulling, size, memory);
        if (_program is null)
        {
            _program = ShaderPrograms.WithDynamicBinding(_ctx.Shaders.Load(CasterProgram), 0, 2);
            ShaderStruct.VerifyUniform<ShadowCasterViewGpu>(_program, "shadowView");
            _pipeline = CreateCasterPipeline(_program);
        }
        var stride = (int)_ctx.DrawStride;
        if (_viewCapacity < views.Count)
        {
            if (_views.IsValid) _ctx.Renderer.DestroyBuffer(_views);
            _viewCapacity = DrawBufferCapacity.Grow(_viewCapacity, views.Count);
            _views = _ctx.Renderer.CreateBuffer(new BufferDesc("PbrGpuShadowViews", (ulong)(_viewCapacity * stride),
                BufferUsage.Uniform | BufferUsage.CopyDst));
            _viewStaging = new byte[_viewCapacity * stride];
        }
        for (var view = 0; view < views.Count; view++)
            MemoryMarshal.Write(_viewStaging.AsSpan(view * stride), views[view].Vp);
        _ctx.Renderer.UpdateBuffer<byte>(_views, 0, _viewStaging.AsSpan(0, views.Count * stride));
        atlas.Reads(arguments)
            .BindGroup(0, "PbrGpuShadow", ShaderPrograms.FindGroup(_program, 0),
            [
                GraphBinding.TrackedBuffer(0, gpu.Draws, 0, gpu.DrawBytes),
                GraphBinding.TrackedBuffer(1, visible, 0, _visible.Bytes),
                GraphBinding.Buffer(2, _views, 0, (ulong)Unsafe.SizeOf<Matrix4x4>()),
            ]);
    }

    private const string CasterProgram = "Shaders.shadowGpu";
    private const string CullProgram = "Shaders.gpuShadowCull";
    private const string CullEntryPoint = "cullShadowViews";
    private const string CullBySizeEntryPoint = "cullShadowViewsBySize";

    private PipelineHandle CreateCasterPipeline(ShaderProgramDesc program) => _ctx.Renderer.CreateDepthOnlyPipeline(program,
        TextureFormat.Depth32Float, ShaderPrograms.PositionOnlyLayout(_ctx.Programs.MeshStride));

    private void CreateCullPipelines(ShaderProgramDesc program)
    {
        var renderer = _ctx.Renderer;
        EnginePrograms.Swap(renderer, ref _reset, renderer.CreateComputePipeline(program, "resetArguments"));
        EnginePrograms.Swap(renderer, ref _cull, renderer.CreateComputePipeline(program, CullEntryPoint));
        if (_cullBySize.IsValid) EnginePrograms.Swap(renderer, ref _cullBySize, renderer.CreateComputePipeline(program, CullBySizeEntryPoint));
    }

    /// <summary>Rebuilds the pipelines built so far from a replaced program; those not built yet load it when first needed.</summary>
    public void ProgramReplaced(string name, ShaderProgramDesc program)
    {
        var renderer = _ctx.Renderer;
        if (name == CasterProgram && _program is not null)
        {
            var laidOut = ShaderPrograms.WithDynamicBinding(program, 0, 2);
            EnginePrograms.Swap(renderer, ref _pipeline, CreateCasterPipeline(laidOut));
            _program = laidOut;
        }
        else if (name == CullProgram && _reset.IsValid)
        {
            CreateCullPipelines(program);
        }
    }

    /// <summary>Draws <paramref name="view"/>'s groups into the viewport already set for it.</summary>
    /// <returns>The calls issued.</returns>
    public int Record(ref PassRecording pass, int view)
    {
        if (!_gpu.Active) return 0;
        ref var encoder = ref pass.Encoder;
        encoder.SetBindGroup(0, pass.BindGroup(0), dynamicOffset: (uint)view * _ctx.DrawStride);
        return _gpu.DrawShadowGroups(ref encoder, _arguments.Buffer, view, new CasterPipeline(_pipeline));
    }

    private readonly struct CasterPipeline(PipelineHandle pipeline) : IGpuGroupPipelines
    {
        public static PbrGeometryPass Pass => PbrGeometryPass.Shadows;

        public PipelineHandle Pipeline(in GpuDrawGroup group) => pipeline;
    }

    /// <summary>Where <see cref="ArgumentBuffer"/> holds what the last cull left out, <see cref="GpuDrivenFeature.CulledCountBytes"/>
    /// of it; zero where no cull ran.</summary>
    internal ulong CulledCountOffset => _gpu.Active ? (ulong)_counts.Views * _counts.Groups * OcclusionCullingFeature.IndirectStride : 0;

    /// <summary>Starts over the rows of views that no cull runs for this frame: a slot may be given to another instance
    /// meanwhile, whose bit would be the last one's.</summary>
    public void Forget(ReadOnlySpan<int> rows)
    {
        foreach (var row in rows)
            if (row < _smallWritten.Length) _smallWritten[row] = false;
    }

    /// <summary>The rows the last cull wrote hold what it decided once it ran.</summary>
    public void EndFrame(bool submitted)
    {
        if (submitted)
            foreach (var row in _smallRows) _smallWritten[row] = true;
        _smallRows.Clear();
    }

    /// <summary>Sizes the bits for the rows and slots, whose contents a new buffer or layout loses.</summary>
    private void PrepareSmall(SizeCulling size, ShadowSizeMemory memory)
    {
        var words = size.Active ? (_gpu.SlotCapacity + 31) / 32 : 0;
        var rows = size.Active ? memory.RowCount : 0;
        var before = _small.Buffer;
        _small.Ensure(_ctx.Renderer, "PbrGpuShadowSmall", (ulong)rows * (ulong)words * sizeof(uint));
        if (_smallWritten.Length < rows) Array.Resize(ref _smallWritten, DrawBufferCapacity.Grow(_smallWritten.Length, rows));
        if (before != _small.Buffer || words != _smallWordsPerRow) Array.Clear(_smallWritten);
        _smallWordsPerRow = words;
    }

    private (GraphBuffer Arguments, GraphBuffer Visible) DeclareCull(FrameGraph graph, List<ShadowView> views, bool casterCulling,
        SizeCulling size, ShadowSizeMemory memory)
    {
        if (!_reset.IsValid)
        {
            var program = _ctx.Shaders.Load(CullProgram);
            ShaderStruct.VerifyUniform<ShadowCullUniformsGpu>(program, "cull");
            ShaderStruct.VerifyStorage<ShadowCullViewGpu>(program, "cullViews");
            GpuDrivenFeature.ValidateInstances(program);
            _cullGroup = ShaderPrograms.FindGroup(program, 0);
            CreateCullPipelines(program);
            _cullUniforms = _ctx.Renderer.CreateBuffer(new BufferDesc("PbrGpuShadowCullUniforms",
                (ulong)Unsafe.SizeOf<ShadowCullUniformsGpu>(), BufferUsage.Uniform | BufferUsage.CopyDst));
        }
        var count = views.Count;
        var renderer = _ctx.Renderer;
        _bySize = size.Active || _gpu.CountCulled;
        if (_bySize && !_cullBySize.IsValid)
            _cullBySize = renderer.CreateComputePipeline(_ctx.Shaders.Load(CullProgram), CullBySizeEntryPoint);
        PrepareSmall(size, memory);
        _counts = new ShadowCullUniformsGpu
        {
            Slots = (uint)_gpu.SlotCount,
            Groups = (uint)_gpu.GroupCount,
            Views = (uint)count,
            VisibleCapacity = (uint)_gpu.VisibleCapacity,
            Tables = _gpu.Tables.Offsets,
            FrustumCulling = casterCulling ? 1u : 0u,
            MinTexels = size.Minimum,
            Hysteresis = size.Hysteresis,
            Frame = _gpu.Frame,
            SmallWords = (uint)_smallWordsPerRow,
            CountCulled = _gpu.CountCulled ? 1u : 0u,
        };
        renderer.UpdateBuffer<ShadowCullUniformsGpu>(_cullUniforms, 0, MemoryMarshal.CreateReadOnlySpan(ref _counts, 1));
        if (_cullViews.Length < count) _cullViews = new ShadowCullViewGpu[DrawBufferCapacity.Grow(_cullViews.Length, count)];
        for (var view = 0; view < count; view++)
        {
            ref var cullView = ref _cullViews[view];
            cullView = new ShadowCullViewGpu { ViewProj = views[view].Vp, Local = views[view].Perspective ? 1u : 0u };
            if (!size.Active) continue;
            var row = memory.RowOf(view);
            if (memory.IsNew(view)) _smallWritten[row] = false;
            cullView.TexelScale = ShadowFeature.TexelScale(views[view]);
            cullView.SmallRow = (uint)row;
            cullView.Remembers = _smallWritten[row] ? 1u : 0u;
            _smallRows.Add(row);
        }
        _viewProjections.Write<ShadowCullViewGpu>(renderer, "PbrGpuShadowCullViews", _cullViews.AsSpan(0, count));
        var argumentBytes = (ulong)count * (ulong)_gpu.GroupCount * OcclusionCullingFeature.IndirectStride;
        var visibleBytes = (ulong)count * (ulong)_gpu.VisibleCapacity * sizeof(uint);
        var cullBytes = argumentBytes + GpuDrivenFeature.CulledCountBytes;
        _arguments.Ensure(renderer, "PbrGpuShadowArguments", cullBytes, BufferUsage.Indirect,
            most: (ulong)MaxRecords * OcclusionCullingFeature.IndirectStride);
        _visible.Ensure(renderer, "PbrGpuShadowVisible", visibleBytes, most: (ulong)MaxVisibleBytes);
        var arguments = graph.ImportBuffer(_arguments.Buffer, GraphResourceScope.GraphOnly);
        var visible = graph.ImportBuffer(_visible.Buffer, GraphResourceScope.GraphOnly);
        var tables = _gpu.Tables;
        graph.AddComputePass("Shadow.CullGpu", RenderPassEvent.BeforeShadows, 10)
            .BindGroup(0, "PbrGpuShadowCull", _cullGroup!,
            [
                GraphBinding.Buffer(0, _cullUniforms, 0, (ulong)Unsafe.SizeOf<ShadowCullUniformsGpu>()),
                GraphBinding.Buffer(1, _gpu.InstanceBuffer, 0, _gpu.InstanceBytes),
                GraphBinding.Buffer(2, tables.Buffer, 0, tables.Bytes),
                GraphBinding.TrackedBuffer(3, _gpu.Draws, 0, _gpu.DrawBytes),
                GraphBinding.Buffer(4, _viewProjections.Buffer, 0, _viewProjections.Bytes),
                GraphBinding.TrackedBuffer(5, arguments, 0, cullBytes, write: true),
                GraphBinding.TrackedBuffer(6, visible, 0, visibleBytes, write: true),
                GraphBinding.TrackedBuffer(7, _gpu.LodStates, 0, _gpu.LodStateBytes),
                GraphBinding.TrackedBuffer(8, graph.ImportBuffer(_small.Buffer, GraphResourceScope.GraphOnly), 0, _small.Bytes, write: true),
            ])
            .Record(this, RecordCull);
        return (arguments, visible);
    }

    private static void RecordCull(GpuShadowCasters self, ref PassRecording pass, int _)
    {
        ref var encoder = ref pass.Encoder;
        pass.SetBindGroup(0);
        var counts = self._counts;
        encoder.SetComputePipeline(self._reset);
        encoder.Dispatch(new DispatchCommand((counts.Groups * counts.Views + 63) / 64, 1, 1));
        encoder.SetComputePipeline(self._bySize ? self._cullBySize : self._cull);
        encoder.Dispatch(new DispatchCommand((counts.Slots + 63) / 64, counts.Views, 1));
    }

    public void Dispose()
    {
        var renderer = _ctx.Renderer;
        if (_pipeline.IsValid) renderer.DestroyPipeline(_pipeline);
        if (_views.IsValid) renderer.DestroyBuffer(_views);
        if (_reset.IsValid) renderer.DestroyComputePipeline(_reset);
        if (_cull.IsValid) renderer.DestroyComputePipeline(_cull);
        if (_cullBySize.IsValid) renderer.DestroyComputePipeline(_cullBySize);
        if (_cullUniforms.IsValid) renderer.DestroyBuffer(_cullUniforms);
        _viewProjections.Dispose(renderer);
        _arguments.Dispose(renderer);
        _visible.Dispose(renderer);
        _small.Dispose(renderer);
    }
}
