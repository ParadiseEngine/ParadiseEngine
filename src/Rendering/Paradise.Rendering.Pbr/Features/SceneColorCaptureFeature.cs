using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Captures opaque scene color for screen-space refraction.</summary>
/// <remarks>SceneColorCapture requirements split opaque and blended rendering. Capture costs one
/// HDR blit and a color/depth reload per enabled frame.</remarks>
public sealed class SceneColorCaptureFeature : IRenderFeature, IEngineProgramUser
{
    private const string Program = "Shaders.blit";

    private readonly PbrContext _ctx;
    private PipelineHandle _pipeline;
    private BindGroupLayoutDesc? _groupLayout;
    private bool _enabled;

    internal SceneColorCaptureFeature(PbrContext ctx)
    {
        _ctx = ctx;
    }

    public FeatureDefinition Definition => PbrFeatures.SceneColorCapture;
    public FrameRequirements Requires => FrameRequirements.SceneColorCapture;

    /// <summary>The target exists exactly while the switch is on, and <see cref="ViewChanged"/>
    /// fires on the transition — which the PIPELINE delivers when it begins a frame, not when the
    /// switch was flipped. A host that turns capture on and wants to bind a material to
    /// <see cref="View"/> before the next frame calls <c>RenderPipeline.BeginFrame</c> in
    /// between; creating and destroying a target on whichever thread moved a switch is what that
    /// indirection buys away.</summary>
    public void OnEnabledChanged(bool enabled)
    {
        if (_enabled == enabled) return;
        _enabled = enabled;
        if (enabled)
        {
            EnsurePipeline();
            EnsureTarget();
        }
        else
        {
            _ctx.Targets.Release(PbrTargets.SceneColor);
        }
        // The disable path fires the event too — the view is INVALID inside the handler, and
        // any material still bound to the old view must unbind or repoint (a bind group
        // referencing the destroyed view is a Dawn validation error on its next SetBindGroup).
        ViewChanged?.Invoke();
    }

    /// <summary>Exposes target-sized opaque and sky HDR color with device depth in alpha.</summary>
    /// <remarks>Depth is reversed Z: 1 at the near plane, 0 at the far plane and sky, so nearer is
    /// greater. Use textureLoad for depth: filtered discontinuities invent nonexistent surfaces.
    /// FP16 alpha is a coarse depth signal; reject refracted samples nearer than the surface. The
    /// view is invalid when disabled and changes on resize; rebind custom material entries through
    /// ViewChanged.</remarks>
    public TextureViewHandle View =>
        _ctx.Targets.Contains(PbrTargets.SceneColor) ? _ctx.Targets.View(PbrTargets.SceneColor) : default;

    /// <summary>Raised when capture is enabled, resized or disabled.</summary>
    /// <remarks>The view is invalid in the disable handler; otherwise query the replacement view.</remarks>
    public event Action? ViewChanged;

    public void Resize(uint width, uint height)
    {
        if (!_enabled) return;
        EnsureTarget();
        ViewChanged?.Invoke();
    }

    void IEngineProgramUser.WarmUp() => EnsurePipeline();

    private void EnsurePipeline()
    {
        if (_pipeline.IsValid) return;
        // One-time: the blit program/pipeline survive capture toggles (pipelines are cheap to
        // keep, expensive to churn).
        var program = _ctx.Shaders.Load(Program);
        _groupLayout = ShaderPrograms.FindGroup(program, 0);
        _pipeline = _ctx.Renderer.CreatePipeline(program, PbrTargets.HdrFormat); // linear HDR, no depth
    }

    private void EnsureTarget()
    {
        _ctx.Targets.Ensure(PbrTargets.SceneColor, _ctx.RenderSizeTarget(PbrTargets.HdrFormat));
        // Public surface: a game's blend material samples it, so the graph must never cull its
        // producer on the grounds that no pass of its own reads it.
        _ctx.Targets.Export(PbrTargets.SceneColor);
    }

    public void Setup(in FrameContext frame)
    {
        var graph = frame.Graph;
        graph.AddRasterPass("SceneColor.Blit", RenderPassEvent.SceneColorCapture)
            .Color(0, graph.Texture(PbrTargets.SceneColor), LoadOp.Clear, clear: new ColorRgba(0f, 0f, 0f, 0f))
            .BindGroup(0, "PbrSceneBlitGroup", _groupLayout!,
            [
                GraphBinding.Texture(0, graph.Texture(PbrTargets.Hdr)),
                GraphBinding.Sampler(1, _ctx.LinearClampSampler),
                GraphBinding.Texture(2, graph.Texture(PbrTargets.Depth)),
            ])
            .Record(this, RecordBlit);
    }

    private static void RecordBlit(SceneColorCaptureFeature self, ref PassRecording pass, int _) =>
        Fullscreen.Record(ref pass, self._pipeline);

    void IEngineProgramUser.ProgramReplaced(string name, ShaderProgramDesc program)
    {
        if (name != Program || !_pipeline.IsValid) return;
        EnginePrograms.Swap(_ctx.Renderer, ref _pipeline, _ctx.Renderer.CreatePipeline(program, PbrTargets.HdrFormat));
    }

    public void Dispose()
    {
        _ctx.Targets.Release(PbrTargets.SceneColor);
        if (_pipeline.IsValid) _ctx.Renderer.DestroyPipeline(_pipeline);
    }
}
