using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Bins point and spot lights into Forward+ froxels before opaque rendering.</summary>
/// <remarks>One compute thread handles each 32x32-pixel tile and logarithmic depth slice and writes that froxel's
/// light list. Conservative inclusion prevents missing lights; disabling culling shades all lights with the
/// same output.</remarks>
public sealed class LightCullingFeature : IRenderFeature
{
    /// <summary>Mirror of <c>CullUniforms</c> in lightCull.slang.</summary>
    [StructLayout(LayoutKind.Sequential, Size = 96)]
    private struct CullUniformsGpu
    {
        public Vector4 Origin; // xy NDC scale, zw offset
        public Vector4 Depth;  // xy NDC scale per view depth, zw offset per view depth
        public Vector4 Params; // x near, y far, z tile size px, w light count
        public Vector4 Screen; // x width, y height, z tilesX, w tilesY
        public Vector4 Grid;   // x zSlices, y froxel count, zw unused
        public uint ListWords; // the words the list buffer holds; three words unused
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
    private readonly ushort[] _directional = new ushort[FrameUniformsGpu.MaxSceneLights];
    private readonly ushort[] _unbounded = new ushort[FrameUniformsGpu.MaxSceneLights];
    private readonly uint[] _frameRecords = new uint[FroxelLightLayout.FirstFroxelRecord * FroxelLightLayout.RecordWords];
    private readonly uint[] _frameSlots = new uint[2 * FroxelLightLayout.SlotWords(FrameUniformsGpu.MaxSceneLights)];
    private readonly float[] _sliceDepths = new float[SliceDepthCount];

    private BufferHandle _listBuffer;
    private int _listWords;
    private int _tilesX;
    private int _tilesY;
    private int _lightCount;
    private int _directionalCount;
    private int _unboundedCount;
    private int _firstFroxelSlotWord;
    private bool _enabled = true;
    private bool _validProjection = true;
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
            .Field("lists", ref uniforms.ListWords, trailingPadding: 3 * sizeof(uint))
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
    internal bool Active => _enabled && _validProjection;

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

    /// <summary>Grows the list buffer to at least <paramref name="words"/>, doubling, before any pass of the frame
    /// binds it; work already submitted keeps the old one alive.</summary>
    private void EnsureListCapacity(long words)
    {
        if (words <= _listWords && _listBuffer.IsValid) return;
        var capacity = Math.Max((long)_listWords, 1024);
        while (capacity < words) capacity *= 2;
        // A storage buffer binding is addressed in 32-bit bytes on every backend.
        if (capacity * sizeof(uint) > uint.MaxValue)
            throw new InvalidOperationException($"The froxel light lists would take {capacity * sizeof(uint)} bytes.");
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
        UploadFrameLists(froxels);
        var slotBound = ClusterBinning.SlotBound(GridForTest, _sliceDepths, _lights.AsSpan(0, _lightCount));
        EnsureListCapacity(_firstFroxelSlotWord + FroxelLightLayout.SlotWordsBound(slotBound, froxels));
        _ctx.Renderer.UpdateBuffer<uint>(_listBuffer, 0, _frameRecords);
        var frameSlotsAt = FroxelLightLayout.RecordsWords(froxels);
        if (_firstFroxelSlotWord > frameSlotsAt)
            _ctx.Renderer.UpdateBuffer<uint>(_listBuffer, (ulong)frameSlotsAt * sizeof(uint),
                _frameSlots.AsSpan(0, _firstFroxelSlotWord - frameSlotsAt));
        var cursor = (uint)_firstFroxelSlotWord;
        _ctx.Renderer.UpdateBuffer<uint>(_cursorBuffer, 0, MemoryMarshal.CreateReadOnlySpan(ref cursor, 1));

        var uniforms = new CullUniformsGpu
        {
            Origin = new Vector4(_mapping.OriginScale.X, _mapping.OriginScale.Y, _mapping.OriginOffset.X, _mapping.OriginOffset.Y),
            Depth = new Vector4(_mapping.DepthScale.X, _mapping.DepthScale.Y, _mapping.DepthOffset.X, _mapping.DepthOffset.Y),
            Params = new Vector4(_near, _far, ClusterBinning.TileSize, _lightCount),
            Screen = new Vector4(_ctx.Width, _ctx.Height, _tilesX, _tilesY),
            Grid = new Vector4(ClusterBinning.ZSlices, froxels, 0f, 0f),
            ListWords = (uint)_listWords,
        };
        _ctx.Renderer.UpdateBuffer<CullUniformsGpu>(_uniformBuffer, 0, MemoryMarshal.CreateReadOnlySpan(ref uniforms, 1));

        var lists = frame.Graph.ImportBuffer(_listBuffer, GraphResourceScope.GraphOnly);
        frame.Blackboard.Publish(LightGridFrameData.Key, new LightGridFrameData(
            lists, ListBufferBytes, _tilesX, _tilesY, ClusterBinning.ZSlices, _near, _far));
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

    /// <summary>Packs the frame's point and spot lights into view space, and lists its directional lights and the
    /// lights no range bounds. Directional lights are left out of binning rather than skipped in the shader: they
    /// reach every froxel, so binning them would only cost every thread a test and every list a slot.</summary>
    private void UploadLights(PbrScene scene)
    {
        var view = _ctx.View;
        _lightCount = 0;
        _directionalCount = 0;
        _unboundedCount = 0;
        for (var i = 0; i < scene.Lights.Count && i < FrameUniformsGpu.MaxSceneLights; i++)
        {
            var light = scene.Lights[i];
            // The shaders' own tests: lighting.slang's for a directional light, fogMedium.slang's for one that a
            // range bounds.
            var isDirectional = light.Type == PbrLightType.Directional;
            if (isDirectional) _directional[_directionalCount++] = (ushort)i;
            if (isDirectional || !(light.Range > 0f)) _unbounded[_unboundedCount++] = (ushort)i;
            if (!isDirectional) _lights[_lightCount++] = ClusterBinning.CullLight(light, view, i);
        }
        if (_lightCount > 0) _ctx.Renderer.UpdateBuffer<CullLightGpu>(_lightBuffer, 0, _lights.AsSpan(0, _lightCount));
    }

    /// <summary>Lays out the frame's own lists, the directional and the unbounded lights, just past every froxel's
    /// record, where the froxels' lists follow them.</summary>
    private void UploadFrameLists(int froxels)
    {
        var first = FroxelLightLayout.RecordsWords(froxels);
        var directionalWords = FroxelLightLayout.SlotWords(_directionalCount);
        var unboundedWords = FroxelLightLayout.SlotWords(_unboundedCount);
        _frameRecords[FroxelLightLayout.DirectionalRecord * FroxelLightLayout.RecordWords] = (uint)first;
        _frameRecords[FroxelLightLayout.DirectionalRecord * FroxelLightLayout.RecordWords + 1] = (uint)_directionalCount;
        _frameRecords[FroxelLightLayout.UnboundedRecord * FroxelLightLayout.RecordWords] = (uint)(first + directionalWords);
        _frameRecords[FroxelLightLayout.UnboundedRecord * FroxelLightLayout.RecordWords + 1] = (uint)_unboundedCount;
        FroxelLightLayout.PackSlots(_frameSlots, _directional.AsSpan(0, _directionalCount));
        FroxelLightLayout.PackSlots(_frameSlots.AsSpan(directionalWords), _unbounded.AsSpan(0, _unboundedCount));
        _firstFroxelSlotWord = first + directionalWords + unboundedWords;
    }

    /// <summary>The lights this frame binned, in the layout the shader read them — what a test
    /// hands <see cref="ClusterBinning.Bin"/> to reproduce the lists.</summary>
    internal ReadOnlySpan<CullLightGpu> LightsForTest => _lights.AsSpan(0, _lightCount);

    internal ClusterGrid GridForTest =>
        new(_mapping, _ctx.Width, _ctx.Height, _tilesX, _tilesY, _near, _far);

    private static void Record(LightCullingFeature self, ref PassRecording pass, int froxels)
    {
        pass.Encoder.SetComputePipeline(self._pipeline);
        pass.SetBindGroup(0);
        pass.Encoder.Dispatch(new DispatchCommand(((uint)froxels + CullWorkgroup - 1) / CullWorkgroup, 1, 1));
    }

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
