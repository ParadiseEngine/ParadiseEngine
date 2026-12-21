using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Current-frame conservative GPU occlusion using max-depth tiles and indexed indirect draws.</summary>
public sealed class OcclusionCullingFeature : IRenderFeature, IEngineProgramUser
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct DrawBoundsGpu
    {
        public Vector4 Rectangle;
        public float Nearest;
        public uint IndexCount;
        public uint Visible;
        public uint Projected;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OcclusionUniformsGpu
    {
        public Vector4 Screen;
        public Vector4 Counts;
    }

    public const uint IndirectStride = 5 * sizeof(uint);
    private const string DepthProgram = "Shaders.occluderDepth";
    private const string ReduceProgram = "Shaders.occlusionDepth";
    private const string CullProgram = "Shaders.occlusionCull";
    private readonly PbrContext _ctx;
    private VisibilityFrameData _visibility;
    private ShaderProgramDesc _depthProgram;
    // Indexed by PipelineVariants.FacingIndex: occluders cull the faces the scene culls. Drawn
    // double-sided, a single-sided wall seen from behind would hide what the scene shows through it.
    private readonly PipelineHandle[] _depthPipelines = new PipelineHandle[PipelineVariants.Facings];
    private ComputePipelineHandle _reducePipeline;
    private ComputePipelineHandle _cullPipeline;
    private readonly BindGroupLayoutDesc _reduceGroup;
    private readonly BindGroupLayoutDesc _cullGroup;
    private readonly BufferHandle _uniforms;
    private BufferHandle _boundsBuffer;
    private DrawBoundsGpu[] _bounds = [];
    private BufferHandle _depthTiles;
    private int _tilesX;
    private int _tilesY;
    private GraphBuffer _graphArguments;

    internal OcclusionCullingFeature(PbrContext ctx)
    {
        _ctx = ctx;
        _depthProgram = ShaderPrograms.WithDynamicDrawRing(ctx.Shaders.Load(DepthProgram));
        UniformLayoutValidator.ValidateDraw(_depthProgram);
        _depthPipelines[PipelineVariants.FacingIndex(default)] = ctx.Renderer.CreateDepthOnlyPipeline(_depthProgram, TextureFormat.Depth32Float, _depthProgram.VertexBuffers,
            PbrTargets.NearerDepth);
        var reduce = ctx.Shaders.Load(ReduceProgram);
        _reducePipeline = ctx.Renderer.CreateComputePipeline(reduce);
        _reduceGroup = ShaderPrograms.FindGroup(reduce, 0);
        var cull = ctx.Shaders.Load(CullProgram);
        ValidateLayout(reduce, cull);
        _cullPipeline = ctx.Renderer.CreateComputePipeline(cull);
        _cullGroup = ShaderPrograms.FindGroup(cull, 0);
        _uniforms = ctx.Renderer.CreateBuffer(new BufferDesc(
            "PbrOcclusionUniforms", (ulong)Unsafe.SizeOf<OcclusionUniformsGpu>(), BufferUsage.Uniform | BufferUsage.CopyDst));
        EnsureDrawCapacity(DrawBufferCapacity.Initial);
        EnsureTargets();
    }

    private static void ValidateLayout(ShaderProgramDesc reduce, ShaderProgramDesc cull)
    {
        ValidateUniforms(reduce);
        ValidateUniforms(cull);

        var bounds = default(DrawBoundsGpu);
        ShaderMirror.Storage(cull, "bounds", ref bounds)
            .Field("rectangle", ref bounds.Rectangle)
            .Field("nearest", ref bounds.Nearest)
            .Field("indexCount", ref bounds.IndexCount)
            .Field("visible", ref bounds.Visible)
            .Field("projected", ref bounds.Projected)
            .End();
    }

    private static void ValidateUniforms(ShaderProgramDesc program)
    {
        var uniforms = default(OcclusionUniformsGpu);
        ShaderMirror.Uniform(program, "occlusion", ref uniforms)
            .Field("screen", ref uniforms.Screen)
            .Field("counts", ref uniforms.Counts)
            .End();
    }

    public FeatureDefinition Definition => PbrFeatures.OcclusionCulling;
    public FrameRequirements Requires => FrameRequirements.None;

    /// <summary>True only when this frame generates the indirect arguments.</summary>
    public bool Active { get; private set; }

    /// <summary>One indexed-indirect record per opaque draw: index count, instance count, first index, signed base vertex and first instance.</summary>
    public BufferHandle IndirectBuffer { get; private set; }
    public ulong IndirectBufferBytes => (ulong)_bounds.Length * IndirectStride;
    public int DrawCount { get; private set; }
    private ulong BoundsBytes => (ulong)_bounds.Length * (ulong)Unsafe.SizeOf<DrawBoundsGpu>();
    internal ReadOnlySpan<DrawBoundsGpu> Bounds => _bounds.AsSpan(0, DrawCount);
    internal BufferHandle DepthTiles => _depthTiles;
    internal int TilesX => _tilesX;
    internal ulong DepthTileBytes => (ulong)(_tilesX * _tilesY * sizeof(float));

    public void OnEnabledChanged(bool enabled)
    {
        Active = false;
        DrawCount = 0;
    }

    public void Resize(uint width, uint height) => EnsureTargets();

    private void EnsureDrawCapacity(int required)
    {
        if (_bounds.Length >= required) return;
        var bounds = new DrawBoundsGpu[DrawBufferCapacity.Grow(_bounds.Length, required)];
        var buffer = _ctx.Renderer.CreateBuffer(new BufferDesc("PbrOcclusionBounds",
            (ulong)bounds.Length * (ulong)Unsafe.SizeOf<DrawBoundsGpu>(), BufferUsage.Storage | BufferUsage.CopyDst));
        BufferHandle arguments;
        try
        {
            arguments = _ctx.Renderer.CreateBuffer(new BufferDesc("PbrOcclusionArguments",
                (ulong)bounds.Length * IndirectStride, BufferUsage.Storage | BufferUsage.Indirect | BufferUsage.CopySrc));
        }
        catch
        {
            _ctx.Renderer.DestroyBuffer(buffer);
            throw;
        }
        if (_boundsBuffer.IsValid) _ctx.Renderer.DestroyBuffer(_boundsBuffer);
        if (IndirectBuffer.IsValid) _ctx.Renderer.DestroyBuffer(IndirectBuffer);
        _bounds = bounds;
        _boundsBuffer = buffer;
        IndirectBuffer = arguments;
    }

    private void EnsureTargets()
    {
        _ctx.Targets.Ensure(PbrTargets.OccluderDepth, _ctx.FrameTarget(TextureFormat.Depth32Float));
        var tilesX = ((int)_ctx.Width + Visibility.TileSize - 1) / Visibility.TileSize;
        var tilesY = ((int)_ctx.Height + Visibility.TileSize - 1) / Visibility.TileSize;
        if (_depthTiles.IsValid && tilesX == _tilesX && tilesY == _tilesY) return;
        if (_depthTiles.IsValid) _ctx.Renderer.DestroyBuffer(_depthTiles);
        _tilesX = tilesX;
        _tilesY = tilesY;
        _depthTiles = _ctx.Renderer.CreateBuffer(new BufferDesc("PbrOcclusionDepthTiles", DepthTileBytes,
            BufferUsage.Storage | BufferUsage.CopySrc));
    }

    public void Setup(in FrameContext frame)
    {
        _visibility = frame.Blackboard.GetOrDefault(VisibilityFrameData.Key, default);
        // The GPU-driven path culls against its own depth pyramid; the draws it leaves to the CPU
        // path are not occlusion culled in such a frame.
        Active = _ctx.Scene.Visibility.OcclusionEnabled && _ctx.Opaque.Count > 0 && !_ctx.Frame.GpuDriven;
        DrawCount = Active ? _ctx.Opaque.Count : 0;
        if (!Active) return;
        EnsureDrawCapacity(DrawCount);
        var objects = CollectionsMarshal.AsSpan(_ctx.Frame.Objects);
        for (var i = 0; i < DrawCount; i++)
        {
            var draw = _ctx.Opaque[i];
            ref readonly var data = ref objects[draw.ObjectIndex];
            var b = new DrawBoundsGpu { IndexCount = draw.Primitive.IndexCount, Visible = _visibility.OpaqueVisible(i) ? 1u : 0u };
            if (b.Visible != 0 && DrawVisibility.TryCameraBounds(_ctx.Frame, _ctx.Materials, in draw, out var min, out var max)
                && Visibility.TryProject(min, max, data.Mvp, _ctx.Width, _ctx.Height, out b.Rectangle, out b.Nearest)) b.Projected = 1;
            _bounds[i] = b;
        }
        var uniforms = new OcclusionUniformsGpu
        {
            Screen = new Vector4(_ctx.Width, _ctx.Height, _tilesX, _tilesY),
            Counts = new Vector4(DrawCount, 0f, 0f, 0f),
        };
        _ctx.Renderer.UpdateBuffer<OcclusionUniformsGpu>(_uniforms, 0, MemoryMarshal.CreateReadOnlySpan(ref uniforms, 1));
        _ctx.Renderer.UpdateBuffer<DrawBoundsGpu>(_boundsBuffer, 0, Bounds);

        // A dedicated depth pass excludes cutouts and displaced shaders: treating their holes or
        // undisplaced geometry as solid would hide visible surfaces behind them.
        var depth = frame.Graph.Texture(PbrTargets.OccluderDepth);
        frame.Graph.AddRasterPass("Visibility.OccluderDepth", RenderPassEvent.AfterPrepass)
            .Depth(depth, LoadOp.Clear, clear: PbrTargets.FarDepth)
            .Record(this, RecordDepth);
        var tiles = frame.Graph.ImportBuffer(_depthTiles, GraphResourceScope.GraphOnly);
        frame.Graph.AddComputePass("Visibility.ReduceDepth", RenderPassEvent.BeforeOpaque, -20)
            .BindGroup(0, "PbrOcclusionReduce", _reduceGroup,
            [
                GraphBinding.Buffer(0, _uniforms, 0, 32),
                GraphBinding.Texture(1, depth),
                GraphBinding.TrackedBuffer(2, tiles, 0, DepthTileBytes, write: true),
            ])
            .Record(this, RecordReduce);
        _graphArguments = frame.Graph.ImportBuffer(IndirectBuffer, GraphResourceScope.GraphOnly);
        frame.Graph.AddComputePass("Visibility.CullDraws", RenderPassEvent.BeforeOpaque, -10)
            .BindGroup(0, "PbrOcclusionCull", _cullGroup,
            [
                GraphBinding.Buffer(0, _uniforms, 0, 32),
                GraphBinding.Buffer(1, _boundsBuffer, 0, BoundsBytes),
                GraphBinding.TrackedBuffer(2, tiles, 0, DepthTileBytes),
                GraphBinding.TrackedBuffer(3, _graphArguments, 0, IndirectBufferBytes, write: true),
            ])
            .Record(this, RecordCull);
        frame.Blackboard.Publish(OcclusionFrameData.Key, new OcclusionFrameData(_graphArguments, IndirectBuffer, IndirectStride));
    }

    private static void RecordDepth(OcclusionCullingFeature self, ref PassRecording pass, int _)
    {
        var ctx = self._ctx;
        ref var encoder = ref pass.Encoder;
        var activePipeline = default(PipelineHandle);
        for (var i = 0; i < ctx.Opaque.Count; i++)
        {
            var primitive = ctx.Opaque[i].Primitive;
            if (!self._visibility.OpaqueVisible(i) || primitive.Skinned || primitive.Dynamic || !ctx.Materials.IsOccluder(primitive.MaterialId)) continue;
            var pipeline = self.DepthPipeline(ctx.Materials.FacingOf(ctx.Opaque[i]));
            if (activePipeline != pipeline)
            {
                encoder.SetPipeline(pipeline);
                activePipeline = pipeline;
            }
            encoder.SetBindGroup(0, ctx.DrawGroup, (uint)i * ctx.DrawStride);
            encoder.SetGeometry(primitive);
            encoder.DrawIndexed(new DrawIndexedCommand(primitive.IndexCount, 1, 0, 0, 0));
        }
    }

    private static void RecordReduce(OcclusionCullingFeature self, ref PassRecording pass, int _)
    {
        pass.Encoder.SetComputePipeline(self._reducePipeline);
        pass.SetBindGroup(0);
        pass.Encoder.Dispatch(new DispatchCommand((uint)(self._tilesX * self._tilesY + 63) / 64, 1, 1));
    }

    private static void RecordCull(OcclusionCullingFeature self, ref PassRecording pass, int _)
    {
        pass.Encoder.SetComputePipeline(self._cullPipeline);
        pass.SetBindGroup(0);
        pass.Encoder.Dispatch(new DispatchCommand((uint)(self.DrawCount + 63) / 64, 1, 1));
    }

    private PipelineHandle DepthPipeline(Facing facing)
    {
        facing = facing.DepthOnly;
        ref var pipeline = ref _depthPipelines[PipelineVariants.FacingIndex(facing)];
        if (!pipeline.IsValid)
            pipeline = _ctx.Renderer.CreateDepthOnlyPipeline(_depthProgram, TextureFormat.Depth32Float,
                _depthProgram.VertexBuffers, PbrTargets.NearerDepth, cullMode: facing.Cull, frontFace: facing.FrontFace);
        return pipeline;
    }

    void IEngineProgramUser.ProgramReplaced(string name, ShaderProgramDesc program)
    {
        var renderer = _ctx.Renderer;
        switch (name)
        {
            case DepthProgram:
                _depthProgram = ShaderPrograms.WithDynamicDrawRing(program);
                DestroyDepthPipelines();
                break;
            case ReduceProgram:
                renderer.DestroyComputePipeline(_reducePipeline);
                _reducePipeline = renderer.CreateComputePipeline(program);
                break;
            case CullProgram:
                renderer.DestroyComputePipeline(_cullPipeline);
                _cullPipeline = renderer.CreateComputePipeline(program);
                break;
        }
    }

    private void DestroyDepthPipelines()
    {
        for (var i = 0; i < _depthPipelines.Length; i++)
        {
            if (_depthPipelines[i].IsValid) _ctx.Renderer.DestroyPipeline(_depthPipelines[i]);
            _depthPipelines[i] = default;
        }
    }

    public void Dispose()
    {
        DestroyDepthPipelines();
        _ctx.Renderer.DestroyComputePipeline(_reducePipeline);
        _ctx.Renderer.DestroyComputePipeline(_cullPipeline);
        _ctx.Renderer.DestroyBuffer(_uniforms);
        _ctx.Renderer.DestroyBuffer(_boundsBuffer);
        _ctx.Renderer.DestroyBuffer(IndirectBuffer);
        _ctx.Renderer.DestroyBuffer(_depthTiles);
    }
}
