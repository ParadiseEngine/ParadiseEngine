using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Sdf;

/// <summary>The shadow mask: before the scene pass of a scene with one to three shadowed lights, an
/// eye-depth pass marches every pixel's eye ray, and a pass at the resolution the scene's tracing
/// asks for (<see cref="SdfTracing.ShadowResolution"/>) takes, for each square of pixels, one
/// pixel's surface and marches there the soft shadows of the first three shadowed lights and the
/// ambient occlusion (<see cref="SdfTargets.MaskTerms"/>), with where that surface lies and faces
/// (<see cref="SdfTargets.MaskPoints"/>, <see cref="SdfTargets.MaskNormals"/>). The scene pass then
/// shades where the eye-depth pass hit, without marching, and blends the mask up for each pixel
/// instead of marching its shadows.</summary>
/// <remarks>
/// <para>A pixel takes, of the four texels around it, bilinearly weighted, those whose surface lies
/// on its own surface's tangent plane and faces its way, and of those for each shadow the texels
/// that marched it. A shadow or the occlusion none of them gives, at a silhouette, a crease or the
/// edge of what a light reaches, the pixel marches as it would without the mask, and so do the
/// shadows of every shadowed light past the third and everything a reflection lights.</para>
/// <para>What changes in the image: penumbrae and occlusion are those of the texels around a pixel,
/// a little softer, and a shadow's edge narrower than a texel can shift by a pixel. Choose
/// <see cref="SdfShadowResolution.Full"/>, or turn the feature (<see cref="SdfFeatures.ShadowMask"/>)
/// off, for a pixel's own. The scene pass runs programs of their own in the frames it runs (the
/// <c>*Masked</c> entry files), so a frame without it runs exactly the programs it always did.</para>
/// <para>The eye-depth pass is what lets the mask pay in grid scenes: marching their eye rays a
/// second time, at half resolution, cost more than the shadows it saved (#493).</para>
/// </remarks>
public sealed class SdfShadowMaskFeature : IRenderFeature
{
    private static readonly TextureFormat[] s_extraFormats = [SdfTargets.MaskPointsFormat, SdfTargets.MaskNormalsFormat];

    private readonly SdfContext _ctx;
    // For the list or hierarchy, the grid and the instanced grid, as SdfSceneData.ProgramVariant picks;
    // the eye-depth pass's grid programs once more for the frames the cone prepass ran in ([3], [4]).
    // Each built the first frame that runs it, as SdfSceneFeature builds its masked programs.
    private readonly Variant?[] _depth = new Variant?[5];
    private readonly Variant?[] _mask = new Variant?[3];
    private readonly GraphBinding[] _depthBindings = new GraphBinding[16];
    private readonly GraphBinding[] _maskBindings = new GraphBinding[16];
    private int _depthVariant;
    private int _maskVariant;
    private int _scale = 2;

    internal SdfShadowMaskFeature(SdfContext ctx)
    {
        _ctx = ctx;
        EnsureTargets();
    }

    /// <summary>The eye-depth pass's program of field variant <paramref name="variant"/>, for the
    /// frames the cone prepass ran in if <paramref name="cone"/>.</summary>
    private Variant Depth(int variant, bool cone)
    {
        var index = cone ? variant + 2 : variant;
        if (_depth[index] is { } built) return built;
        var program = SdfContext.LoadProgram("Shaders.sdfEyeDepth" + SdfSceneData.ProgramSuffix(variant) + (cone ? "Cone" : ""));
        SdfUniformLayout.ValidateShapes(program);
        if (cone) SdfUniformLayout.ValidateCone(program);
        return _depth[index] = new Variant(_ctx.Renderer.CreatePipeline(program, SdfTargets.EyeDepthFormat), SdfContext.FindGroup(program, 0));
    }

    /// <summary>The mask pass's program of field variant <paramref name="variant"/>.</summary>
    private Variant Mask(int variant)
    {
        if (_mask[variant] is { } built) return built;
        var program = SdfContext.LoadProgram("Shaders.sdfShadowMask" + SdfSceneData.ProgramSuffix(variant));
        SdfUniformLayout.ValidateShapes(program);
        return _mask[variant] = new Variant(_ctx.Renderer.CreatePipeline(program, SdfTargets.MaskTermsFormat, additionalColorFormats: s_extraFormats),
            SdfContext.FindGroup(program, 0));
    }

    public FeatureDefinition Definition => SdfFeatures.ShadowMask;
    public FrameRequirements Requires => FrameRequirements.None;

    /// <summary>Whether the last frame this feature ran in marched the mask.</summary>
    public bool Ran { get; private set; }

    /// <summary>The mask's size: the frame's divided by the side of the square of pixels each texel
    /// stands for, rounded up.</summary>
    public (uint Width, uint Height) Size => (((uint)_scale + _ctx.Width - 1) / (uint)_scale, ((uint)_scale + _ctx.Height - 1) / (uint)_scale);

    public void Resize(uint width, uint height) => EnsureTargets();

    public void OnEnabledChanged(bool enabled) => Ran = false;

    private void EnsureTargets()
    {
        var (width, height) = Size;
        _ctx.Targets.Ensure(SdfTargets.EyeDepth, _ctx.FrameTarget(SdfTargets.EyeDepthFormat));
        _ctx.Targets.Ensure(SdfTargets.MaskTerms, SdfContext.Target(width, height, SdfTargets.MaskTermsFormat));
        _ctx.Targets.Ensure(SdfTargets.MaskPoints, SdfContext.Target(width, height, SdfTargets.MaskPointsFormat));
        _ctx.Targets.Ensure(SdfTargets.MaskNormals, SdfContext.Target(width, height, SdfTargets.MaskNormalsFormat));
    }

    /// <summary>The shadowed lights whose shadows the mask holds, the first of the frame's in light order.</summary>
    public const int MaskedLights = 3;

    /// <summary>Below this many shapes a pixel marches its own shadows: they cost less than the
    /// mask's pass, about 0.15 ms at 1920x1080 (<c>shadow-s16</c>, <c>aa-torus</c>, frames under 1 ms).</summary>
    public const int MinShapes = 8;

    /// <summary>The side, in pixels, of the square each texel of the mask stands for.</summary>
    public static int Scale(SdfShadowResolution resolution) => resolution switch
    {
        SdfShadowResolution.Half => 2,
        SdfShadowResolution.Quarter => 4,
        _ => 1,
    };

    /// <summary>Whether the mask pays for <paramref name="scene"/>, packed in <paramref name="data"/>:
    /// its tracing asks for shadows below full resolution, it has at least <see cref="MinShapes"/>
    /// packed shapes or the grid serves it, and the mask holds every shadow it marches, of one to
    /// <see cref="MaskedLights"/> shadowed lights. With more shadowed lights the scene pass marched
    /// the rest at every pixel anyway, and the mask cost more than it saved (<c>lamps32</c>,
    /// <c>lamps128</c>); holding each texel's lights by index did not pay either (#493).</summary>
    private static bool Pays(SdfScene scene, SdfSceneData data)
    {
        if (Scale(scene.Tracing.ShadowResolution) < 2) return false;
        if (!data.UsesGrid && data.ShapeCount < MinShapes) return false;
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
        var scale = Scale(_ctx.Scene.Tracing.ShadowResolution);
        if (scale != _scale)
        {
            _scale = scale;
            EnsureTargets();
        }
        // Grid scenes fold the grid, so both passes come after its build.
        data.DeclareGridBuild(frame.Graph);

        var graph = frame.Graph;
        var variant = data.ProgramVariant;
        var coneStarts = default(GraphTexture);
        var cone = variant > 0 && frame.Blackboard.TryGet(SdfResults.ConeStarts, out coneStarts);
        _depthVariant = cone ? variant + 2 : variant;
        _maskVariant = variant;
        var eyeDepth = graph.Texture(SdfTargets.EyeDepth);
        var terms = graph.Texture(SdfTargets.MaskTerms);
        var points = graph.Texture(SdfTargets.MaskPoints);
        var normals = graph.Texture(SdfTargets.MaskNormals);
        Span<GraphBinding> offered =
        [
            GraphBinding.Buffer(0, data.FrameBuffer, 0, SdfSceneData.FrameBytes),
            GraphBinding.Buffer(1, data.ShapeBuffer, 0, data.ShapeBytes),
            GraphBinding.Buffer(7, data.LightBuffer, 0, data.LightBytes),
            GraphBinding.Buffer(8, data.HierarchyBuffer, 0, data.HierarchyBytes),
            GraphBinding.Buffer(9, data.GridBuffer, 0, data.GridBytes),
            GraphBinding.Buffer(11, data.InstanceBuffer, 0, data.InstanceBytes),
            GraphBinding.Buffer(12, data.GroupShapeBuffer, 0, data.GroupShapeBytes),
            // The cone's starts for the eye-depth pass that reads them, then the eye depth for the mask.
            cone ? GraphBinding.Texture(13, coneStarts) : GraphBinding.Texture(18, eyeDepth),
            GraphBinding.Buffer(14, _ctx.ConeUniforms, 0, SdfContext.ConeBytes),
        ];
        var depth = Depth(variant, cone);
        graph.AddRasterPass("Sdf.EyeDepth", RenderPassEvent.BeforeShadows, offset: 2)
            .Color(0, eyeDepth, LoadOp.Clear, clear: new ColorRgba(-1f, -1f, -1f, -1f))
            .BindGroup(0, "SdfEyeDepth", depth.Layout, SdfContext.Declared(depth.Layout, offered, _depthBindings))
            .Record(this, RecordDepth);
        offered[7] = GraphBinding.Texture(18, eyeDepth);
        var mask = Mask(variant);
        graph.AddRasterPass("Sdf.ShadowMask", RenderPassEvent.BeforeShadows, offset: 3)
            .Color(0, terms, LoadOp.Clear, clear: new ColorRgba(-1f, -1f, -1f, -1f))
            .Color(1, points, LoadOp.Clear, clear: default)
            .Color(2, normals, LoadOp.Clear, clear: default)
            .BindGroup(0, "SdfShadowMask", mask.Layout, SdfContext.Declared(mask.Layout, offered, _maskBindings))
            .Record(this, RecordMask);
        frame.Blackboard.Publish(SdfResults.EyeDepth, eyeDepth);
        frame.Blackboard.Publish(SdfResults.MaskTerms, terms);
        frame.Blackboard.Publish(SdfResults.MaskPoints, points);
        frame.Blackboard.Publish(SdfResults.MaskNormals, normals);
        Ran = true;
    }

    private static void RecordDepth(SdfShadowMaskFeature self, ref PassRecording pass, int _) =>
        SdfContext.DrawFullscreen(ref pass, self._depth[self._depthVariant]!.Pipeline);

    private static void RecordMask(SdfShadowMaskFeature self, ref PassRecording pass, int _) =>
        SdfContext.DrawFullscreen(ref pass, self._mask[self._maskVariant]!.Pipeline);

    public void Dispose()
    {
        foreach (var variant in (Variant?[])[.. _depth, .. _mask])
            if (variant is not null) _ctx.Renderer.DestroyPipeline(variant.Pipeline);
    }

    private sealed record Variant(PipelineHandle Pipeline, BindGroupLayoutDesc Layout);
}
