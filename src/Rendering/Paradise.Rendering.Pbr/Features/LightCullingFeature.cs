using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Bins point and spot lights into Forward+ froxels before opaque rendering.</summary>
/// <remarks>One compute thread handles each 32x32-pixel tile and logarithmic depth slice.
/// Conservative inclusion prevents missing lights; disabling culling shades all lights with the
/// same output.</remarks>
public sealed class LightCullingFeature : IRenderFeature, IEngineProgramUser
{
    /// <summary>Mirror of <c>CullUniforms</c> in lightCull.slang.</summary>
    [StructLayout(LayoutKind.Sequential, Size = 80)]
    private struct CullUniformsGpu
    {
        public Vector4 Origin; // xy NDC scale, zw offset
        public Vector4 Depth;  // xy NDC scale per view depth, zw offset per view depth
        public Vector4 Params; // x near, y far, z tile size px, w light count
        public Vector4 Screen; // x width, y height, z tilesX, w tilesY
        public Vector4 Grid;   // x zSlices, y froxel count, zw unused
    }

    private const int SliceDepthCount = ClusterBinning.ZSlices + 1;
    private const uint CullWorkgroup = 64;
    private const string Program = "Shaders.lightCull";

    private readonly PbrContext _ctx;
    private ComputePipelineHandle _pipeline;
    private readonly BindGroupLayoutDesc _group0;
    private readonly BufferHandle _uniformBuffer;
    private readonly BufferHandle _lightBuffer;
    private readonly BufferHandle _sliceDepthBuffer;
    private readonly CullLightGpu[] _lights = new CullLightGpu[FrameUniformsGpu.MaxSceneLights];
    private readonly float[] _sliceDepths = new float[SliceDepthCount];

    private BufferHandle _clusterBuffer;
    private int _clusterWords;
    private int _tilesX;
    private int _tilesY;
    private int _lightCount;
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
        var program = ctx.Shaders.Load(Program);
        var uniforms = default(CullUniformsGpu);
        ShaderMirror.Uniform(program, "cull", ref uniforms)
            .Field("origin", ref uniforms.Origin)
            .Field("depth", ref uniforms.Depth)
            .Field("params", ref uniforms.Params)
            .Field("screen", ref uniforms.Screen)
            .Field("grid", ref uniforms.Grid)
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
        // Fixed size: the light budget is the mask width, so this array never grows.
        _lightBuffer = ctx.Renderer.CreateBuffer(new BufferDesc(
            "PbrLightCullLights", (ulong)(_lights.Length * Unsafe.SizeOf<CullLightGpu>()),
            BufferUsage.Storage | BufferUsage.CopyDst));
        _sliceDepthBuffer = ctx.Renderer.CreateBuffer(new BufferDesc(
            "PbrLightCullSliceDepths", SliceDepthCount * sizeof(float),
            BufferUsage.Storage | BufferUsage.CopyDst));
        EnsureClusterBuffer();
    }

    public FeatureDefinition Definition => PbrFeatures.LightCulling;
    public FrameRequirements Requires => FrameRequirements.None;

    /// <summary>Whether the masks in <see cref="ClusterBuffer"/> describe this frame.</summary>
    internal bool Active => _enabled && _validProjection;

    /// <summary>The froxel mask buffer retained for GPU readback diagnostics.</summary>
    internal BufferHandle ClusterBuffer => _clusterBuffer;

    internal ulong ClusterBufferBytes => (ulong)_clusterWords * sizeof(uint);

    internal int TilesX => _tilesX;
    internal int TilesY => _tilesY;
    internal static int ZSlices => ClusterBinning.ZSlices;

    /// <summary>The camera near and far the slices span, extracted from the frame's projection.
    /// The fragment shader slices with the same pair, so they ride the frame uniforms.</summary>
    internal float Near => _near;

    internal float Far => _far;

    public void Resize(uint width, uint height) => EnsureClusterBuffer();

    /// <summary>Keeps retained diagnostics in sync when the feature stops publishing its grid.</summary>
    public void OnEnabledChanged(bool enabled) => _enabled = enabled;

    private void EnsureClusterBuffer()
    {
        var tilesX = ClusterBinning.TilesFor(_ctx.Width);
        var tilesY = ClusterBinning.TilesFor(_ctx.Height);
        if (tilesX == _tilesX && tilesY == _tilesY && _clusterBuffer.IsValid) return;
        if (_clusterBuffer.IsValid) _ctx.Renderer.DestroyBuffer(_clusterBuffer);
        _tilesX = tilesX;
        _tilesY = tilesY;
        _clusterWords = tilesX * tilesY * ClusterBinning.ZSlices * ClusterBinning.MaskWordsPerFroxel;
        // CopySrc so a test can read the masks back and compare them with ClusterBinning — the
        // agreement that keeps the shader and its CPU twin one algorithm.
        _clusterBuffer = _ctx.Renderer.CreateBuffer(new BufferDesc(
            "PbrClusterMasks", (ulong)_clusterWords * sizeof(uint),
            BufferUsage.Storage | BufferUsage.CopyDst | BufferUsage.CopySrc));
    }

    public void Setup(in FrameContext frame)
    {
        var scene = _ctx.Scene;
        EnsureClusterBuffer();
        _validProjection = ViewDepthMapping.TryCreate(_ctx.Projection, out _mapping, out var near, out var far);
        if (!_validProjection) return;
        _near = near;
        _far = far;
        UploadLights(scene);

        ClusterBinning.FillSliceDepths(_near, _far, _sliceDepths);
        _ctx.Renderer.UpdateBuffer<float>(_sliceDepthBuffer, 0, _sliceDepths);

        var froxels = _tilesX * _tilesY * ClusterBinning.ZSlices;
        var uniforms = new CullUniformsGpu
        {
            Origin = new Vector4(_mapping.OriginScale.X, _mapping.OriginScale.Y, _mapping.OriginOffset.X, _mapping.OriginOffset.Y),
            Depth = new Vector4(_mapping.DepthScale.X, _mapping.DepthScale.Y, _mapping.DepthOffset.X, _mapping.DepthOffset.Y),
            Params = new Vector4(_near, _far, ClusterBinning.TileSize, _lightCount),
            Screen = new Vector4(_ctx.Width, _ctx.Height, _tilesX, _tilesY),
            Grid = new Vector4(ClusterBinning.ZSlices, froxels, 0f, 0f),
        };
        _ctx.Renderer.UpdateBuffer<CullUniformsGpu>(_uniformBuffer, 0, MemoryMarshal.CreateReadOnlySpan(ref uniforms, 1));

        var masks = frame.Graph.ImportBuffer(_clusterBuffer, GraphResourceScope.GraphOnly);
        frame.Blackboard.Publish(LightGridFrameData.Key, new LightGridFrameData(
            masks, ClusterBufferBytes, _tilesX, _tilesY, ClusterBinning.ZSlices, _near, _far));
        // Binning reads only uploaded data, so where the backend has an async compute queue it starts before the
        // shadow maps and overlaps them and the prepass; the opaque pass that reads the masks waits for it.
        var asyncBinning = _ctx.Renderer.SupportsAsyncCompute;
        var bin = frame.Graph.AddComputePass("LightCull.Bin", asyncBinning ? RenderPassEvent.BeforeShadows : RenderPassEvent.BeforeOpaque);
        if (asyncBinning) bin = bin.AsyncCompute();
        bin.BindGroup(0, "PbrLightCullGroup", _group0,
            [
                GraphBinding.Buffer(0, _uniformBuffer, 0, (ulong)Unsafe.SizeOf<CullUniformsGpu>()),
                GraphBinding.Buffer(1, _lightBuffer, 0, (ulong)(_lights.Length * Unsafe.SizeOf<CullLightGpu>())),
                GraphBinding.TrackedBuffer(2, masks, 0, ClusterBufferBytes, write: true),
                GraphBinding.Buffer(3, _sliceDepthBuffer, 0, SliceDepthCount * sizeof(float)),
            ])
            .Record(this, Record, froxels);
    }

    /// <summary>Packs the frame's point and spot lights into view space. Directional lights are
    /// left out rather than skipped in the shader: they reach every froxel, so binning them would
    /// only cost every thread a branch and every mask a bit that is always set.</summary>
    private void UploadLights(PbrScene scene)
    {
        var view = _ctx.View;
        _lightCount = 0;
        for (var i = 0; i < scene.Lights.Count && i < FrameUniformsGpu.MaxSceneLights; i++)
        {
            var light = scene.Lights[i];
            if (light.Type == PbrLightType.Directional) continue;
            _lights[_lightCount++] = ClusterBinning.CullLight(light, view, i);
        }
        if (_lightCount > 0) _ctx.Renderer.UpdateBuffer<CullLightGpu>(_lightBuffer, 0, _lights.AsSpan(0, _lightCount));
    }

    /// <summary>The lights this frame binned, in the layout the shader read them — what a test
    /// hands <see cref="ClusterBinning.Bin"/> to reproduce the masks.</summary>
    internal ReadOnlySpan<CullLightGpu> LightsForTest => _lights.AsSpan(0, _lightCount);

    internal ClusterGrid GridForTest =>
        new(_mapping, _ctx.Width, _ctx.Height, _tilesX, _tilesY, _near, _far);

    private static void Record(LightCullingFeature self, ref PassRecording pass, int froxels)
    {
        pass.Encoder.SetComputePipeline(self._pipeline);
        pass.SetBindGroup(0);
        pass.Encoder.Dispatch(new DispatchCommand(((uint)froxels + CullWorkgroup - 1) / CullWorkgroup, 1, 1));
    }

    void IEngineProgramUser.ProgramReplaced(string name, ShaderProgramDesc program)
    {
        if (name != Program) return;
        _ctx.Renderer.DestroyComputePipeline(_pipeline);
        _pipeline = _ctx.Renderer.CreateComputePipeline(program);
    }

    public void Dispose()
    {
        var renderer = _ctx.Renderer;
        renderer.DestroyComputePipeline(_pipeline);
        renderer.DestroyBuffer(_uniformBuffer);
        renderer.DestroyBuffer(_lightBuffer);
        renderer.DestroyBuffer(_sliceDepthBuffer);
        if (_clusterBuffer.IsValid) renderer.DestroyBuffer(_clusterBuffer);
    }
}
