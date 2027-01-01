using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Features;
using Microsoft.Extensions.Logging;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Bins point and spot lights into Forward+ froxels before opaque rendering, and with them the frame's decals
/// and fog volumes (#621).</summary>
/// <remarks>One compute thread handles each 32x32-pixel tile and logarithmic depth slice and writes that froxel's
/// light set: its slots below <see cref="MaskedSlots"/> as mask bits, the rest as a list. Conservative inclusion prevents missing lights; disabling culling shades all lights with the
/// same output. The decals and fog volumes that <see cref="PbrContext.Decals"/> and <see cref="PbrContext.FogVolumes"/>
/// hold are binned by the same threads into tables of their own in the same buffer; without culling their readers
/// walk every one, with the same output.</remarks>
public sealed partial class LightCullingFeature : IRenderFeature, IEngineProgramUser
{
    /// <summary>The most the list buffer may take: WebGPU's default <c>maxStorageBufferBindingSize</c>, the limit the
    /// renderer's devices run at. A frame whose lists could take more (256 lights past the masks that each reach
    /// every froxel of a 4K frame) is not binned: every live slot shades it, as one whose projection binning does not support.</summary>
    internal const long MaxListBytes = 128L << 20;

    private const int SliceDepthCount = ClusterBinning.ZSlices + 1;
    private const int InitialLightCapacity = 64;
    private const int InitialBoxCapacity = 64;
    private const uint CullWorkgroup = 64;
    private const string Program = "Shaders.lightCull";

    private readonly PbrContext _ctx;
    private ComputePipelineHandle _pipeline;
    private readonly BindGroupLayoutDesc _group0;
    private readonly BufferHandle _uniformBuffer;
    private BufferHandle _lightBuffer;
    private readonly BufferHandle _sliceDepthBuffer;
    private readonly BufferHandle _cursorBuffer;
    private BufferHandle _boxBuffer;
    // The frame's decals, then its fog volumes, each in slot order.
    private CullBoxGpu[] _boxes = new CullBoxGpu[InitialBoxCapacity];
    private CullBoxSetGpu _decals;
    private CullBoxSetGpu _fogVolumes;
    private FroxelTables _tables;
    // Each holds the frame's lights, or some of them: they grow together (EnsureLightCapacity).
    private CullLightGpu[] _lights = new CullLightGpu[InitialLightCapacity];
    private ushort[] _unbounded = new ushort[InitialLightCapacity];
    private readonly uint[] _frameRecord = new uint[FroxelLightLayout.RecordWords];
    private uint[] _frameSlots = new uint[FroxelLightLayout.SlotWords(InitialLightCapacity)];
    private ushort[] _unboundedListed = new ushort[InitialLightCapacity];
    private readonly float[] _sliceDepths = new float[SliceDepthCount];

    private BufferHandle _listBuffer;
    private int _listWords;
    private int _tilesX;
    private int _tilesY;
    private int _lightCount;
    private int _firstListed;
    private int _unboundedCount;
    private int _unboundedListedCount;
    private int _firstFroxelSlotWord;
    private bool _enabled = true;
    private bool _validProjection = true;
    private bool _listsFit = true;
    private bool _boxSetsFit = true;
    private ViewDepthMapping _mapping;
    // Defaults matter: they are what the frame uniforms carry until the first Setup extracts the
    // real pair from a projection, and a zero near would divide by zero in the slice depths.
    private float _near = 0.05f;
    private float _far = 100f;

    internal LightCullingFeature(PbrContext ctx)
    {
        _ctx = ctx;
        var program = ctx.Shaders.Load(Program);
        ShaderStruct.VerifyUniform<LightCullUniformsGpu>(program, "cull");
        ShaderStruct.VerifyStorage<CullLightGpu>(program, "cullLights");
        ShaderStruct.VerifyStorage<CullBoxGpu>(program, "cullBoxes");
        _group0 = ShaderPrograms.FindGroup(program, 0);
        _uniformBuffer = ctx.Renderer.CreateBuffer(new BufferDesc(
            "PbrLightCullUniforms", (ulong)Unsafe.SizeOf<LightCullUniformsGpu>(),
            BufferUsage.Uniform | BufferUsage.CopyDst));
        _lightBuffer = CreateLightBuffer();
        _boxBuffer = CreateBoxBuffer();
        _sliceDepthBuffer = ctx.Renderer.CreateBuffer(new BufferDesc(
            "PbrLightCullSliceDepths", SliceDepthCount * sizeof(float),
            BufferUsage.Storage | BufferUsage.CopyDst));
        // CopySrc so a test can read how many words the lists took.
        _cursorBuffer = ctx.Renderer.CreateBuffer(new BufferDesc(
            "PbrLightCullCursor", sizeof(uint), BufferUsage.Storage | BufferUsage.CopyDst | BufferUsage.CopySrc));
        UpdateGrid();
        // Room for the records and a light in every froxel to start with; Setup grows it to what a frame needs.
        EnsureListCapacity(FroxelLightLayout.RecordsWords(FroxelCount) + _frameSlots.Length + FroxelCount);
    }

    public FeatureDefinition Definition => PbrFeatures.LightCulling;
    public FrameRequirements Requires => FrameRequirements.None;

    /// <summary>Whether the lists in <see cref="ListBuffer"/> describe this frame.</summary>
    internal bool Active => _enabled && _validProjection && _listsFit;

    /// <summary><see cref="MaxListBytes"/>, unless a test lowers it.</summary>
    internal long ListBytesLimit { get; set; } = MaxListBytes;

    /// <summary>The slots below which a froxel's set is mask bits, above which a list:
    /// <see cref="FroxelLightLayout.MaskedSlots"/>, unless a test lowers it to make lists of fewer lights.</summary>
    internal int MaskedSlots
    {
        get => _maskedSlots;
        set => _maskedSlots = Math.Clamp(value, 0, FroxelLightLayout.MaskedSlots);
    }

    private int _maskedSlots = FroxelLightLayout.MaskedSlots;

    /// <summary>The froxel light lists, retained for GPU readback diagnostics.</summary>
    internal BufferHandle ListBuffer => _listBuffer;

    internal ulong ListBufferBytes => (ulong)_listWords * sizeof(uint);

    /// <summary>The words the list buffer holds; it grows, never shrinks.</summary>
    internal int ListWords => _listWords;

    /// <summary>The word holding the next free slot word after binning: where the froxels' lists began until binning
    /// ran, and how far they reach after it.</summary>
    internal BufferHandle CursorBuffer => _cursorBuffer;

    /// <summary>The first word the froxels' lists may take: past the records and the frame's own lists.</summary>
    internal int FirstFroxelSlotWord => _firstFroxelSlotWord;

    internal int TilesX => _tilesX;
    internal int TilesY => _tilesY;
    internal static int ZSlices => ClusterBinning.ZSlices;

    private int FroxelCount => _tilesX * _tilesY * ClusterBinning.ZSlices;

    /// <summary>The camera near and far the slices span, extracted from the frame's projection.
    /// The fragment shader slices with the same pair, so they ride the frame uniforms.</summary>
    internal float Near => _near;

    internal float Far => _far;

    public void Resize(uint width, uint height) => UpdateGrid();

    /// <summary>Keeps retained diagnostics in sync when the feature stops publishing its grid.</summary>
    public void OnEnabledChanged(bool enabled) => _enabled = enabled;

    private void UpdateGrid()
    {
        _tilesX = ClusterBinning.TilesFor(_ctx.RenderSize.Width);
        _tilesY = ClusterBinning.TilesFor(_ctx.RenderSize.Height);
    }

    /// <summary>Lights the tables hold; they grow, never shrink.</summary>
    internal int LightCapacity => _lights.Length;

    private BufferHandle CreateLightBuffer() => _ctx.Renderer.CreateBuffer(new BufferDesc(
        "PbrLightCullLights", (ulong)(_lights.Length * Unsafe.SizeOf<CullLightGpu>()),
        BufferUsage.Storage | BufferUsage.CopyDst));

    /// <summary>Doubles the light tables and buffer until they hold <paramref name="lights"/>, before the frame fills
    /// them and any pass of it binds the buffer.</summary>
    private void EnsureLightCapacity(int lights)
    {
        if (lights <= _lights.Length) return;
        var capacity = _lights.Length;
        while (capacity < lights) capacity *= 2;
        _lights = new CullLightGpu[capacity];
        _unbounded = new ushort[capacity];
        _unboundedListed = new ushort[capacity];
        _frameSlots = new uint[FroxelLightLayout.SlotWords(capacity)];
        _ctx.Renderer.DestroyBuffer(_lightBuffer);
        _lightBuffer = CreateLightBuffer();
    }

    private BufferHandle CreateBoxBuffer() => _ctx.Renderer.CreateBuffer(new BufferDesc(
        "PbrLightCullBoxes", BoxBufferBytes, BufferUsage.Storage | BufferUsage.CopyDst));

    private ulong BoxBufferBytes => (ulong)(_boxes.Length * Unsafe.SizeOf<CullBoxGpu>());

    /// <summary>Doubles the box table and buffer until they hold <paramref name="boxes"/>, as the lights' are grown.</summary>
    private void EnsureBoxCapacity(int boxes)
    {
        if (boxes <= _boxes.Length) return;
        var capacity = _boxes.Length;
        while (capacity < boxes) capacity *= 2;
        _boxes = new CullBoxGpu[capacity];
        _ctx.Renderer.DestroyBuffer(_boxBuffer);
        _boxBuffer = CreateBoxBuffer();
    }

    /// <summary>Grows the list buffer to at least <paramref name="words"/>, doubling up to the binding limit, before any
    /// pass of the frame binds it; work already submitted keeps the old one alive.</summary>
    private void EnsureListCapacity(long words)
    {
        if (words <= _listWords && _listBuffer.IsValid) return;
        var capacity = Math.Max((long)_listWords, 1024);
        while (capacity < words) capacity *= 2;
        capacity = Math.Max(Math.Min(capacity, ListBytesLimit / sizeof(uint)), words);
        if (_listBuffer.IsValid) _ctx.Renderer.DestroyBuffer(_listBuffer);
        _listWords = (int)capacity;
        // CopySrc so a test can read the lists back and compare them with ClusterBinning: the
        // agreement that keeps the shader and its CPU twin one algorithm.
        _listBuffer = _ctx.Renderer.CreateBuffer(new BufferDesc(
            "PbrFroxelLights", ListBufferBytes, BufferUsage.Storage | BufferUsage.CopyDst | BufferUsage.CopySrc));
    }

    public void Setup(in FrameContext frame)
    {
        UpdateGrid();
        _validProjection = ViewDepthMapping.TryCreate(_ctx.Projection, out _mapping, out var near, out var far);
        if (!_validProjection) return;
        _near = near;
        _far = far;
        UploadLights();
        UploadBoxes();

        ClusterBinning.FillSliceDepths(_near, _far, _sliceDepths);
        _ctx.Renderer.UpdateBuffer<float>(_sliceDepthBuffer, 0, _sliceDepths);

        var froxels = FroxelCount;
        var fogColumns = _ctx.FogVolumes.Columns;
        var grid = Grid;
        var slotBound = ClusterBinning.SlotBound(grid, _sliceDepths, _lights.AsSpan(_firstListed, _lightCount - _firstListed));
        var lightWords = FroxelLightLayout.SlotWords(_unboundedListedCount) + FroxelLightLayout.SlotWordsBound(slotBound, froxels);
        var words = LayOutTables(grid, fogColumns, lightWords);
        // The decals' and fog volumes' sets are the first to go: without them their readers test every one, which
        // draws the same, and the lights keep their grid.
        var boxesFit = words * sizeof(uint) <= ListBytesLimit || _tables.RecordsWords == FroxelLightLayout.RecordsWords(froxels);
        if (!boxesFit)
        {
            if (_boxSetsFit)
                LogBoxSetsTooLarge(_ctx.Log, _ctx.RenderSize.Width, _ctx.RenderSize.Height, (int)(_decals.End - _decals.First),
                    (int)(_fogVolumes.End - _fogVolumes.First), words * sizeof(uint), ListBytesLimit);
            _decals = default;
            _fogVolumes = default;
            words = LayOutTables(grid, fogColumns, lightWords);
        }
        _boxSetsFit = boxesFit;
        var fit = words * sizeof(uint) <= ListBytesLimit;
        if (!fit && _listsFit)
            LogListsTooLarge(_ctx.Log, _ctx.RenderSize.Width, _ctx.RenderSize.Height, _lightCount, words * sizeof(uint), ListBytesLimit);
        _listsFit = fit;
        if (!fit) return;
        EnsureListCapacity(words);
        UploadFrameList();

        var uniforms = new LightCullUniformsGpu
        {
            Origin = new Vector4(_mapping.OriginScale.X, _mapping.OriginScale.Y, _mapping.OriginOffset.X, _mapping.OriginOffset.Y),
            Depth = new Vector4(_mapping.DepthScale.X, _mapping.DepthScale.Y, _mapping.DepthOffset.X, _mapping.DepthOffset.Y),
            Params = new Vector4(_near, _far, ClusterBinning.TileSize, _lightCount),
            Screen = new Vector4(_ctx.RenderSize.Width, _ctx.RenderSize.Height, _tilesX, _tilesY),
            Grid = new Vector4(ClusterBinning.ZSlices, froxels, 0f, 0f),
            ListWords = (uint)_listWords,
            FirstListed = (uint)_firstListed,
            Unbounded = new UInt4(_frameRecord[0], _frameRecord[1], _frameRecord[2], _frameRecord[3]),
            Decals = _decals,
            FogVolumes = _fogVolumes,
            FogColumns = fogColumns ? 1u : 0u,
            Lists = ReservesLists ? 1u : 0u,
        };
        _ctx.Renderer.UpdateBuffer<LightCullUniformsGpu>(_uniformBuffer, 0, MemoryMarshal.CreateReadOnlySpan(ref uniforms, 1));

        var lists = frame.Graph.ImportBuffer(_listBuffer, GraphResourceScope.GraphOnly);
        frame.Blackboard.Publish(LightGridFrameData.Key, new LightGridFrameData(
            lists, ListBufferBytes, _tilesX, _tilesY, ClusterBinning.ZSlices, _near, _far, HasLists,
            new FroxelSetTable(_tables.DecalRecord, HasListed(_decals)),
            new FroxelSetTable(_tables.FogVolumeRecord, HasListed(_fogVolumes))));
        // Binning reads only uploaded data, so where the backend has an async compute queue it starts before the
        // shadow maps and overlaps them and the prepass; the opaque pass that reads the lists waits for it.
        var asyncBinning = _ctx.Renderer.SupportsAsyncCompute;
        var bin = frame.Graph.AddComputePass("LightCull.Bin", asyncBinning ? RenderPassEvent.BeforeShadows : RenderPassEvent.BeforeOpaque);
        if (asyncBinning) bin = bin.AsyncCompute();
        bin.BindGroup(0, "PbrLightCullGroup", _group0,
            [
                GraphBinding.Buffer(0, _uniformBuffer, 0, (ulong)Unsafe.SizeOf<LightCullUniformsGpu>()),
                GraphBinding.Buffer(1, _lightBuffer, 0, (ulong)(_lights.Length * Unsafe.SizeOf<CullLightGpu>())),
                GraphBinding.TrackedBuffer(2, lists, 0, ListBufferBytes, write: true),
                GraphBinding.Buffer(3, _sliceDepthBuffer, 0, SliceDepthCount * sizeof(float)),
                GraphBinding.Buffer(4, _cursorBuffer, 0, sizeof(uint)),
                GraphBinding.Buffer(5, _boxBuffer, 0, BoxBufferBytes),
            ])
            .Record(this, Record, froxels);
    }

    /// <summary>Packs the frame's lights into view space, in slot order, and finds the point and spot lights of no
    /// range. A directional light is binned too, with a range that reaches every froxel: every set holds it in its
    /// place, so a fragment walks one set.</summary>
    private void UploadLights()
    {
        var view = _ctx.View;
        var lights = _ctx.Lights;
        EnsureLightCapacity(lights.Count);
        _lightCount = 0;
        _firstListed = 0;
        _unboundedCount = 0;
        for (var i = 0; i < lights.Count; i++)
        {
            var light = lights[i];
            _lights[_lightCount++] = ClusterBinning.CullLight(light, view, i);
            if (i < _maskedSlots) _firstListed = _lightCount;
            // fogMedium.slang's own test for a light that a range bounds.
            if (light.Type != PbrLightType.Directional && !(light.Range > 0f)) _unbounded[_unboundedCount++] = (ushort)i;
        }
        _unboundedListedCount = 0;
        foreach (var slot in _unbounded.AsSpan(0, _unboundedCount))
            if (slot >= _maskedSlots) _unboundedListed[_unboundedListedCount++] = slot;
        if (_lightCount > 0) _ctx.Renderer.UpdateBuffer<CullLightGpu>(_lightBuffer, 0, _lights.AsSpan(0, _lightCount));
    }

    /// <summary>Lays out the tables of the kinds the frame bins, and returns the words the buffer needs for them and
    /// every list: the lights' <paramref name="lightWords"/> and a bound on the decals' and the fog volumes'.</summary>
    private long LayOutTables(in ClusterGrid grid, bool fogColumns, long lightWords)
    {
        var froxels = grid.FroxelCount;
        _tables = new FroxelTables(froxels, _tilesX * _tilesY, _decals.End > _decals.First, _fogVolumes.End > _fogVolumes.First, fogColumns);
        _decals.Records = (uint)_tables.DecalRecord;
        _fogVolumes.Records = (uint)_tables.FogVolumeRecord;
        _firstFroxelSlotWord = _tables.RecordsWords + FroxelLightLayout.SlotWords(_unboundedListedCount);
        var decalBound = ClusterBinning.BoxSlotBound(grid, _sliceDepths, Listed(_decals));
        var fogBound = fogColumns
            ? ClusterBinning.ColumnSlotBound(grid, Listed(_fogVolumes))
            : ClusterBinning.BoxSlotBound(grid, _sliceDepths, Listed(_fogVolumes));
        return _tables.RecordsWords + lightWords
            + FroxelLightLayout.SlotWordsBound(decalBound, froxels) + FroxelLightLayout.SlotWordsBound(fogBound, _tables.FogVolumeSets);
    }

    /// <summary>Packs the frame's decals and fog volumes into view space, each kind in slot order, and finds where each
    /// kind's lists begin: the boxes whose slots the masks do not hold.</summary>
    private void UploadBoxes()
    {
        var decals = _ctx.Decals.Transforms;
        var fogVolumes = _ctx.FogVolumes.Transforms;
        EnsureBoxCapacity(decals.Length + fogVolumes.Length);
        _decals = Pack(decals, 0);
        _fogVolumes = Pack(fogVolumes, decals.Length);
        var count = decals.Length + fogVolumes.Length;
        if (count > 0) _ctx.Renderer.UpdateBuffer<CullBoxGpu>(_boxBuffer, 0, _boxes.AsSpan(0, count));
    }

    private CullBoxSetGpu Pack(ReadOnlySpan<Matrix4x4> transforms, int first)
    {
        var view = _ctx.View;
        var eye = _ctx.Scene.Camera.Position;
        for (var slot = 0; slot < transforms.Length; slot++)
            _boxes[first + slot] = ClusterBinning.CullBox(transforms[slot], view, eye, slot);
        return new CullBoxSetGpu
        {
            First = (uint)first,
            End = (uint)(first + transforms.Length),
            FirstListed = (uint)(first + Math.Min(transforms.Length, _maskedSlots)),
        };
    }

    /// <summary>The boxes of a kind that its lists hold: those past the masks.</summary>
    private ReadOnlySpan<CullBoxGpu> Listed(in CullBoxSetGpu set) =>
        _boxes.AsSpan((int)set.FirstListed, (int)(set.End - set.FirstListed));

    private static bool HasListed(in CullBoxSetGpu set) => set.FirstListed < set.End;

    /// <summary>Whether this frame's binning reserves list words: some kind has a slot past the masks.</summary>
    private bool ReservesLists => HasLists || HasListed(_decals) || HasListed(_fogVolumes);

    /// <summary>Builds the frame's own record, the point and spot lights of no range, which binning writes, and uploads
    /// its list just past every table of records; where the frame has slots past the masks, starts the cursor binning
    /// reserves the froxels' words from just past it. A frame of no more lights, decals and fog volumes than the masks
    /// hold uploads nothing here.</summary>
    private void UploadFrameList()
    {
        var first = _tables.RecordsWords;
        FroxelLightLayout.WriteRecord(_frameRecord, _unbounded.AsSpan(0, _unboundedCount), _maskedSlots, first, out _);
        var words = FroxelLightLayout.SlotWords(_unboundedListedCount);
        if (words > 0)
        {
            FroxelLightLayout.PackSlots(_frameSlots, _unboundedListed.AsSpan(0, _unboundedListedCount));
            _ctx.Renderer.UpdateBuffer<uint>(_listBuffer, (ulong)first * sizeof(uint), _frameSlots.AsSpan(0, words));
        }
        if (!ReservesLists) return;
        var cursor = (uint)_firstFroxelSlotWord;
        _ctx.Renderer.UpdateBuffer<uint>(_cursorBuffer, 0, MemoryMarshal.CreateReadOnlySpan(ref cursor, 1));
    }

    /// <summary>The lights this frame binned, in the layout the shader read them — what a test
    /// hands <see cref="ClusterBinning.Bin"/> to reproduce the lists.</summary>
    internal ReadOnlySpan<CullLightGpu> LightsForTest => _lights.AsSpan(0, _lightCount);

    /// <summary>Record 0 as this frame's binning writes it: the point and spot lights of no range.</summary>
    internal ReadOnlySpan<uint> UnboundedRecordForTest => _frameRecord;

    /// <summary>Whether this frame's sets hold lists: it has lights past <see cref="MaskedSlots"/>.</summary>
    internal bool HasLists => _firstListed < _lightCount;

    /// <summary>The decals this frame binned, as the shader read them.</summary>
    internal ReadOnlySpan<CullBoxGpu> DecalBoxesForTest => _boxes.AsSpan((int)_decals.First, (int)(_decals.End - _decals.First));

    /// <summary>The fog volumes this frame binned, as the shader read them.</summary>
    internal ReadOnlySpan<CullBoxGpu> FogVolumeBoxesForTest =>
        _boxes.AsSpan((int)_fogVolumes.First, (int)(_fogVolumes.End - _fogVolumes.First));

    /// <summary>The tables of records this frame's buffer holds.</summary>
    internal FroxelTables Tables => _tables;

    /// <summary>Whether this frame's binning reserved list words for any kind, and so moved the cursor.</summary>
    internal bool ReservedLists => ReservesLists;

    /// <summary>The grid this frame bins against.</summary>
    internal ClusterGrid Grid =>
        new(_mapping, _ctx.RenderSize.Width, _ctx.RenderSize.Height, _tilesX, _tilesY, _near, _far);

    private static void Record(LightCullingFeature self, ref PassRecording pass, int froxels)
    {
        self.EnsurePipeline();
        pass.Encoder.SetComputePipeline(self._pipeline);
        pass.SetBindGroup(0);
        pass.Encoder.Dispatch(new DispatchCommand(((uint)froxels + CullWorkgroup - 1) / CullWorkgroup, 1, 1));
    }

    [LoggerMessage(EventId = 96, Level = LogLevel.Warning,
        Message = "The froxel light lists of a {Width}x{Height} frame of {Lights} lights could take {Bytes} bytes, past the {Limit} a storage binding holds; frames like it shade every light everywhere until they fit.")]
    private static partial void LogListsTooLarge(ILogger logger, uint width, uint height, int lights, long bytes, long limit);

    [LoggerMessage(EventId = 101, Level = LogLevel.Warning,
        Message = "The froxel sets of a {Width}x{Height} frame of {Decals} decals and {FogVolumes} fog volumes could take {Bytes} bytes with the lights', past the {Limit} a storage binding holds; frames like it test every decal and fog volume everywhere until they fit.")]
    private static partial void LogBoxSetsTooLarge(ILogger logger, uint width, uint height, int decals, int fogVolumes, long bytes, long limit);

    private void EnsurePipeline()
    {
        if (!_pipeline.IsValid) _pipeline = _ctx.Renderer.CreateComputePipeline(_ctx.Shaders.Load(Program));
    }

    void IEngineProgramUser.WarmUp() => EnsurePipeline();

    void IEngineProgramUser.ProgramReplaced(string name, ShaderProgramDesc program)
    {
        if (name == Program && _pipeline.IsValid) EnginePrograms.Swap(_ctx.Renderer, ref _pipeline, _ctx.Renderer.CreateComputePipeline(program));
    }

    public void Dispose()
    {
        var renderer = _ctx.Renderer;
        if (_pipeline.IsValid) renderer.DestroyComputePipeline(_pipeline);
        renderer.DestroyBuffer(_uniformBuffer);
        renderer.DestroyBuffer(_lightBuffer);
        renderer.DestroyBuffer(_boxBuffer);
        renderer.DestroyBuffer(_sliceDepthBuffer);
        renderer.DestroyBuffer(_cursorBuffer);
        if (_listBuffer.IsValid) renderer.DestroyBuffer(_listBuffer);
    }
}
