using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Computes ambient occlusion from hemisphere rays against the scene BVH.</summary>
/// <remarks>Requires opaque geometry and the depth/normal prepass, then publishes RayTracedAo;
/// disabled frames declare no pass. Where the backend has ray queries the same rays are traced
/// against hardware acceleration structures instead of the compute tracer's BVH.</remarks>
public sealed class RayTracedAoFeature : IRenderFeature, IEngineProgramUser
{
    private const string Program = "Shaders.rtao";
    private const string RayQueryProgram = "Shaders.rtaoRayQuery";

    [StructLayout(LayoutKind.Sequential, Size = 96)]
    private struct RtaoUniformsGpu
    {
        public Vector4 Params;
        public Vector4 Screen;
        public Matrix4x4 InvViewProj;
    }

    private readonly PbrContext _ctx;
    private ComputePipelineHandle _pipeline;
    private readonly BindGroupLayoutDesc _group0;
    private readonly BindGroupLayoutDesc _traceGroup;
    private ComputePipelineHandle _rayQueryPipeline;
    private readonly BindGroupLayoutDesc? _rayQueryGroup0;
    private readonly BindGroupLayoutDesc? _rayQueryTraceGroup;
    private bool _usesRayQueries;
    private readonly BufferHandle _uniformBuffer;
    private uint _frame;
    private uint _targetWidth;
    private uint _targetHeight;
    private float _scale = 1f;

    internal RayTracedAoFeature(PbrContext ctx)
    {
        _ctx = ctx;
        var program = ctx.Shaders.Load(Program);
        TraceScene.ValidateLayout(program);
        var uniforms = default(RtaoUniformsGpu);
        ShaderMirror.Uniform(program, "rtao", ref uniforms)
            .Field("params", ref uniforms.Params)
            .Field("screen", ref uniforms.Screen)
            .Field("invViewProj", ref uniforms.InvViewProj)
            .End();
        _pipeline = ctx.Renderer.CreateComputePipeline(program);
        _group0 = ShaderPrograms.FindGroup(program, 0);
        _traceGroup = ShaderPrograms.FindGroup(program, 1);
        if (ctx.Renderer.SupportsRayQuery)
        {
            var rayQuery = ctx.Shaders.Load(RayQueryProgram);
            var mirrored = default(RtaoUniformsGpu);
            ShaderMirror.Uniform(rayQuery, "rtao", ref mirrored)
                .Field("params", ref mirrored.Params)
                .Field("screen", ref mirrored.Screen)
                .Field("invViewProj", ref mirrored.InvViewProj)
                .End();
            _rayQueryPipeline = ctx.Renderer.CreateComputePipeline(rayQuery);
            _rayQueryGroup0 = ShaderPrograms.FindGroup(rayQuery, 0);
            _rayQueryTraceGroup = ShaderPrograms.FindGroup(rayQuery, 1);
        }
        _uniformBuffer = ctx.Renderer.CreateBuffer(new BufferDesc(
            "PbrRtaoUniforms", (ulong)Unsafe.SizeOf<RtaoUniformsGpu>(), BufferUsage.Uniform | BufferUsage.CopyDst));
        EnsureTarget(1f);
    }

    public FeatureDefinition Definition => PbrFeatures.RayTracedAo;
    public FrameRequirements Requires =>
        _ctx.Scene.RayTracedAo.Enabled ? FrameRequirements.DepthNormalPrepass : FrameRequirements.None;

    public void Resize(uint width, uint height) => EnsureTarget(_scale);

    private void EnsureTarget(float scale)
    {
        _scale = Math.Clamp(scale, 0.1f, 1f);
        scale = _scale;
        _targetWidth = Math.Max(1, (uint)MathF.Ceiling(_ctx.Width * scale));
        _targetHeight = Math.Max(1, (uint)MathF.Ceiling(_ctx.Height * scale));
        _ctx.Targets.Ensure(PbrTargets.RayTracedAo, new TextureDesc(
            null, _targetWidth, _targetHeight, 1, 1, 1, TextureDimension.D2, TextureFormat.Rgba16Float,
            TextureUsage.StorageBinding | TextureUsage.TextureBinding));
    }

    public void Setup(in FrameContext frame)
    {
        var settings = _ctx.Scene.RayTracedAo;
        if (!settings.Enabled) return;
        if (!frame.Blackboard.TryGet(PbrResults.PrepassNormal, out var normal)
            || !frame.Blackboard.TryGet(PbrResults.PrepassDepth, out var depth))
            return;

        EnsureTarget(settings.ResolutionScale);
        var uniforms = new RtaoUniformsGpu
        {
            Params = new Vector4(Math.Clamp(settings.RaysPerPixel, 1, 64), MathF.Max(settings.MaxDistance, 1e-3f), _frame++, settings.NormalBias),
            // xy: the AO target's size (the dispatch), zw: the pre-pass's size it reads from.
            Screen = new Vector4(_targetWidth, _targetHeight, _ctx.Width, _ctx.Height),
            InvViewProj = Matrix4x4.Invert(_ctx.ViewProjection, out var inv) ? inv : Matrix4x4.Identity,
        };
        _ctx.Renderer.UpdateBuffer<RtaoUniformsGpu>(_uniformBuffer, 0, MemoryMarshal.CreateReadOnlySpan(ref uniforms, 1));

        var output = frame.Graph.Texture(PbrTargets.RayTracedAo);
        _usesRayQueries = _rayQueryPipeline.IsValid && _ctx.Trace.HasHardwareScene;
        frame.Graph.AddComputePass("Rtao.Trace", RenderPassEvent.AfterPrepass)
            .BindGroup(0, "PbrRtaoGroup", _usesRayQueries ? _rayQueryGroup0! : _group0,
            [
                GraphBinding.Buffer(0, _uniformBuffer, 0, (ulong)Unsafe.SizeOf<RtaoUniformsGpu>()),
                GraphBinding.Texture(1, normal),
                GraphBinding.Texture(2, depth),
                GraphBinding.StorageTexture(3, output),
            ])
            .BindGroup(1, "PbrRtaoTraceGroup", _usesRayQueries ? _rayQueryTraceGroup! : _traceGroup,
                _usesRayQueries ? _ctx.Trace.HardwareBindings() : _ctx.Trace.Bindings())
            .Record(this, Record);
        frame.Blackboard.Publish(PbrResults.RayTracedAo, output);
    }

    private static void Record(RayTracedAoFeature self, ref PassRecording pass, int _)
    {
        pass.Encoder.SetComputePipeline(self._usesRayQueries ? self._rayQueryPipeline : self._pipeline);
        pass.SetBindGroup(0);
        pass.SetBindGroup(1);
        pass.Encoder.Dispatch(new DispatchCommand((self._targetWidth + 7) / 8, (self._targetHeight + 7) / 8, 1));
    }

    void IEngineProgramUser.ProgramReplaced(string name, ShaderProgramDesc program)
    {
        var renderer = _ctx.Renderer;
        if (name == Program)
        {
            renderer.DestroyComputePipeline(_pipeline);
            _pipeline = renderer.CreateComputePipeline(program);
        }
        else if (name == RayQueryProgram && _rayQueryPipeline.IsValid)
        {
            renderer.DestroyComputePipeline(_rayQueryPipeline);
            _rayQueryPipeline = renderer.CreateComputePipeline(program);
        }
    }

    public void Dispose()
    {
        _ctx.Renderer.DestroyComputePipeline(_pipeline);
        if (_rayQueryPipeline.IsValid) _ctx.Renderer.DestroyComputePipeline(_rayQueryPipeline);
        _ctx.Renderer.DestroyBuffer(_uniformBuffer);
    }
}
