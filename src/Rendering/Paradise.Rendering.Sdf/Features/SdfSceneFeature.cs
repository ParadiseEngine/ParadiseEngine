using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Sdf;

/// <summary>Sphere-traces the scene's distance field into HDR color and device depth, and in frames
/// with probes but no reflections adds the probes' light in a pass of its own.</summary>
/// <remarks>Code that marches the field costs frame time even where a uniform switches it off.
/// The scene pass therefore has a program lit by the sky, one with traced reflections and one with
/// reflections and probes, and each frame runs the one it needs. A frame with probes and no
/// reflections runs the first, and the ambient pass recovers each hit from depth and adds the
/// difference the probes make to the sky's light: a program that looks probes up was measurably
/// slower at every pixel, whether or not it read one.</remarks>
public sealed class SdfSceneFeature : IRenderFeature
{
    private readonly SdfContext _ctx;
    private readonly Variant _scene;
    private readonly Variant _sceneReflections;
    private readonly Variant _sceneProbesReflections;
    private readonly Variant _ambient;

    internal SdfSceneFeature(SdfContext ctx)
    {
        _ctx = ctx;
        // Every program up front: a broken one fails construction rather than a frame, and the
        // first frame with probes or reflections does not stall on a pipeline build.
        _scene = CreateScene("Shaders.sdfScene", probes: false);
        _sceneReflections = CreateScene("Shaders.sdfSceneReflections", probes: false);
        _sceneProbesReflections = CreateScene("Shaders.sdfSceneProbesReflections", probes: true);
        var ambient = SdfContext.LoadProgram("Shaders.sdfAmbient");
        SdfUniformLayout.ValidateScene(ambient, probes: true);
        // Adds the difference the probes make to what the scene pass wrote.
        _ambient = new Variant(_ctx.Renderer.CreatePipeline(ambient, SdfTargets.HdrFormat, blend: BlendMode.Additive),
            SdfContext.FindGroup(ambient, 0));
    }

    private Variant CreateScene(string name, bool probes)
    {
        var program = SdfContext.LoadProgram(name);
        SdfUniformLayout.ValidateScene(program, probes);
        // Every fragment writes its own depth, including 1 for the sky, so nothing may be rejected.
        var pipeline = _ctx.Renderer.CreatePipeline(program, SdfTargets.HdrFormat,
            depthStencilFormat: SdfTargets.DepthFormat, depthWriteEnabled: true, depthCompare: CompareFunction.Always);
        return new Variant(pipeline, SdfContext.FindGroup(program, 0));
    }

    public FeatureDefinition Definition => SdfFeatures.Scene;
    public FrameRequirements Requires => FrameRequirements.None;

    /// <summary>Shapes traced by the last frame this feature ran in.</summary>
    public int ShapeCount { get; private set; }

    /// <summary>Lights shaded by the last frame this feature ran in.</summary>
    public int LightCount { get; private set; }

    /// <summary>Whether the last frame this feature ran in lit its ambient term from the probes.</summary>
    public bool UsedProbes { get; private set; }

    /// <summary>Whether the last frame this feature ran in could trace reflections.</summary>
    public bool UsedReflections { get; private set; }

    public void Resize(uint width, uint height)
    {
        _ctx.Targets.Ensure(SdfTargets.Hdr, _ctx.FrameTarget(SdfTargets.HdrFormat));
        _ctx.Targets.Ensure(SdfTargets.Depth, _ctx.FrameTarget(SdfTargets.DepthFormat));
    }

    public void OnEnabledChanged(bool enabled)
    {
        ShapeCount = 0;
        LightCount = 0;
        UsedProbes = false;
        UsedReflections = false;
    }

    public void Setup(in FrameContext frame)
    {
        var data = _ctx.SceneData;
        data.Upload(_ctx);
        ShapeCount = data.ShapeCount;
        LightCount = data.LightCount;
        UsedProbes = frame.Blackboard.TryGet(SdfResults.Probes, out var probes);
        UsedReflections = _ctx.Scene.Reflections.Enabled;

        var graph = frame.Graph;
        var hdr = graph.Texture(SdfTargets.Hdr);
        var depth = graph.Texture(SdfTargets.Depth);
        var frameUniforms = GraphBinding.Buffer(0, data.FrameBuffer, 0, SdfSceneData.FrameBytes);
        var shapes = GraphBinding.Buffer(1, data.ShapeBuffer, 0, SdfSceneData.ShapeBytes);
        var index = UsedReflections ? (UsedProbes ? 2 : 1) : 0;
        var scenePass = graph.AddRasterPass("Sdf.Scene", RenderPassEvent.Opaque)
            .Color(0, hdr, LoadOp.Clear, clear: new ColorRgba(0f, 0f, 0f, 1f))
            .Depth(depth, LoadOp.Clear, clear: 1f);
        var probeAtlas = UsedProbes ? GraphBinding.Texture(2, probes) : default;
        var probeUniforms = GraphBinding.Buffer(3, _ctx.GiUniforms, 0, SdfContext.GiBytes);
        if (index == 2)
            scenePass.BindGroup(0, "SdfSceneProbes", Scene(index).Layout, [frameUniforms, shapes, probeAtlas, probeUniforms]);
        else
            scenePass.BindGroup(0, "SdfScene", Scene(index).Layout, [frameUniforms, shapes]);
        scenePass.Record(this, RecordScene, index);

        if (UsedProbes && !UsedReflections)
        {
            graph.AddRasterPass("Sdf.Ambient", RenderPassEvent.Opaque, offset: 1)
                .Color(0, hdr, LoadOp.Load)
                .BindGroup(0, "SdfAmbient", _ambient.Layout,
                [
                    frameUniforms, shapes, probeAtlas, probeUniforms,
                    GraphBinding.Texture(4, depth),
                ])
                .Record(this, RecordAmbient);
        }
        frame.Blackboard.Publish(SdfResults.SceneColor, hdr);
    }

    private Variant Scene(int index) => index switch
    {
        0 => _scene,
        1 => _sceneReflections,
        _ => _sceneProbesReflections,
    };

    private static void RecordScene(SdfSceneFeature self, ref PassRecording pass, int index) =>
        SdfContext.DrawFullscreen(ref pass, self.Scene(index).Pipeline);

    private static void RecordAmbient(SdfSceneFeature self, ref PassRecording pass, int _) =>
        SdfContext.DrawFullscreen(ref pass, self._ambient.Pipeline);

    public void Dispose()
    {
        _ctx.Renderer.DestroyPipeline(_scene.Pipeline);
        _ctx.Renderer.DestroyPipeline(_sceneReflections.Pipeline);
        _ctx.Renderer.DestroyPipeline(_sceneProbesReflections.Pipeline);
        _ctx.Renderer.DestroyPipeline(_ambient.Pipeline);
    }

    private sealed record Variant(PipelineHandle Pipeline, BindGroupLayoutDesc Layout);
}
