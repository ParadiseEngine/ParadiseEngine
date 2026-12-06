using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Sdf;

/// <summary>Sphere-traces the scene's distance field into HDR color and device depth, and in frames
/// with probes but no reflections adds the probes' light in a pass of its own.</summary>
/// <remarks>Code that marches the field costs frame time even where a uniform switches it off.
/// The scene pass therefore has a program lit by the sky, one with traced reflections and one with
/// reflections and probes, and each frame runs the one it needs. A frame with probes and no
/// reflections runs a sky-lit program that also writes each surface's normal and ambient weights
/// (<see cref="SdfTargets.AmbientIrradiance"/>, <see cref="SdfTargets.AmbientSharp"/>), from which
/// the ambient pass adds the difference the probes make to the sky's light: a program that looks
/// probes up was measurably slower at every pixel, whether or not it read one. Reflections stay in
/// the scene pass: traced from the ambient pass they cost less, but on the hosts measured not as
/// much less as the two targets cost the scene pass.</remarks>
public sealed class SdfSceneFeature : IRenderFeature
{
    private static readonly TextureFormat[] s_ambientFormats = [SdfTargets.AmbientFormat, SdfTargets.AmbientFormat];

    private readonly GraphBinding[] _sceneBindings = new GraphBinding[16];
    private readonly GraphBinding[] _ambientBindings = new GraphBinding[16];

    private readonly SdfContext _ctx;
    // Each program three times, as SdfSceneData.ProgramVariant picks: for the list or hierarchy, for the grid of a large scene ([1]), and
    // for the grid of a scene with instances ([2]). The scene programs twice more, for the frames whose eye rays start where the
    // cone prepass let them: the grid's ([3]) and the instanced grid's ([4]).
    private readonly Variant[] _scene = new Variant[5];
    private readonly Variant[] _sceneReflections = new Variant[5];
    private readonly Variant[] _sceneProbesReflections = new Variant[5];
    private readonly Variant[] _sceneGBuffer = new Variant[5];
    // Each scene program of the scenes the grid does not serve again, for the frames the shadow mask
    // pass ran in (SdfShadowMaskFeature), built the first frame that runs it.
    private readonly Variant?[] _masked = new Variant?[4];
    private readonly GraphBinding[] _offered = new GraphBinding[16];
    private readonly Variant[] _ambient = new Variant[3];
    private readonly Dictionary<string, Variant> _splitPrograms = [];
    private Variant? _split;
    private Variant? _maskedIds;
    private int _variant;
    private int _sceneVariant;
    private bool _usesMask;

    // The scene programs' name suffix for each of their variants.
    private static string SceneSuffix(int variant) =>
        variant < 3 ? SdfSceneData.ProgramSuffix(variant) : SdfSceneData.ProgramSuffix(variant - 2) + "Cone";

    internal SdfSceneFeature(SdfContext ctx)
    {
        _ctx = ctx;
        // Every program up front: a broken one fails construction rather than a frame, and the
        // first frame with probes or reflections does not stall on a pipeline build.
        for (var variant = 0; variant < 3; variant++)
        {
            var suffix = SdfSceneData.ProgramSuffix(variant);
            _scene[variant] = CreateScene("Shaders.sdfScene" + suffix, probes: false, ambientTargets: false);
            _sceneReflections[variant] = CreateScene("Shaders.sdfSceneReflections" + suffix, probes: false, ambientTargets: false);
            _sceneProbesReflections[variant] = CreateScene("Shaders.sdfSceneProbesReflections" + suffix, probes: true, ambientTargets: false);
            _sceneGBuffer[variant] = CreateScene("Shaders.sdfSceneGBuffer" + suffix, probes: false, ambientTargets: true);
            var ambient = SdfContext.LoadProgram("Shaders.sdfAmbient" + suffix);
            SdfUniformLayout.ValidateScene(ambient, probes: true);
            // Adds the difference the probes make to what the scene pass wrote.
            _ambient[variant] = new Variant(_ctx.Renderer.CreatePipeline(ambient, SdfTargets.HdrFormat, blend: BlendMode.Additive),
                SdfContext.FindGroup(ambient, 0));
        }
        for (var variant = 3; variant < 5; variant++)
        {
            var suffix = SceneSuffix(variant);
            _scene[variant] = CreateScene("Shaders.sdfScene" + suffix, probes: false, ambientTargets: false, cone: true);
            _sceneReflections[variant] = CreateScene("Shaders.sdfSceneReflections" + suffix, probes: false, ambientTargets: false, cone: true);
            _sceneProbesReflections[variant] = CreateScene("Shaders.sdfSceneProbesReflections" + suffix, probes: true, ambientTargets: false, cone: true);
            _sceneGBuffer[variant] = CreateScene("Shaders.sdfSceneGBuffer" + suffix, probes: false, ambientTargets: true, cone: true);
        }
    }

    private Variant Masked(Program program) => _masked[(int)program] ??= program switch
    {
        Program.Sky => CreateScene("Shaders.sdfSceneMasked", probes: false, ambientTargets: false),
        Program.Reflections => CreateScene("Shaders.sdfSceneReflectionsMasked", probes: false, ambientTargets: false),
        Program.ProbesReflections => CreateScene("Shaders.sdfSceneProbesReflectionsMasked", probes: true, ambientTargets: false),
        _ => CreateScene("Shaders.sdfSceneGBufferMasked", probes: false, ambientTargets: true),
    };

    private Variant CreateScene(string name, bool probes, bool ambientTargets, bool cone = false)
    {
        var program = SdfContext.LoadProgram(name);
        SdfUniformLayout.ValidateScene(program, probes);
        if (cone) SdfUniformLayout.ValidateCone(program);
        // Every fragment writes its own depth, including 1 for the sky, so nothing may be rejected.
        var pipeline = _ctx.Renderer.CreatePipeline(program, SdfTargets.HdrFormat,
            depthStencilFormat: SdfTargets.DepthFormat, depthWriteEnabled: true, depthCompare: CompareFunction.Always,
            additionalColorFormats: ambientTargets ? s_ambientFormats : default);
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

    /// <summary>Whether the last frame this feature ran in folded its samples through the scene's
    /// grid, as a scene of more than <see cref="SdfGrid.MinShapes"/> shapes or with instances does.</summary>
    public bool UsedGrid { get; private set; }

    /// <summary>Instances traced by the last frame this feature ran in.</summary>
    public int InstanceCount { get; private set; }

    /// <summary>How many of <see cref="InstanceCount"/> the last frame this feature ran in drew as
    /// their groups' stand-ins (<see cref="SdfShapeGroup.StandIn"/>).</summary>
    public int StandInCount { get; private set; }

    /// <summary>Whether the last frame this feature ran in read its shadows and occlusion from the
    /// shadow mask (<see cref="SdfShadowMaskFeature"/>).</summary>
    public bool UsedShadowMask { get; private set; }

    /// <summary>Whether the last frame this feature ran in started its eye rays where the cone
    /// prepass (<see cref="SdfConeFeature"/>) let them.</summary>
    public bool UsedCone { get; private set; }

    public void Resize(uint width, uint height)
    {
        _ctx.Targets.Ensure(SdfTargets.Hdr, _ctx.FrameTarget(SdfTargets.HdrFormat));
        _ctx.Targets.Ensure(SdfTargets.Depth, _ctx.FrameTarget(SdfTargets.DepthFormat));
    }

    public void OnEnabledChanged(bool enabled)
    {
        ShapeCount = 0;
        InstanceCount = 0;
        StandInCount = 0;
        LightCount = 0;
        UsedProbes = false;
        UsedReflections = false;
        UsedGrid = false;
        UsedCone = false;
        UsedShadowMask = false;
    }

    public void Setup(in FrameContext frame)
    {
        var data = _ctx.SceneData;
        data.Upload(_ctx);
        data.DeclareGridBuild(frame.Graph);
        ShapeCount = data.ShapeCount;
        InstanceCount = data.InstanceCount;
        StandInCount = data.StandInCount;
        LightCount = data.LightCount;
        UsedProbes = frame.Blackboard.TryGet(SdfResults.Probes, out var probes);
        UsedReflections = _ctx.Scene.Reflections.Enabled;

        var graph = frame.Graph;
        var hdr = graph.Texture(SdfTargets.Hdr);
        var depth = graph.Texture(SdfTargets.Depth);
        var frameUniforms = GraphBinding.Buffer(0, data.FrameBuffer, 0, SdfSceneData.FrameBytes);
        var shapes = GraphBinding.Buffer(1, data.ShapeBuffer, 0, data.ShapeBytes);
        var lights = GraphBinding.Buffer(7, data.LightBuffer, 0, data.LightBytes);
        var hierarchy = GraphBinding.Buffer(8, data.HierarchyBuffer, 0, data.HierarchyBytes);
        var grid = GraphBinding.Buffer(9, data.GridBuffer, 0, data.GridBytes);
        var instances = GraphBinding.Buffer(11, data.InstanceBuffer, 0, data.InstanceBytes);
        var groupShapes = GraphBinding.Buffer(12, data.GroupShapeBuffer, 0, data.GroupShapeBytes);
        _variant = data.ProgramVariant;
        UsedGrid = _variant > 0;
        // Published only for a grid scene, in a frame the cone feature runs in.
        var cone = default(GraphBinding);
        UsedCone = false;
        if (UsedGrid && frame.Blackboard.TryGet(SdfResults.ConeStarts, out var coneStarts))
        {
            cone = GraphBinding.Texture(13, coneStarts);
            UsedCone = true;
        }
        _sceneVariant = UsedCone ? _variant + 2 : _variant;
        // Published in the frames the shadow mask pass ran in: a scene the grid does not serve.
        var maskPublished = frame.Blackboard.TryGet(SdfResults.MaskTerms, out var maskTerms)
            & frame.Blackboard.TryGet(SdfResults.MaskPoints, out var maskPoints)
            & frame.Blackboard.TryGet(SdfResults.MaskNormals, out var maskNormals);
        _usesMask = !UsedGrid & maskPublished;
        UsedShadowMask = _usesMask;
        var coneUniforms = GraphBinding.Buffer(14, _ctx.ConeUniforms, 0, SdfContext.ConeBytes);
        var program = UsedReflections ? (UsedProbes ? Program.ProbesReflections : Program.Reflections)
            : UsedProbes ? Program.GBuffer : Program.Sky;
        // MEASUREMENT (#493): a scene whose eye rays the eye depth pass marched shades from it.
        _split = null;
        if (program == Program.Sky && frame.Blackboard.TryGet(SdfShadowMaskFeature.EyeDepthResult, out var eyeDepth))
        {
            var masked = maskPublished;
            var byLight = masked & frame.Blackboard.TryGet(SdfShadowMaskFeature.MaskIds0Result, out var splitIds);
            var splitName = "Shaders.sdfScene" + SdfSceneData.ProgramSuffix(_variant) + "Split" + (masked ? "Masked" : "") + (byLight ? "Ids" : "");
            if (!_splitPrograms.TryGetValue(splitName, out _split)) _splitPrograms[splitName] = _split = CreateScene(splitName, probes: false, ambientTargets: false);
            UsedShadowMask = masked;
            var splitOffered = new List<GraphBinding> { frameUniforms, shapes, lights, hierarchy, grid, instances, groupShapes, GraphBinding.Texture(18, eyeDepth) };
            if (masked) splitOffered.AddRange([GraphBinding.Texture(15, maskTerms), GraphBinding.Texture(16, maskPoints), GraphBinding.Texture(17, maskNormals)]);
            if (byLight) splitOffered.Add(GraphBinding.Texture(19, splitIds));
            graph.AddRasterPass("Sdf.Scene", RenderPassEvent.Opaque)
                .Color(0, hdr, LoadOp.Clear, clear: new ColorRgba(0f, 0f, 0f, 1f))
                .Depth(depth, LoadOp.Clear, clear: 1f)
                .BindGroup(0, splitName, _split.Layout, SdfContext.Declared(_split.Layout, splitOffered.ToArray(), _sceneBindings))
                .Record(this, static (SdfSceneFeature self, ref PassRecording pass, int _) =>
                    SdfContext.DrawFullscreen(ref pass, self._split!.Pipeline));
            frame.Blackboard.Publish(SdfResults.SceneColor, hdr);
            return;
        }
        // MEASUREMENT (#493): the mask that holds its texels' lights by light (SDF_MEASURE_MASKIDS).
        if (_usesMask && program == Program.Sky && frame.Blackboard.TryGet(SdfShadowMaskFeature.MaskIds0Result, out var ids0))
        {
            var eight = frame.Blackboard.TryGet(SdfShadowMaskFeature.MaskIds1Result, out var ids1)
                & frame.Blackboard.TryGet(SdfShadowMaskFeature.MaskTerms1Result, out var terms1);
            _split = _maskedIds ??= CreateScene("Shaders.sdfSceneMaskedIds" + (eight ? "8" : ""), probes: false, ambientTargets: false);
            GraphBinding[] extra = eight
                ? [GraphBinding.Texture(19, ids0), GraphBinding.Texture(20, terms1), GraphBinding.Texture(21, ids1)]
                : [GraphBinding.Texture(19, ids0)];
            graph.AddRasterPass("Sdf.Scene", RenderPassEvent.Opaque)
                .Color(0, hdr, LoadOp.Clear, clear: new ColorRgba(0f, 0f, 0f, 1f))
                .Depth(depth, LoadOp.Clear, clear: 1f)
                .BindGroup(0, "SdfSceneMaskedIds", _split.Layout, SdfContext.Declared(_split.Layout,
                [
                    frameUniforms, shapes, lights, hierarchy, grid, instances, groupShapes,
                    GraphBinding.Texture(15, maskTerms), GraphBinding.Texture(16, maskPoints), GraphBinding.Texture(17, maskNormals),
                    .. extra,
                ], _sceneBindings))
                .Record(this, static (SdfSceneFeature self, ref PassRecording pass, int _) =>
                    SdfContext.DrawFullscreen(ref pass, self._split!.Pipeline));
            frame.Blackboard.Publish(SdfResults.SceneColor, hdr);
            return;
        }
        var scenePass = graph.AddRasterPass("Sdf.Scene", RenderPassEvent.Opaque)
            .Color(0, hdr, LoadOp.Clear, clear: new ColorRgba(0f, 0f, 0f, 1f))
            .Depth(depth, LoadOp.Clear, clear: 1f);
        var probeAtlas = UsedProbes ? GraphBinding.Texture(2, probes) : default;
        var probeUniforms = GraphBinding.Buffer(3, _ctx.GiUniforms, 0, SdfContext.GiBytes);
        // Without visibility no lookup reads distances, and black stands in for them.
        var probeDistances = GraphBinding.Texture(10,
            frame.Blackboard.TryGet(SdfResults.ProbeDistances, out var distances) ? distances : frame.Black);
        // Only the program with probes declares their bindings, and only a frame with probes runs it.
        // Without probes there is no atlas to offer: a default binding would claim binding 0. So
        // too the cone's starts, which only the cone programs declare.
        var scene = Scene(program);
        var name = (program == Program.ProbesReflections ? "SdfSceneProbes" : "SdfScene") + (UsedCone ? "Cone" : "") + (_usesMask ? "Masked" : "");
        var offered = _offered;
        var count = 0;
        offered[count++] = frameUniforms;
        offered[count++] = shapes;
        if (UsedProbes)
        {
            offered[count++] = probeAtlas;
            offered[count++] = probeUniforms;
            offered[count++] = probeDistances;
        }
        offered[count++] = lights;
        offered[count++] = hierarchy;
        offered[count++] = grid;
        offered[count++] = instances;
        offered[count++] = groupShapes;
        if (UsedCone)
        {
            offered[count++] = cone;
            offered[count++] = coneUniforms;
        }
        if (_usesMask)
        {
            offered[count++] = GraphBinding.Texture(15, maskTerms);
            offered[count++] = GraphBinding.Texture(16, maskPoints);
            offered[count++] = GraphBinding.Texture(17, maskNormals);
        }
        scenePass.BindGroup(0, name, scene.Layout, SdfContext.Declared(scene.Layout, offered.AsSpan(0, count), _sceneBindings));
        scenePass.Record(this, RecordScene, (int)program);

        if (program == Program.GBuffer)
        {
            // Declared only in the frames whose ambient pass reads them.
            _ctx.Targets.Ensure(SdfTargets.AmbientIrradiance, _ctx.FrameTarget(SdfTargets.AmbientFormat));
            _ctx.Targets.Ensure(SdfTargets.AmbientSharp, _ctx.FrameTarget(SdfTargets.AmbientFormat));
            var toIrradiance = graph.Texture(SdfTargets.AmbientIrradiance);
            var toSharp = graph.Texture(SdfTargets.AmbientSharp);
            scenePass
                .Color(1, toIrradiance, LoadOp.Clear, clear: default)
                .Color(2, toSharp, LoadOp.Clear, clear: default);
            graph.AddRasterPass("Sdf.Ambient", RenderPassEvent.Opaque, offset: 1)
                .Color(0, hdr, LoadOp.Load)
                .BindGroup(0, "SdfAmbient", _ambient[_variant].Layout, SdfContext.Declared(_ambient[_variant].Layout,
                [
                    frameUniforms, shapes, probeAtlas, probeUniforms,
                    GraphBinding.Texture(4, depth), GraphBinding.Texture(5, toIrradiance), GraphBinding.Texture(6, toSharp),
                    lights, hierarchy, grid, probeDistances, instances, groupShapes,
                ], _ambientBindings))
                .Record(this, RecordAmbient);
        }
        frame.Blackboard.Publish(SdfResults.SceneColor, hdr);
    }

    private enum Program
    {
        Sky,
        Reflections,
        ProbesReflections,
        GBuffer,
    }

    private Variant Scene(Program program) => _usesMask ? Masked(program) : program switch
    {
        Program.Sky => _scene[_sceneVariant],
        Program.Reflections => _sceneReflections[_sceneVariant],
        Program.ProbesReflections => _sceneProbesReflections[_sceneVariant],
        _ => _sceneGBuffer[_sceneVariant],
    };

    private static void RecordScene(SdfSceneFeature self, ref PassRecording pass, int program) =>
        SdfContext.DrawFullscreen(ref pass, self.Scene((Program)program).Pipeline);

    private static void RecordAmbient(SdfSceneFeature self, ref PassRecording pass, int _) =>
        SdfContext.DrawFullscreen(ref pass, self._ambient[self._variant].Pipeline);

    public void Dispose()
    {
        foreach (var variants in (Variant?[][])[_scene, _sceneReflections, _sceneProbesReflections, _sceneGBuffer,
            _masked, _ambient, _splitPrograms.Values.ToArray(), [_maskedIds]])
            foreach (var variant in variants)
                if (variant is not null) _ctx.Renderer.DestroyPipeline(variant.Pipeline);
    }

    private sealed record Variant(PipelineHandle Pipeline, BindGroupLayoutDesc Layout);
}
