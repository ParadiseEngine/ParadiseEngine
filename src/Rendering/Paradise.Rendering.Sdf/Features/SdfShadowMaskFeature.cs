using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Sdf;

/// <summary>The shadow mask: before the scene pass of a scene the grid does not serve, with one to
/// three shadowed lights, a pass at half the frame's resolution traces each texel's eye ray, through the
/// middle of its 2x2 pixels, and at the surface it hits marches the soft shadows of the first three
/// shadowed lights and the ambient occlusion (<see cref="SdfTargets.MaskTerms"/>), with where that
/// surface lies and faces (<see cref="SdfTargets.MaskPoints"/>, <see cref="SdfTargets.MaskNormals"/>).
/// The scene pass then blends them up for each pixel instead of marching its own.</summary>
/// <remarks>
/// <para>A pixel takes, of the four texels around it, bilinearly weighted, those whose surface lies
/// on its own surface's tangent plane and faces its way, and of those for each shadow the texels
/// that marched it. A shadow or the occlusion none of them gives, at a silhouette, a crease or the
/// edge of what a light reaches, the pixel marches as it would without the mask, and so do the
/// shadows of every shadowed light past the third and everything a reflection lights.</para>
/// <para>What changes in the image: penumbrae and occlusion are those of the texels around a pixel,
/// a little softer, and a shadow's edge narrower than a texel can shift by a pixel. Turn the
/// feature (<see cref="SdfFeatures.ShadowMask"/>) off for a pixel's own. The scene pass runs
/// programs of their own in the frames it runs (the <c>*Masked</c> entry files), so a frame
/// without it runs exactly the programs it always did.</para>
/// <para>Grid scenes never run it: their eye rays, marched again at half resolution, cost more than
/// the shadows the mask saved them.</para>
/// </remarks>
public sealed class SdfShadowMaskFeature : IRenderFeature
{
    private static readonly TextureFormat[] s_extraFormats = [SdfTargets.MaskPointsFormat, SdfTargets.MaskNormalsFormat];

    private readonly SdfContext _ctx;
    private readonly PipelineHandle _pipeline;
    private readonly BindGroupLayoutDesc _layout;
    private readonly GraphBinding[] _bindings = new GraphBinding[16];

    internal SdfShadowMaskFeature(SdfContext ctx)
    {
        _ctx = ctx;
        var program = SdfContext.LoadProgram("Shaders.sdfShadowMask");
        SdfUniformLayout.ValidateShapes(program);
        _layout = SdfContext.FindGroup(program, 0);
        _pipeline = ctx.Renderer.CreatePipeline(program, SdfTargets.MaskTermsFormat, additionalColorFormats: s_extraFormats);
        EnsureTargets();
    }

    public FeatureDefinition Definition => SdfFeatures.ShadowMask;
    public FrameRequirements Requires => FrameRequirements.None;

    /// <summary>Whether the last frame this feature ran in marched the mask.</summary>
    public bool Ran { get; private set; }

    /// <summary>The mask's size: half the frame's, rounded up.</summary>
    public (uint Width, uint Height) Size => ((_ctx.Width + 1) / 2, (_ctx.Height + 1) / 2);

    public void Resize(uint width, uint height) => EnsureTargets();

    public void OnEnabledChanged(bool enabled) => Ran = false;

    private void EnsureTargets()
    {
        var (width, height) = Size;
        _ctx.Targets.Ensure(SdfTargets.MaskTerms, SdfContext.Target(width, height, SdfTargets.MaskTermsFormat));
        _ctx.Targets.Ensure(SdfTargets.MaskPoints, SdfContext.Target(width, height, SdfTargets.MaskPointsFormat));
        _ctx.Targets.Ensure(SdfTargets.MaskNormals, SdfContext.Target(width, height, SdfTargets.MaskNormalsFormat));
    }

    /// <summary>The shadowed lights whose shadows the mask holds, the first of the frame's in light order.</summary>
    public const int MaskedLights = 3;

    /// <summary>Below this many shapes a pixel marches its own shadows: they cost less than the
    /// mask's pass, about 0.15 ms at 1920x1080 (<c>shadow-s16</c>, <c>aa-torus</c>, frames under 1 ms).</summary>
    public const int MinShapes = 8;

    /// <summary>Whether the mask pays for <paramref name="scene"/>, packed in <paramref name="data"/>:
    /// the grid does not serve it, it has at least <see cref="MinShapes"/> packed shapes, the counts
    /// the grid's own choice reads, and the mask holds every shadow it marches, of one to
    /// <see cref="MaskedLights"/> shadowed lights. With more shadowed lights the scene pass marched
    /// the rest at every pixel anyway, and the mask cost more than it saved (<c>lamps32</c>,
    /// <c>lamps128</c>).</summary>
    private static bool Pays(SdfScene scene, SdfSceneData data)
    {
        if (data.UsesGrid || data.ShapeCount < MinShapes) return false;
        if (!scene.Tracing.Shadows || !(scene.Tracing.ShadowSharpness > 0f)) return false;
        var shadowed = 0;
        foreach (var light in scene.Lights)
            if (light.CastsShadows) shadowed++;
        return shadowed is > 0 and <= MaskedLights;
    }

    public void Setup(in FrameContext frame)
    {
        Ran = false;
        var data = _ctx.SceneData;
        data.Upload(_ctx);
        if (!Pays(_ctx.Scene, data)) return;

        var graph = frame.Graph;
        var terms = graph.Texture(SdfTargets.MaskTerms);
        var points = graph.Texture(SdfTargets.MaskPoints);
        var normals = graph.Texture(SdfTargets.MaskNormals);
        // Before the scene pass, which reads it.
        graph.AddRasterPass("Sdf.ShadowMask", RenderPassEvent.BeforeShadows, offset: 2)
            .Color(0, terms, LoadOp.Clear, clear: new ColorRgba(-1f, -1f, -1f, -1f))
            .Color(1, points, LoadOp.Clear, clear: default)
            .Color(2, normals, LoadOp.Clear, clear: default)
            .BindGroup(0, "SdfShadowMask", _layout, SdfContext.Declared(_layout,
            [
                GraphBinding.Buffer(0, data.FrameBuffer, 0, SdfSceneData.FrameBytes),
                GraphBinding.Buffer(1, data.ShapeBuffer, 0, data.ShapeBytes),
                GraphBinding.Buffer(7, data.LightBuffer, 0, data.LightBytes),
                GraphBinding.Buffer(8, data.HierarchyBuffer, 0, data.HierarchyBytes),
            ], _bindings))
            .Record(this, Record);
        frame.Blackboard.Publish(SdfResults.MaskTerms, terms);
        frame.Blackboard.Publish(SdfResults.MaskPoints, points);
        frame.Blackboard.Publish(SdfResults.MaskNormals, normals);
        Ran = true;
    }

    private static void Record(SdfShadowMaskFeature self, ref PassRecording pass, int _) =>
        SdfContext.DrawFullscreen(ref pass, self._pipeline);

    public void Dispose() => _ctx.Renderer.DestroyPipeline(_pipeline);
}
