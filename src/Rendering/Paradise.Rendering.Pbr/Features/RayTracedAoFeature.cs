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

    private readonly PbrContext _ctx;
    private ComputePipelineHandle _pipeline;
    private readonly BindGroupLayoutDesc _group0;
    private readonly BindGroupLayoutDesc _traceGroup;
    private ComputePipelineHandle _rayQueryPipeline;
    private readonly BindGroupLayoutDesc? _rayQueryGroup0;
    private readonly BindGroupLayoutDesc? _rayQueryTraceGroup;
    private bool _usesRayQueries;
    private readonly BufferHandle _uniformBuffer;
    // Which noise the frame's rays take; a dropped frame used none.
    private uint _frame;
    private bool _traced;
    private uint _targetWidth;
    private uint _targetHeight;
    private float _scale = 1f;

    internal RayTracedAoFeature(PbrContext ctx)
    {
        _ctx = ctx;
        var program = ctx.Shaders.Load(Program);
        TraceScene.ValidateLayout(program);
        ShaderStruct.VerifyUniform<RtaoUniformsGpu>(program, "rtao");
        _group0 = ShaderPrograms.FindGroup(program, 0);
        _traceGroup = ShaderPrograms.FindGroup(program, 1);
        if (ctx.Renderer.SupportsRayQuery)
        {
            var rayQuery = ctx.Shaders.Load(RayQueryProgram);
            ShaderStruct.VerifyUniform<RtaoUniformsGpu>(rayQuery, "rtao");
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
        _targetWidth = Math.Max(1, (uint)MathF.Ceiling(_ctx.RenderSize.Width * scale));
        _targetHeight = Math.Max(1, (uint)MathF.Ceiling(_ctx.RenderSize.Height * scale));
        _ctx.Targets.Ensure(PbrTargets.RayTracedAo, new TextureDesc(
            null, _targetWidth, _targetHeight, 1, 1, 1, TextureDimension.D2, TextureFormat.Rgba16Float,
            TextureUsage.StorageBinding | TextureUsage.TextureBinding));
    }

    public void Setup(in FrameContext frame)
    {
        _traced = false;
        var settings = _ctx.Scene.RayTracedAo;
        if (!settings.Enabled) return;
        if (!frame.Blackboard.TryGet(PbrResults.PrepassNormal, out var normal)
            || !frame.Blackboard.TryGet(PbrResults.PrepassDepth, out var depth))
            return;

        EnsureTarget(settings.ResolutionScale);
        var uniforms = new RtaoUniformsGpu
        {
            Params = new Vector4(Math.Clamp(settings.RaysPerPixel, 1, 64), MathF.Max(settings.MaxDistance, 1e-3f), _frame, settings.NormalBias),
            // xy: the AO target's size (the dispatch), zw: the pre-pass's size it reads from.
            Screen = new Vector4(_targetWidth, _targetHeight, _ctx.RenderSize.Width, _ctx.RenderSize.Height),
            InvViewProj = Matrix4x4.Invert(_ctx.ViewProjection, out var inv) ? inv : Matrix4x4.Identity,
        };
        _ctx.Renderer.UpdateBuffer<RtaoUniformsGpu>(_uniformBuffer, 0, MemoryMarshal.CreateReadOnlySpan(ref uniforms, 1));

        var output = frame.Graph.Texture(PbrTargets.RayTracedAo);
        _usesRayQueries = _rayQueryGroup0 is not null && _ctx.Trace.HasHardwareScene;
        EnsurePipeline(_usesRayQueries);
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
        _traced = true;
    }

    public void EndFrame(bool submitted)
    {
        if (_traced && submitted) _frame++;
    }

    private void EnsurePipeline(bool rayQueries)
    {
        ref var pipeline = ref (rayQueries ? ref _rayQueryPipeline : ref _pipeline);
        if (!pipeline.IsValid)
            pipeline = _ctx.Renderer.CreateComputePipeline(_ctx.Shaders.Load(rayQueries ? RayQueryProgram : Program));
    }

    void IEngineProgramUser.WarmUp() => EnsurePipeline(rayQueries: _rayQueryGroup0 is not null);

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
        if (name == Program && _pipeline.IsValid)
            EnginePrograms.Swap(renderer, ref _pipeline, renderer.CreateComputePipeline(program));
        else if (name == RayQueryProgram && _rayQueryPipeline.IsValid)
            EnginePrograms.Swap(renderer, ref _rayQueryPipeline, renderer.CreateComputePipeline(program));
    }

    public void Dispose()
    {
        if (_pipeline.IsValid) _ctx.Renderer.DestroyComputePipeline(_pipeline);
        if (_rayQueryPipeline.IsValid) _ctx.Renderer.DestroyComputePipeline(_rayQueryPipeline);
        _ctx.Renderer.DestroyBuffer(_uniformBuffer);
    }
}
