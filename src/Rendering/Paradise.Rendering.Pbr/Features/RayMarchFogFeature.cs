using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Integrates fog by marching every pixel's ray to the surface it sees, for scenes whose
/// <see cref="PbrFog.Integration"/> is <see cref="PbrFogIntegration.RayMarch"/>.</summary>
/// <remarks>Exact box clipping and per-pixel shadows, at a cost that grows with resolution. Shares
/// the <c>rendering.fog</c> switch with <see cref="FroxelFogFeature"/>.</remarks>
public sealed class RayMarchFogFeature : IRenderFeature, IEngineProgramUser
{
    private const string Program = "Shaders.fog";

    private readonly PbrContext _ctx;
    private readonly FogMedium _medium;
    private PipelineHandle _pipeline;
    private BindGroupLayoutDesc? _layout;
    private BindGroupLayoutDesc? _lightingLayout;

    internal RayMarchFogFeature(PbrContext ctx)
    {
        _ctx = ctx;
        _medium = new FogMedium(ctx);
    }

    public FeatureDefinition Definition => PbrFeatures.Fog;
    public FrameRequirements Requires => FrameRequirements.None;

    /// <summary>The local volumes this frame's march clips against.</summary>
    public int VolumeCount => _medium.VolumeCount;

    public void Resize(uint width, uint height)
    {
        if (_pipeline.IsValid) _ctx.Targets.Ensure(PbrTargets.FogColor, _ctx.RenderSizeTarget(PbrTargets.HdrFormat));
    }

    public void OnEnabledChanged(bool enabled) => _medium.Reset();

    public void PrepareFrame() => _medium.Prepare(PbrFogIntegration.RayMarch);

    public void Setup(in FrameContext frame)
    {
        if (!_medium.TryBegin(frame, PbrFogIntegration.RayMarch, out var inputs)) return;
        EnsureResources();
        _medium.Upload(_medium.Uniforms(inputs));
        var graph = frame.Graph;
        var output = graph.Texture(PbrTargets.FogColor);
        graph.AddRasterPass("Fog.Integrate", RenderPassEvent.AfterTransparent, 50)
            .Color(0, output, LoadOp.Clear, clear: new ColorRgba(0, 0, 0, 0))
            .BindGroup(0, "PbrFog", _layout!,
            [
                GraphBinding.Texture(0, inputs.Source),
                GraphBinding.Sampler(1, _ctx.LinearClampSampler),
                GraphBinding.Texture(2, graph.Texture(PbrTargets.Depth)),
                _medium.UniformBinding(3),
                _medium.VolumeBinding(4),
            ])
            .BindGroup(1, "PbrFogLighting", _lightingLayout!, _medium.LightingBindings(inputs))
            .Record(this, Record);
        frame.Blackboard.Advance(PbrResults.SceneColor, inputs.Source, output);
    }

    void IEngineProgramUser.WarmUp() => EnsureResources();

    private void EnsureResources()
    {
        if (_pipeline.IsValid) return;
        var program = FogMedium.Load(_ctx.Shaders, Program, volumes: true);
        _layout = ShaderPrograms.FindGroup(program, 0);
        _lightingLayout = ShaderPrograms.FindGroup(program, 1);
        _pipeline = _ctx.Renderer.CreatePipeline(program, PbrTargets.HdrFormat);
    }

    private static void Record(RayMarchFogFeature self, ref PassRecording pass, int _)
    {
        pass.Encoder.SetPipeline(self._pipeline);
        pass.SetBindGroup(0);
        pass.SetBindGroup(1);
        pass.Encoder.Draw(new DrawCommand(3, 1, 0, 0));
    }

    /// <summary>Destroys the pipeline, which the next frame that draws fog builds from the replacement.</summary>
    void IEngineProgramUser.ProgramReplaced(string name, ShaderProgramDesc program)
    {
        if (name == Program) DestroyPipeline();
    }

    private void DestroyPipeline()
    {
        if (_pipeline.IsValid) _ctx.Renderer.DestroyPipeline(_pipeline);
        _pipeline = default;
    }

    public void Dispose()
    {
        DestroyPipeline();
        _medium.Dispose();
    }
}
