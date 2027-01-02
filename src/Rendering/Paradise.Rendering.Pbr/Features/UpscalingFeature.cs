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
    private readonly IUpscaler _stretch;
    private readonly IUpscaler _temporal;
    private IUpscaler? _recorded;
    private PbrScene? _scene;
    private TaaSettings _settings;
    private ulong _version;
    private uint _sample;
    private bool _historyValid;

    internal UpscalingFeature(PbrContext ctx)
    {
        _ctx = ctx;
        _stretch = new PlainStretch(ctx);
        _temporal = new TemporalUpscaler(ctx);
    }

    public FeatureDefinition Definition => PbrFeatures.Upscaling;
    public FrameRequirements Requires => _ctx.TemporalUpscaling ? FrameRequirements.MotionVectors : FrameRequirements.None;

    /// <summary>Whether the last frame was upscaled with what the frames before it had gathered.</summary>
    public bool HistoryReady { get; private set; }

    /// <summary>The last frame's camera offset in pixels of the render size, from the top left; zero for a plain stretch.</summary>
    public Vector2 JitterPixels { get; private set; }

    /// <summary>Discards what earlier frames gathered and restarts the jitter on the next frame.</summary>
    public void ResetHistory()
    {
        _historyValid = false;
        HistoryReady = false;
        _sample = 0;
        JitterPixels = Vector2.Zero;
    }

    public void Resize(uint width, uint height)
    {
        ResetHistory();
        if (_ctx.RenderSize == _ctx.OutputSize) Release();
    }

    public void OnEnabledChanged(bool enabled)
    {
        ResetHistory();
        if (!enabled) Release();
    }

    public void PrepareFrame()
    {
        if (!_ctx.TemporalUpscaling)
        {
            ResetHistory();
            return;
        }
        var scene = _ctx.Scene;
        // The upscaler reads neither: it takes temporal antialiasing's place on or off, and needs every position of its jitter.
        var settings = TaaSettings.Of(scene.Taa) with { Enabled = true, JitterScale = 1f };
        if (!ReferenceEquals(_scene, scene) || _version != scene.TemporalHistoryVersion || _settings != settings) ResetHistory();
        _scene = scene;
        _version = scene.TemporalHistoryVersion;
        _settings = settings;
        var size = _ctx.RenderSize;
        JitterPixels = AntiAliasingMath.Jitter(_sample, AntiAliasingMath.SampleCountFor(size, _ctx.OutputSize));
        _ctx.TemporalSample = _sample + 1;
        _ctx.SetProjection(AntiAliasingMath.JitterProjection(_ctx.Projection, JitterPixels, size.Width, size.Height),
            JitterPixels / new Vector2(size.Width, size.Height));
    }

    public void Setup(in FrameContext frame)
    {
        _recorded = null;
        if (_ctx.RenderSize == _ctx.OutputSize || !frame.Blackboard.TryGet(PbrResults.SceneColor, out var source))
        {
            ResetHistory();
            return;
        }
        var moves = frame.Blackboard.TryGet(PbrResults.MotionVectors, out var motion);
        var temporal = moves && _ctx.TemporalUpscaling;
        if (!temporal) ResetHistory();
        // The motion producer can be reset by itself, for a cut that the scene's version does not tell. The jitter goes on.
        _historyValid &= frame.Blackboard.GetOrDefault(MotionFrameData.Key, default).HistoryReady;
        HistoryReady = _historyValid;
        var jitter = _ctx.ProjectionJitterUv * new Vector2(_ctx.RenderSize.Width, _ctx.RenderSize.Height);
        var inputs = new UpscalingInputs(source, frame.Graph.Texture(PbrTargets.Depth), motion,
            moves ? frame.Graph.Texture(PbrTargets.MotionDepth) : default, jitter, _historyValid, _ctx.RenderSize, _ctx.OutputSize,
            frame.Blackboard.TryGet(SurfaceHistoryFrameData.Key, out var surfaces) ? surfaces : null);
        (_recorded, var other) = temporal ? (_temporal, _stretch) : (_stretch, _temporal);
        other.Release();
        frame.Blackboard.Advance(PbrResults.SceneColor, source, _recorded.AddPasses(frame, inputs));
    }

    /// <summary>A dropped frame wrote no history and used no sample.</summary>
    public void EndFrame(bool submitted)
    {
        if (!submitted || _recorded is null) return;
        _recorded.FrameSubmitted();
        if (_recorded != _temporal) return;
        _historyValid = true;
        _sample = (_sample + 1) % AntiAliasingMath.SampleCountFor(_ctx.RenderSize, _ctx.OutputSize);
    }

    private void Release()
    {
        _stretch.Release();
        _temporal.Release();
    }

    void IEngineProgramUser.WarmUp()
    {
        _stretch.WarmUp();
        _temporal.WarmUp();
    }

    void IEngineProgramUser.ProgramReplaced(string name, ShaderProgramDesc program)
    {
        _stretch.ProgramReplaced(name, program);
        _temporal.ProgramReplaced(name, program);
    }

    public void Dispose()
    {
        _stretch.Dispose();
        _temporal.Dispose();
    }
}
