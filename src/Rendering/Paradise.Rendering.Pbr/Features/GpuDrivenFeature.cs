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
/// path in the same frame. A compute pass lists each instance in the groups of its level of detail,
/// once for the camera and once for the shadow casters.</remarks>
public sealed class GpuDrivenFeature : IRenderFeature
{
    [StructLayout(LayoutKind.Sequential)]
    private struct CullUniformsGpu
    {
        public Matrix4x4 ViewProj;
        public uint Slots;
        public uint Groups;
        public uint Views;
        public uint VisibleCapacity;
    }

    private readonly PbrContext _ctx;
    private readonly GpuScene _scene;
    private BindGroupLayoutDesc? _cullGroup;
    private ComputePipelineHandle _reset;
    private ComputePipelineHandle _cullCamera;
    private ComputePipelineHandle _cullShadows;
    private BufferHandle _uniforms;
    private CullUniformsGpu _cull;
    private GrowableBuffer _arguments;
    private GrowableBuffer _visible;
    private bool _wasActive;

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
        EnsurePipelines();
        _scene.Sync(_ctx.Frame.GpuInstances, _ctx.Materials);
        if (_scene.LiveCount == 0 || _scene.GroupCount == 0) return;
        Active = true;

        var views = GpuDrivenFrameData.ViewCount;
        var groups = _scene.GroupCount;
        var visibleCapacity = Math.Max(1, _scene.VisibleCapacity);
        EnsureOutputs(views * groups, views * visibleCapacity);
        _cull = new CullUniformsGpu
        {
            ViewProj = _ctx.ViewProjection,
            Slots = (uint)_scene.SlotCount,
            Groups = (uint)groups,
            Views = (uint)views,
            VisibleCapacity = (uint)visibleCapacity,
        };
        _ctx.Renderer.UpdateBuffer<CullUniformsGpu>(_uniforms, 0, MemoryMarshal.CreateReadOnlySpan(ref _cull, 1));

        var graph = frame.Graph;
        var arguments = graph.ImportBuffer(_arguments.Buffer, GraphResourceScope.GraphOnly);
        var visible = graph.ImportBuffer(_visible.Buffer, GraphResourceScope.GraphOnly);
        var draws = graph.ImportBuffer(_scene.DrawBuffer, GraphResourceScope.GraphOnly);
        var argumentBytes = (ulong)(views * groups) * OcclusionCullingFeature.IndirectStride;
        var visibleBytes = (ulong)(views * visibleCapacity) * sizeof(uint);
        graph.AddComputePass("GpuDriven.Cull", RenderPassEvent.BeforeShadows)
            .BindGroup(0, "PbrGpuCull", _cullGroup!,
            [
                GraphBinding.Buffer(0, _uniforms, 0, (ulong)Unsafe.SizeOf<CullUniformsGpu>()),
                GraphBinding.Buffer(1, _scene.InstanceBuffer, 0, _scene.InstanceBytes),
                GraphBinding.Buffer(2, _scene.MeshBuffer, 0, _scene.MeshBytes),
                GraphBinding.Buffer(3, _scene.LevelBuffer, 0, _scene.LevelBytes),
                GraphBinding.Buffer(4, _scene.LevelGroupBuffer, 0, _scene.LevelGroupBytes),
                GraphBinding.Buffer(5, _scene.GroupBuffer, 0, _scene.GroupBytes),
                GraphBinding.TrackedBuffer(6, draws, 0, _scene.DrawBytes, write: true),
                GraphBinding.TrackedBuffer(7, arguments, 0, argumentBytes, write: true),
                GraphBinding.TrackedBuffer(8, visible, 0, visibleBytes, write: true),
            ])
            .Record(this, RecordCull);
        _scene.TryGetWorldBounds(out var worldMin, out var worldMax);
        frame.Blackboard.Publish(GpuDrivenFrameData.Key, new GpuDrivenFrameData(
            arguments, _arguments.Buffer, draws, _scene.DrawBuffer, _scene.DrawBytes, visible, _visible.Buffer, visibleBytes,
            _scene.InstanceBuffer, _scene.InstanceBytes, _scene.PreviousModelBuffer, _scene.PreviousModelBytes,
            _scene.DrawOrder, groups, _scene.Frame, worldMin, worldMax));
    }

    private static void RecordCull(GpuDrivenFeature self, ref PassRecording pass, int _)
    {
        ref var encoder = ref pass.Encoder;
        pass.SetBindGroup(0);
        var cull = self._cull;
        encoder.SetComputePipeline(self._reset);
        encoder.Dispatch(new DispatchCommand((cull.Groups * cull.Views + 63) / 64, 1, 1));
        encoder.SetComputePipeline(self._cullCamera);
        encoder.Dispatch(new DispatchCommand((cull.Slots + 63) / 64, 1, 1));
        encoder.SetComputePipeline(self._cullShadows);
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
        _cullShadows = _ctx.Renderer.CreateComputePipeline(program, "cullShadows");
    }

    private static void ValidateLayout(ShaderProgramDesc program)
    {
        var uniforms = default(CullUniformsGpu);
        ShaderMirror.Uniform(program, "cull", ref uniforms)
            .Field("viewProj", ref uniforms.ViewProj)
            .Field("counts", ref uniforms.Slots, trailingPadding: 12)
            .End();
        var instance = default(GpuInstanceGpu);
        ShaderMirror.Storage(program, "instances", ref instance)
            .Field("mesh", ref instance.Mesh)
            .Field("flags", ref instance.Flags)
            .Field("levels", ref instance.Levels)
            .Field("firstFrame", ref instance.FirstFrame)
            .End();
        var mesh = default(GpuMeshGpu);
        ShaderMirror.Storage(program, "meshes", ref mesh)
            .Field("firstLevel", ref mesh.FirstLevel)
            .Field("levelCount", ref mesh.LevelCount)
            .Padding("padding0")
            .Padding("padding1")
            .Field("boundsMin", ref mesh.BoundsMin)
            .Field("boundsMax", ref mesh.BoundsMax)
            .End();
        var level = default(GpuLevelGpu);
        ShaderMirror.Storage(program, "levels", ref level)
            .Field("firstGroup", ref level.FirstGroup)
            .Field("mirroredFirstGroup", ref level.MirroredFirstGroup)
            .Field("groupCount", ref level.GroupCount)
            .Field("screenSize", ref level.ScreenSize)
            .End();
        var group = default(GpuGroupGpu);
        ShaderMirror.Storage(program, "groups", ref group)
            .Field("indexCount", ref group.IndexCount)
            .Field("firstIndex", ref group.FirstIndex)
            .Field("baseVertex", ref group.BaseVertex)
            .Field("visibleOffset", ref group.VisibleOffset)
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
        if (_cullShadows.IsValid) _ctx.Renderer.DestroyComputePipeline(_cullShadows);
        if (_uniforms.IsValid) _ctx.Renderer.DestroyBuffer(_uniforms);
    }
}
