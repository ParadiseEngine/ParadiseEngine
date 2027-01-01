using System.Numerics;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Takes the scene's color from the render size to the output size, in frames where the two differ.</summary>
/// <remarks>The one place the sizes meet: features before it in setup order work at the render size, it and those after it at the
/// output size. Switched off, the scene is drawn at the output size whatever <see cref="PbrUpscaling.Scale"/> says.</remarks>
public sealed class UpscalingFeature : IRenderFeature, IEngineProgramUser
{
    private readonly PbrContext _ctx;
    private readonly IUpscaler _upscaler;

    internal UpscalingFeature(PbrContext ctx)
    {
        _ctx = ctx;
        _upscaler = new PlainStretch(ctx);
    }

    public FeatureDefinition Definition => PbrFeatures.Upscaling;
    public FrameRequirements Requires => FrameRequirements.None;

    public void Resize(uint width, uint height)
    {
        if (_ctx.RenderSize == _ctx.OutputSize) _upscaler.Release();
    }

    public void OnEnabledChanged(bool enabled)
    {
        if (!enabled) _upscaler.Release();
    }

    public void Setup(in FrameContext frame)
    {
        if (_ctx.RenderSize == _ctx.OutputSize || !frame.Blackboard.TryGet(PbrResults.SceneColor, out var source)) return;
        var jitter = _ctx.ProjectionJitterUv * new Vector2(_ctx.RenderSize.Width, _ctx.RenderSize.Height);
        var inputs = new UpscalingInputs(source, frame.Graph.Texture(PbrTargets.Depth),
            frame.Blackboard.GetOrDefault(PbrResults.MotionVectors, default), jitter, _ctx.RenderSize, _ctx.OutputSize);
        frame.Blackboard.Advance(PbrResults.SceneColor, source, _upscaler.AddPasses(frame, inputs));
    }

    void IEngineProgramUser.WarmUp() => _upscaler.WarmUp();

    void IEngineProgramUser.ProgramReplaced(string name, ShaderProgramDesc program) => _upscaler.ProgramReplaced(name, program);

    public void Dispose() => _upscaler.Dispose();
}
