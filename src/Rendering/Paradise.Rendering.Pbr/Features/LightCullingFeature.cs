using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Features;
using Microsoft.Extensions.Logging;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Bins point and spot lights into Forward+ froxels before opaque rendering.</summary>
/// <remarks>One compute thread handles each 32x32-pixel tile and logarithmic depth slice and writes that froxel's
/// light set: its slots below <see cref="MaskedSlots"/> as mask bits, the rest as a list. Conservative inclusion prevents missing lights; disabling culling shades all lights with the
/// same output.</remarks>
public sealed partial class LightCullingFeature : IRenderFeature
{
    /// <summary>The most the list buffer may take: WebGPU's default <c>maxStorageBufferBindingSize</c>, the limit the
    /// renderer's devices run at. A frame whose lists could take more (64 lights that each reach most froxels of an
    /// 8K frame) is not binned: every live slot shades it, as one whose projection binning does not support.</summary>
    internal const long MaxListBytes = 128L << 20;

    /// <summary>Mirror of <c>CullUniforms</c> in lightCull.slang.</summary>
    [StructLayout(LayoutKind.Sequential, Size = 112)]
    private struct CullUniformsGpu
    {
        public Vector4 Origin; // xy NDC scale, zw offset
        public Vector4 Depth;  // xy NDC scale per view depth, zw offset per view depth
        public Vector4 Params; // x near, y far, z tile size px, w light count
        public Vector4 Screen; // x width, y height, z tilesX, w tilesY
        public Vector4 Grid;   // x zSlices, y froxel count, zw unused
        public ListParams Lists;
        public UnboundedRecord Unbounded; // record 0, which the pass writes
    }

    [StructLayout(LayoutKind.Sequential, Size = 16)]
    private struct ListParams
    {
        public uint Words;       // the words the list buffer holds
        public uint FirstListed; // the first light a list holds rather than a mask
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnboundedRecord
    {
        public uint Mask0;
        public uint Mask1;
        public uint FirstWord;
        public uint Count;
    }

    private const int SliceDepthCount = ClusterBinning.ZSlices + 1;
    private const uint CullWorkgroup = 64;

    private readonly PbrContext _ctx;
    private readonly ComputePipelineHandle _pipeline;
    private readonly BindGroupLayoutDesc _group0;
    private readonly BufferHandle _uniformBuffer;
    private readonly BufferHandle _lightBuffer;
    private readonly BufferHandle _sliceDepthBuffer;
    private readonly BufferHandle _cursorBuffer;
    private readonly CullLightGpu[] _lights = new CullLightGpu[FrameUniformsGpu.MaxSceneLights];
    private readonly ushort[] _unbounded = new ushort[FrameUniformsGpu.MaxSceneLights];
    private readonly uint[] _frameRecord = new uint[FroxelLightLayout.RecordWords];
    private readonly uint[] _frameSlots = new uint[FroxelLightLayout.SlotWords(FrameUniformsGpu.MaxSceneLights)];
    private readonly ushort[] _unboundedListed = new ushort[FrameUniformsGpu.MaxSceneLights];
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
    private ViewDepthMapping _mapping;
    // Defaults matter: they are what the frame uniforms carry until the first Setup extracts the
    // real pair from a projection, and a zero near would divide by zero in the slice depths.
    private float _near = 0.05f;
    private float _far = 100f;

    internal LightCullingFeature(PbrContext ctx)
    {
        _ctx = ctx;
        var program = ShaderPrograms.Load("Shaders.lightCull");
        var uniforms = default(CullUniformsGpu);
        ShaderMirror.Uniform(program, "cull", ref uniforms)
            .Field("origin", ref uniforms.Origin)
            .Field("depth", ref uniforms.Depth)
            .Field("params", ref uniforms.Params)
            .Field("screen", ref uniforms.Screen)
            .Field("grid", ref uniforms.Grid)
            .Field("lists", ref uniforms.Lists)
            .Field("unbounded", ref uniforms.Unbounded)
            .End();
        var light = default(CullLightGpu);
        ShaderMirror.Storage(program, "cullLights", ref light)
            .Field("viewPositionRange", ref light.ViewPositionRange)
            .Field("slot", ref light.Slot, trailingPadding: 3 * sizeof(uint))
            .End();
        _pipeline = ctx.Renderer.CreateComputePipeline(program);
        _group0 = ShaderPrograms.FindGroup(program, 0);
        _uniformBuffer = ctx.Renderer.CreateBuffer(new BufferDesc(
            "PbrLightCullUniforms", (ulong)Unsafe.SizeOf<CullUniformsGpu>(),
            BufferUsage.Uniform | BufferUsage.CopyDst));
        _lightBuffer = ctx.Renderer.CreateBuffer(new BufferDesc(
            "PbrLightCullLights", (ulong)(_lights.Length * Unsafe.SizeOf<CullLightGpu>()),
            BufferUsage.Storage | BufferUsage.CopyDst));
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
        _tilesX = ClusterBinning.TilesFor(_ctx.Width);
        _tilesY = ClusterBinning.TilesFor(_ctx.Height);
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
        var scene = _ctx.Scene;
        UpdateGrid();
        _validProjection = ViewDepthMapping.TryCreate(_ctx.Projection, out _mapping, out var near, out var far);
        if (!_validProjection) return;
        _near = near;
        _far = far;
        UploadLights(scene);

        ClusterBinning.FillSliceDepths(_near, _far, _sliceDepths);
        _ctx.Renderer.UpdateBuffer<float>(_sliceDepthBuffer, 0, _sliceDepths);

        var froxels = FroxelCount;
        _firstFroxelSlotWord = FroxelLightLayout.RecordsWords(froxels) + FroxelLightLayout.SlotWords(_unboundedListedCount);
        var slotBound = ClusterBinning.SlotBound(Grid, _sliceDepths, _lights.AsSpan(_firstListed, _lightCount - _firstListed));
        var words = _firstFroxelSlotWord + FroxelLightLayout.SlotWordsBound(slotBound, froxels);
        var fit = words * sizeof(uint) <= ListBytesLimit;
        if (!fit && _listsFit)
            LogListsTooLarge(_ctx.Log, _ctx.Width, _ctx.Height, _lightCount, words * sizeof(uint), ListBytesLimit);
        _listsFit = fit;
        if (!fit) return;
        EnsureListCapacity(words);
        UploadFrameList(froxels);

        var uniforms = new CullUniformsGpu
        {
            Origin = new Vector4(_mapping.OriginScale.X, _mapping.OriginScale.Y, _mapping.OriginOffset.X, _mapping.OriginOffset.Y),
            Depth = new Vector4(_mapping.DepthScale.X, _mapping.DepthScale.Y, _mapping.DepthOffset.X, _mapping.DepthOffset.Y),
            Params = new Vector4(_near, _far, ClusterBinning.TileSize, _lightCount),
            Screen = new Vector4(_ctx.Width, _ctx.Height, _tilesX, _tilesY),
            Grid = new Vector4(ClusterBinning.ZSlices, froxels, 0f, 0f),
            Lists = new ListParams { Words = (uint)_listWords, FirstListed = (uint)_firstListed },
            Unbounded = new UnboundedRecord
            {
                Mask0 = _frameRecord[0],
                Mask1 = _frameRecord[1],
                FirstWord = _frameRecord[2],
                Count = _frameRecord[3],
            },
        };
        _ctx.Renderer.UpdateBuffer<CullUniformsGpu>(_uniformBuffer, 0, MemoryMarshal.CreateReadOnlySpan(ref uniforms, 1));

        var lists = frame.Graph.ImportBuffer(_listBuffer, GraphResourceScope.GraphOnly);
        frame.Blackboard.Publish(LightGridFrameData.Key, new LightGridFrameData(
            lists, ListBufferBytes, _tilesX, _tilesY, ClusterBinning.ZSlices, _near, _far, HasLists));
        // Binning reads only uploaded data, so where the backend has an async compute queue it starts before the
        // shadow maps and overlaps them and the prepass; the opaque pass that reads the lists waits for it.
        var asyncBinning = _ctx.Renderer.SupportsAsyncCompute;
        var bin = frame.Graph.AddComputePass("LightCull.Bin", asyncBinning ? RenderPassEvent.BeforeShadows : RenderPassEvent.BeforeOpaque);
        if (asyncBinning) bin = bin.AsyncCompute();
        bin.BindGroup(0, "PbrLightCullGroup", _group0,
            [
                GraphBinding.Buffer(0, _uniformBuffer, 0, (ulong)Unsafe.SizeOf<CullUniformsGpu>()),
                GraphBinding.Buffer(1, _lightBuffer, 0, (ulong)(_lights.Length * Unsafe.SizeOf<CullLightGpu>())),
                GraphBinding.TrackedBuffer(2, lists, 0, ListBufferBytes, write: true),
                GraphBinding.Buffer(3, _sliceDepthBuffer, 0, SliceDepthCount * sizeof(float)),
                GraphBinding.Buffer(4, _cursorBuffer, 0, sizeof(uint)),
            ])
            .Record(this, Record, froxels);
    }

    /// <summary>Packs the frame's lights into view space, in slot order, and finds the point and spot lights of no
    /// range. A directional light is binned too, with a range that reaches every froxel: every set holds it in its
    /// place, so a fragment walks one set.</summary>
    private void UploadLights(PbrScene scene)
    {
        var view = _ctx.View;
        _lightCount = 0;
        _firstListed = 0;
        _unboundedCount = 0;
        for (var i = 0; i < scene.Lights.Count && i < FrameUniformsGpu.MaxSceneLights; i++)
        {
            var light = scene.Lights[i];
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

    /// <summary>Builds the frame's own record, the point and spot lights of no range, which binning writes, and uploads
    /// its list just past every froxel's record; where the frame has lights past the masks, starts the cursor binning
    /// reserves the froxels' words from just past it. A frame of no more lights than the masks hold uploads nothing
    /// here.</summary>
    private void UploadFrameList(int froxels)
    {
        var first = FroxelLightLayout.RecordsWords(froxels);
        FroxelLightLayout.WriteRecord(_frameRecord, _unbounded.AsSpan(0, _unboundedCount), _maskedSlots, first, out _);
        var words = FroxelLightLayout.SlotWords(_unboundedListedCount);
        if (words > 0)
        {
            FroxelLightLayout.PackSlots(_frameSlots, _unboundedListed.AsSpan(0, _unboundedListedCount));
            _ctx.Renderer.UpdateBuffer<uint>(_listBuffer, (ulong)first * sizeof(uint), _frameSlots.AsSpan(0, words));
        }
        if (_firstListed == _lightCount) return;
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

    /// <summary>The grid this frame bins against.</summary>
    internal ClusterGrid Grid =>
        new(_mapping, _ctx.Width, _ctx.Height, _tilesX, _tilesY, _near, _far);

    private static void Record(LightCullingFeature self, ref PassRecording pass, int froxels)
    {
        pass.Encoder.SetComputePipeline(self._pipeline);
        pass.SetBindGroup(0);
        pass.Encoder.Dispatch(new DispatchCommand(((uint)froxels + CullWorkgroup - 1) / CullWorkgroup, 1, 1));
    }

    [LoggerMessage(EventId = 96, Level = LogLevel.Warning,
        Message = "The froxel light lists of a {Width}x{Height} frame of {Lights} lights could take {Bytes} bytes, past the {Limit} a storage binding holds; frames like it shade every light everywhere until they fit.")]
    private static partial void LogListsTooLarge(ILogger logger, uint width, uint height, int lights, long bytes, long limit);

    public void Dispose()
    {
        var renderer = _ctx.Renderer;
        renderer.DestroyComputePipeline(_pipeline);
        renderer.DestroyBuffer(_uniformBuffer);
        renderer.DestroyBuffer(_lightBuffer);
        renderer.DestroyBuffer(_sliceDepthBuffer);
        renderer.DestroyBuffer(_cursorBuffer);
        if (_listBuffer.IsValid) renderer.DestroyBuffer(_listBuffer);
    }
}
