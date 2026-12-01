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
/// path in the same frame. A compute pass selects each instance's levels of detail by projected size,
/// as <see cref="PbrLod"/> describes and the CPU path's selection does, with the hysteresis state kept
/// per slot, and lists each instance the camera's frustum keeps in the groups of its level;
/// <see cref="ShadowFeature"/> culls the same store for each shadow view at the shadow level.
/// With <see cref="PbrVisibility.OcclusionEnabled"/> the camera's shading draws split into two phases:
/// depth priming draws the instances visible last frame, a hierarchical depth pyramid is built from
/// that depth, and the instances it does not hide that were not drawn yet are drawn after it. This
/// replaces <see cref="OcclusionCullingFeature"/> for the frame, so the instances left on the CPU path
/// are not occlusion-culled in it (#466).</remarks>
public sealed class GpuDrivenFeature : IRenderFeature
{
    [StructLayout(LayoutKind.Sequential, Size = 144)]
    private struct CullUniformsGpu
    {
        public Matrix4x4 ViewProj;
        public uint Slots;
        public uint Groups;
        public uint Views;
        public uint VisibleCapacity;
        public GpuTableOffsets Tables;
        public Vector4 Lod;
        public uint FrustumCulling;
        public uint ForcedLevel;
        public uint Occlusion;
        public uint PyramidLevels;
        public uint Width;
        public uint Height;
        public uint TilesX;
        public uint TilesY;
    }

    private readonly PbrContext _ctx;
    private readonly GpuScene _scene;
    private BindGroupLayoutDesc? _cullGroup;
    private ComputePipelineHandle _reset;
    private ComputePipelineHandle _cullCamera;
    private ComputePipelineHandle _cullOcclusion;
    private GpuDepthPyramid? _pyramid;
    private BufferHandle _uniforms;
    private CullUniformsGpu _cull;
    private GrowableBuffer _arguments;
    private GrowableBuffer _visible;
    private bool _wasActive;
    private PbrScene? _source;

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
        _scene.Sync(_ctx.Frame.GpuInstances, _ctx.Materials);
        if (_scene.LiveCount == 0 || _scene.GroupCount == 0) return;
        Active = true;

        var occlusion = _ctx.Frame.GpuOcclusion;
        var views = occlusion ? GpuDrivenFrameData.OcclusionViewCount : GpuDrivenFrameData.ViewCount;
        var groups = _scene.GroupCount;
        var pyramid = _pyramid!;
        pyramid.Ensure(_ctx.Width, _ctx.Height);
        var visibleCapacity = Math.Max(1, _scene.VisibleCapacity);
        EnsureOutputs(views * groups, views * visibleCapacity);
        _cull = new CullUniformsGpu
        {
            ViewProj = _ctx.ViewProjection,
            Slots = (uint)_scene.SlotCount,
            Groups = (uint)groups,
            Views = (uint)views,
            VisibleCapacity = (uint)visibleCapacity,
            Tables = _scene.Tables.Offsets,
            Lod = LodParameters(_ctx.Scene.Lod, _ctx.Scene.Camera.Projection.M22),
            FrustumCulling = frame.Blackboard.TryGet(VisibilityFrameData.Key, out _) ? 1u : 0u,
            ForcedLevel = _ctx.Scene.Lod.ForcedLevel >= 0 ? (uint)_ctx.Scene.Lod.ForcedLevel : uint.MaxValue,
            Occlusion = occlusion ? 1u : 0u,
            PyramidLevels = (uint)pyramid.LevelCount,
            Width = _ctx.Width,
            Height = _ctx.Height,
            TilesX = pyramid.TilesX,
            TilesY = pyramid.TilesY,
        };
        _ctx.Renderer.UpdateBuffer<CullUniformsGpu>(_uniforms, 0, MemoryMarshal.CreateReadOnlySpan(ref _cull, 1));

        var graph = frame.Graph;
        var arguments = graph.ImportBuffer(_arguments.Buffer, GraphResourceScope.GraphOnly);
        var visible = graph.ImportBuffer(_visible.Buffer, GraphResourceScope.GraphOnly);
        var draws = graph.ImportBuffer(_scene.DrawBuffer, GraphResourceScope.GraphOnly);
        var lodStates = graph.ImportBuffer(_scene.LodStateBuffer, GraphResourceScope.GraphOnly);
        var argumentBytes = (ulong)(views * groups) * OcclusionCullingFeature.IndirectStride;
        var visibleBytes = (ulong)(views * visibleCapacity) * sizeof(uint);
        // This pass's group binds the pyramid untracked: only cullOcclusion reads it, after it is built.
        graph.AddComputePass("GpuDriven.Cull", RenderPassEvent.BeforeShadows)
            .BindGroup(0, "PbrGpuCull", _cullGroup!,
            [
                GraphBinding.Buffer(0, _uniforms, 0, (ulong)Unsafe.SizeOf<CullUniformsGpu>()),
                GraphBinding.Buffer(1, _scene.InstanceBuffer, 0, _scene.InstanceBytes),
                GraphBinding.Buffer(2, _scene.Tables.Buffer, 0, _scene.Tables.Bytes),
                GraphBinding.TrackedBuffer(3, draws, 0, _scene.DrawBytes, write: true),
                GraphBinding.TrackedBuffer(4, arguments, 0, argumentBytes, write: true),
                GraphBinding.TrackedBuffer(5, visible, 0, visibleBytes, write: true),
                GraphBinding.TrackedBuffer(6, lodStates, 0, _scene.LodStateBytes, write: true),
                GraphBinding.Buffer(7, pyramid.Buffer, 0, pyramid.Bytes),
            ])
            .Record(this, RecordCull);
        if (occlusion)
        {
            var depthPyramid = graph.ImportBuffer(pyramid.Buffer, GraphResourceScope.GraphOnly);
            pyramid.Declare(graph, graph.Texture(PbrTargets.Depth), depthPyramid, RenderPassEvent.Opaque, PyramidOffset);
            graph.AddComputePass("GpuDriven.CullOcclusion", RenderPassEvent.Opaque, PyramidOffset + 1)
                .BindGroup(0, "PbrGpuCull", _cullGroup!,
                [
                    GraphBinding.Buffer(0, _uniforms, 0, (ulong)Unsafe.SizeOf<CullUniformsGpu>()),
                    GraphBinding.Buffer(1, _scene.InstanceBuffer, 0, _scene.InstanceBytes),
                    GraphBinding.Buffer(2, _scene.Tables.Buffer, 0, _scene.Tables.Bytes),
                    GraphBinding.TrackedBuffer(3, draws, 0, _scene.DrawBytes),
                    GraphBinding.TrackedBuffer(4, arguments, 0, argumentBytes, write: true),
                    GraphBinding.TrackedBuffer(5, visible, 0, visibleBytes, write: true),
                    GraphBinding.TrackedBuffer(6, lodStates, 0, _scene.LodStateBytes, write: true),
                    GraphBinding.TrackedBuffer(7, depthPyramid, 0, pyramid.Bytes),
                ])
                .Record(this, RecordOcclusion);
        }
        _scene.TryGetWorldBounds(out var worldMin, out var worldMax);
        frame.Blackboard.Publish(GpuDrivenFrameData.Key, new GpuDrivenFrameData(
            arguments, _arguments.Buffer, draws, _scene.DrawBuffer, _scene.DrawBytes, visible, _visible.Buffer, visibleBytes,
            _scene.InstanceBuffer, _scene.InstanceBytes, _scene.PreviousModelBuffer, _scene.PreviousModelBytes,
            lodStates, _scene.LodStateBytes, _scene.Tables, _scene.DrawOrder, groups, _scene.SlotCount, visibleCapacity, _scene.Frame,
            worldMin, worldMax, occlusion, _ctx.Renderer.SupportsMultiDrawIndirect));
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

    private void EnsurePipelines()
    {
        if (_reset.IsValid) return;
        var program = ShaderPrograms.Load("Shaders.gpuCull");
        ValidateLayout(program);
        _cullGroup = ShaderPrograms.FindGroup(program, 0);
        _uniforms = _ctx.Renderer.CreateBuffer(new BufferDesc("PbrGpuCullUniforms",
            (ulong)Unsafe.SizeOf<CullUniformsGpu>(), BufferUsage.Uniform | BufferUsage.CopyDst));
        _reset = _ctx.Renderer.CreateComputePipeline(program, "resetArguments");
        _cullCamera = _ctx.Renderer.CreateComputePipeline(program, "cullCamera");
        _cullOcclusion = _ctx.Renderer.CreateComputePipeline(program, "cullOcclusion");
        _pyramid = new GpuDepthPyramid(_ctx.Renderer);
    }

    private static void ValidateLayout(ShaderProgramDesc program)
    {
        var uniforms = default(CullUniformsGpu);
        ShaderMirror.Uniform(program, "cull", ref uniforms)
            .Field("viewProj", ref uniforms.ViewProj)
            .Field("counts", ref uniforms.Slots, trailingPadding: 12)
            .Field("tables", ref uniforms.Tables)
            .Field("lod", ref uniforms.Lod)
            .Field("flags", ref uniforms.FrustumCulling, trailingPadding: 12)
            .Field("screen", ref uniforms.Width, trailingPadding: 12)
            .End();
        ValidateInstances(program);
    }

    /// <summary>Checks the instance store's records against a cull program.</summary>
    /// <remarks>The packed tables have no reflected layout; <c>GpuTablesTests</c> decodes them on the GPU.</remarks>
    internal static void ValidateInstances(ShaderProgramDesc program)
    {
        var instance = default(GpuInstanceGpu);
        ShaderMirror.Storage(program, "instances", ref instance)
            .Field("mesh", ref instance.Mesh)
            .Field("flags", ref instance.Flags)
            .Field("lodBias", ref instance.LodBias)
            .Field("firstFrame", ref instance.FirstFrame)
            .End();
        UniformLayoutValidator.ValidateInstanceDraws(program, "instanceDraws");
    }

    private void EnsureOutputs(int records, int visibleSlots)
    {
        _arguments.Ensure(_ctx.Renderer, "PbrGpuArguments", (ulong)records * OcclusionCullingFeature.IndirectStride, BufferUsage.Indirect);
        _visible.Ensure(_ctx.Renderer, "PbrGpuVisible", (ulong)visibleSlots * sizeof(uint));
    }

    public void Dispose()
    {
        _scene.Dispose();
        _arguments.Dispose(_ctx.Renderer);
        _visible.Dispose(_ctx.Renderer);
        if (_reset.IsValid) _ctx.Renderer.DestroyComputePipeline(_reset);
        if (_cullCamera.IsValid) _ctx.Renderer.DestroyComputePipeline(_cullCamera);
        if (_cullOcclusion.IsValid) _ctx.Renderer.DestroyComputePipeline(_cullOcclusion);
        _pyramid?.Dispose();
        if (_uniforms.IsValid) _ctx.Renderer.DestroyBuffer(_uniforms);
    }
}
