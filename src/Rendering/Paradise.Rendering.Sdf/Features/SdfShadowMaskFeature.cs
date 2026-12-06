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

    // MEASUREMENT (#493): SDF_MEASURE_SPLIT=split splits a grid scene's scene pass into an eye-depth
    // pass and a pass that shades from it; =mask also runs the half-resolution mask from that depth.
    internal static readonly string? SplitMode = Environment.GetEnvironmentVariable("SDF_MEASURE_SPLIT");
    internal const string EyeDepthTarget = "SdfMeasureEyeDepth";
    internal const string EyeDepthResult = "Sdf.MeasureEyeDepth";
    private readonly PipelineHandle[] _depthPipelines = new PipelineHandle[6];
    private readonly BindGroupLayoutDesc[] _depthLayouts = new BindGroupLayoutDesc[6];
    // [0] the scenes the grid does not serve, [1] grid, [2] instanced grid; [3] [0] by light (SDF_MEASURE_MASKIDS=4).
    private readonly PipelineHandle[] _gridMaskPipelines = new PipelineHandle[4];
    private readonly BindGroupLayoutDesc[] _gridMaskLayouts = new BindGroupLayoutDesc[4];
    private readonly GraphBinding[] _depthBindings = new GraphBinding[16];
    private int _depthIndex;
    private int _gridMaskIndex;

    private void EnsureSplitPrograms()
    {
        if (_gridMaskPipelines[1].IsValid) return;
        var plain = SdfContext.LoadProgram("Shaders.sdfShadowMaskFromDepth");
        _gridMaskLayouts[0] = SdfContext.FindGroup(plain, 0);
        _gridMaskPipelines[0] = _ctx.Renderer.CreatePipeline(plain, SdfTargets.MaskTermsFormat, additionalColorFormats: s_extraFormats);
        var byLight = SdfContext.LoadProgram("Shaders.sdfShadowMaskFromDepthIds");
        _gridMaskLayouts[3] = SdfContext.FindGroup(byLight, 0);
        _gridMaskPipelines[3] = _ctx.Renderer.CreatePipeline(byLight, SdfTargets.MaskTermsFormat, additionalColorFormats: s_idFormats4);
        var eye = SdfContext.LoadProgram("Shaders.sdfEyeDepth");
        _depthLayouts[0] = SdfContext.FindGroup(eye, 0);
        _depthPipelines[0] = _ctx.Renderer.CreatePipeline(eye, TextureFormat.R32Float);
        for (var variant = 1; variant < 3; variant++)
        {
            var suffix = SdfSceneData.ProgramSuffix(variant);
            for (var cone = 0; cone < 2; cone++)
            {
                var program = SdfContext.LoadProgram("Shaders.sdfEyeDepth" + suffix + (cone == 1 ? "Cone" : ""));
                _depthLayouts[2 * variant + cone] = SdfContext.FindGroup(program, 0);
                _depthPipelines[2 * variant + cone] = _ctx.Renderer.CreatePipeline(program, TextureFormat.R32Float);
            }
            var mask = SdfContext.LoadProgram("Shaders.sdfShadowMask" + suffix);
            _gridMaskLayouts[variant] = SdfContext.FindGroup(mask, 0);
            _gridMaskPipelines[variant] = _ctx.Renderer.CreatePipeline(mask, SdfTargets.MaskTermsFormat, additionalColorFormats: s_extraFormats);
        }
    }

    private void SetupSplit(in FrameContext frame, SdfSceneData data)
    {
        EnsureSplitPrograms();
        var graph = frame.Graph;
        data.DeclareGridBuild(graph);
        var variant = data.ProgramVariant;
        var cone = frame.Blackboard.TryGet(SdfResults.ConeStarts, out var coneStarts);
        _depthIndex = 2 * variant + (cone ? 1 : 0);
        _ctx.Targets.Ensure(EyeDepthTarget, _ctx.FrameTarget(TextureFormat.R32Float));
        var depth = graph.Texture(EyeDepthTarget);
        var frameUniforms = GraphBinding.Buffer(0, data.FrameBuffer, 0, SdfSceneData.FrameBytes);
        var shapes = GraphBinding.Buffer(1, data.ShapeBuffer, 0, data.ShapeBytes);
        var lights = GraphBinding.Buffer(7, data.LightBuffer, 0, data.LightBytes);
        var hierarchy = GraphBinding.Buffer(8, data.HierarchyBuffer, 0, data.HierarchyBytes);
        var grid = GraphBinding.Buffer(9, data.GridBuffer, 0, data.GridBytes);
        var instances = GraphBinding.Buffer(11, data.InstanceBuffer, 0, data.InstanceBytes);
        var groupShapes = GraphBinding.Buffer(12, data.GroupShapeBuffer, 0, data.GroupShapeBytes);
        var depthLayout = _depthLayouts[_depthIndex];
        GraphBinding[] offered = cone
            ? [frameUniforms, shapes, lights, hierarchy, grid, instances, groupShapes,
                GraphBinding.Texture(13, coneStarts), GraphBinding.Buffer(14, _ctx.ConeUniforms, 0, SdfContext.ConeBytes)]
            : [frameUniforms, shapes, lights, hierarchy, grid, instances, groupShapes];
        graph.AddRasterPass("Sdf.EyeDepth", RenderPassEvent.BeforeShadows, offset: 2)
            .Color(0, depth, LoadOp.Clear, clear: new ColorRgba(-1f, -1f, -1f, -1f))
            .BindGroup(0, "SdfEyeDepth", depthLayout, SdfContext.Declared(depthLayout, offered, _depthBindings))
            .Record(this, static (SdfShadowMaskFeature self, ref PassRecording pass, int _) =>
                SdfContext.DrawFullscreen(ref pass, self._depthPipelines[self._depthIndex]));
        frame.Blackboard.Publish(EyeDepthResult, depth);
        var byLight = variant == 0 && MaskIds == 4;
        if (SplitMode != "mask" || !(byLight ? _ctx.Scene.Lights.Exists(light => light.CastsShadows) && _ctx.Scene.Tracing.Shadows : PaysInGrid(_ctx.Scene))) return;

        _gridMaskIndex = byLight ? 3 : variant;
        var terms = graph.Texture(SdfTargets.MaskTerms);
        var points = graph.Texture(SdfTargets.MaskPoints);
        var normals = graph.Texture(SdfTargets.MaskNormals);
        var layout = _gridMaskLayouts[_gridMaskIndex];
        var builder = graph.AddRasterPass("Sdf.ShadowMask", RenderPassEvent.BeforeShadows, offset: 3)
            .Color(0, terms, LoadOp.Clear, clear: new ColorRgba(-1f, -1f, -1f, -1f))
            .Color(1, points, LoadOp.Clear, clear: default)
            .Color(2, normals, LoadOp.Clear, clear: default);
        if (byLight)
        {
            var (width, height) = Size;
            _ctx.Targets.Ensure("SdfMeasureMaskIds0", SdfContext.Target(width, height, TextureFormat.Rgba8Unorm));
            var ids0 = graph.Texture("SdfMeasureMaskIds0");
            builder.Color(3, ids0, LoadOp.Clear, clear: new ColorRgba(1f, 1f, 1f, 1f));
            frame.Blackboard.Publish(MaskIds0Result, ids0);
        }
        builder
            .BindGroup(0, "SdfShadowMask", layout, SdfContext.Declared(layout,
                [frameUniforms, shapes, lights, hierarchy, grid, instances, groupShapes, GraphBinding.Texture(18, depth)], _bindings))
            .Record(this, static (SdfShadowMaskFeature self, ref PassRecording pass, int _) =>
                SdfContext.DrawFullscreen(ref pass, self._gridMaskPipelines[self._gridMaskIndex]));
        frame.Blackboard.Publish(SdfResults.MaskTerms, terms);
        frame.Blackboard.Publish(SdfResults.MaskPoints, points);
        frame.Blackboard.Publish(SdfResults.MaskNormals, normals);
        Ran = true;
    }

    private static bool PaysInGrid(SdfScene scene)
    {
        if (!scene.Tracing.Shadows || !(scene.Tracing.ShadowSharpness > 0f)) return false;
        var shadowed = 0;
        foreach (var light in scene.Lights)
            if (light.CastsShadows) shadowed++;
        return shadowed is > 0 and <= MaskedLights;
    }

    // MEASUREMENT (#493): SDF_MEASURE_MASKIDS=1 holds the first seven shadowed lights that reach each
    // texel, by light, for scenes the grid does not serve, with any number of shadowed lights.
    internal static readonly int MaskIds = int.TryParse(Environment.GetEnvironmentVariable("SDF_MEASURE_MASKIDS"), out var ids) ? ids : 0;
    internal const string MaskTerms1Result = "Sdf.MeasureMaskTerms1";
    internal const string MaskIds0Result = "Sdf.MeasureMaskIds0";
    internal const string MaskIds1Result = "Sdf.MeasureMaskIds1";
    private static readonly TextureFormat[] s_idFormats4 =
        [SdfTargets.MaskPointsFormat, SdfTargets.MaskNormalsFormat, TextureFormat.Rgba8Unorm];
    private static readonly TextureFormat[] s_idFormats8 =
        [SdfTargets.MaskPointsFormat, SdfTargets.MaskNormalsFormat, TextureFormat.Rgba8Unorm, TextureFormat.Rgba16Float, TextureFormat.Rgba8Unorm];
    private PipelineHandle _idsPipeline;
    private BindGroupLayoutDesc _idsLayout = null!;

    private void SetupIds(in FrameContext frame, SdfSceneData data)
    {
        var eight = MaskIds == 8;
        if (!_idsPipeline.IsValid)
        {
            var program = SdfContext.LoadProgram("Shaders.sdfShadowMaskIds" + (eight ? "8" : ""));
            _idsLayout = SdfContext.FindGroup(program, 0);
            _idsPipeline = _ctx.Renderer.CreatePipeline(program, SdfTargets.MaskTermsFormat, additionalColorFormats: eight ? s_idFormats8 : s_idFormats4);
        }
        var (width, height) = Size;
        _ctx.Targets.Ensure("SdfMeasureMaskIds0", SdfContext.Target(width, height, TextureFormat.Rgba8Unorm));
        _ctx.Targets.Ensure("SdfMeasureMaskIds1", SdfContext.Target(width, height, TextureFormat.Rgba8Unorm));
        _ctx.Targets.Ensure("SdfMeasureMaskTerms1", SdfContext.Target(width, height, TextureFormat.Rgba16Float));
        var graph = frame.Graph;
        var terms = graph.Texture(SdfTargets.MaskTerms);
        var points = graph.Texture(SdfTargets.MaskPoints);
        var normals = graph.Texture(SdfTargets.MaskNormals);
        var ids0 = graph.Texture("SdfMeasureMaskIds0");
        var terms1 = graph.Texture("SdfMeasureMaskTerms1");
        var ids1 = graph.Texture("SdfMeasureMaskIds1");
        var none = new ColorRgba(-1f, -1f, -1f, -1f);
        var builder = graph.AddRasterPass("Sdf.ShadowMask", RenderPassEvent.BeforeShadows, offset: 2)
            .Color(0, terms, LoadOp.Clear, clear: none)
            .Color(1, points, LoadOp.Clear, clear: default)
            .Color(2, normals, LoadOp.Clear, clear: default)
            .Color(3, ids0, LoadOp.Clear, clear: new ColorRgba(1f, 1f, 1f, 1f));
        if (eight)
            builder.Color(4, terms1, LoadOp.Clear, clear: none).Color(5, ids1, LoadOp.Clear, clear: new ColorRgba(1f, 1f, 1f, 1f));
        builder
            .BindGroup(0, "SdfShadowMaskIds", _idsLayout, SdfContext.Declared(_idsLayout,
            [
                GraphBinding.Buffer(0, data.FrameBuffer, 0, SdfSceneData.FrameBytes),
                GraphBinding.Buffer(1, data.ShapeBuffer, 0, data.ShapeBytes),
                GraphBinding.Buffer(7, data.LightBuffer, 0, data.LightBytes),
                GraphBinding.Buffer(8, data.HierarchyBuffer, 0, data.HierarchyBytes),
            ], _bindings))
            .Record(this, static (SdfShadowMaskFeature self, ref PassRecording pass, int _) =>
                SdfContext.DrawFullscreen(ref pass, self._idsPipeline));
        frame.Blackboard.Publish(SdfResults.MaskTerms, terms);
        frame.Blackboard.Publish(SdfResults.MaskPoints, points);
        frame.Blackboard.Publish(SdfResults.MaskNormals, normals);
        frame.Blackboard.Publish(MaskIds0Result, ids0);
        if (eight)
        {
            frame.Blackboard.Publish(MaskTerms1Result, terms1);
            frame.Blackboard.Publish(MaskIds1Result, ids1);
        }
        Ran = true;
    }

    public void Setup(in FrameContext frame)
    {
        Ran = false;
        var data = _ctx.SceneData;
        data.Upload(_ctx);
        if (SplitMode is not null && (data.UsesGrid || data.ShapeCount >= MinShapes) && !_ctx.Scene.Reflections.Enabled)
        {
            SetupSplit(frame, data);
            return;
        }
        if (MaskIds > 0 && !data.UsesGrid && data.ShapeCount >= MinShapes && !_ctx.Scene.Reflections.Enabled
            && _ctx.Scene.Tracing.Shadows && _ctx.Scene.Tracing.ShadowSharpness > 0f && _ctx.Scene.Lights.Exists(light => light.CastsShadows))
        {
            SetupIds(frame, data);
            return;
        }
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

    public void Dispose()
    {
        _ctx.Renderer.DestroyPipeline(_pipeline);
        foreach (var pipeline in _depthPipelines)
            if (pipeline.IsValid) _ctx.Renderer.DestroyPipeline(pipeline);
        foreach (var pipeline in _gridMaskPipelines)
            if (pipeline.IsValid) _ctx.Renderer.DestroyPipeline(pipeline);
        if (_idsPipeline.IsValid) _ctx.Renderer.DestroyPipeline(_idsPipeline);
    }
}
