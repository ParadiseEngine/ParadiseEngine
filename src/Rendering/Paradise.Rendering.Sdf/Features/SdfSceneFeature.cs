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
    // The masked programs that leave terms to the fallback pass also write each pixel's slot in its list.
    private static readonly TextureFormat[] s_slotFormats = [SdfTargets.FallbackSlotsFormat];
    private static readonly TextureFormat[] s_ambientSlotFormats = [SdfTargets.AmbientFormat, SdfTargets.AmbientFormat, SdfTargets.FallbackSlotsFormat];

    private readonly GraphBinding[] _sceneBindings = new GraphBinding[24];
    private readonly GraphBinding[] _fallbackBindings = new GraphBinding[24];
    private readonly GraphBinding[] _resolveBindings = new GraphBinding[4];
    private readonly GraphBinding[] _ambientBindings = new GraphBinding[16];

    private readonly SdfContext _ctx;
    // Each program three times, as SdfSceneData.ProgramVariant picks: for the list or hierarchy, for the grid of a large scene ([1]), and
    // for the grid of a scene with instances ([2]). The scene programs twice more, for the frames whose eye rays start where the
    // cone prepass let them: the grid's ([3]) and the instanced grid's ([4]).
    private readonly Variant[] _scene = new Variant[5];
    private readonly Variant[] _sceneReflections = new Variant[5];
    private readonly Variant[] _sceneProbesReflections = new Variant[5];
    private readonly Variant[] _sceneGBuffer = new Variant[5];
    // Each scene program again, for the frames the shadow mask pass ran in (SdfShadowMaskFeature),
    // by program and then variant, built the first frame that runs it.
    private readonly Variant?[] _masked = new Variant?[12];
    // The fallback pass after each masked program that leaves terms to it, in the same order, and the
    // resolve pass after that: for the programs lit by the sky ([0]) and the G-buffer's ([1]).
    private readonly Fallback?[] _fallback = new Fallback?[12];
    private readonly Variant?[] _resolve = new Variant?[2];
    private readonly GraphBinding[] _offered = new GraphBinding[24];
    // The pixels a masked scene pass leaves to the fallback pass, and how many it listed.
    private BufferHandle _fallbackCount;
    private BufferHandle _fallbackPixels;
    private ulong _fallbackPixelBytes;
    private int _fallbackIndex;
    private int _resolveIndex;
    private readonly Variant[] _ambient = new Variant[3];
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

    private Variant Masked(Program program)
    {
        var suffix = SdfSceneData.ProgramSuffix(_variant) + "Masked";
        return _masked[3 * (int)program + _variant] ??= program switch
        {
            Program.Sky => CreateScene("Shaders.sdfScene" + suffix, probes: false, ambientTargets: false, fallbackSlots: Defers(program, _variant)),
            Program.Reflections => CreateScene("Shaders.sdfSceneReflections" + suffix, probes: false, ambientTargets: false),
            Program.ProbesReflections => CreateScene("Shaders.sdfSceneProbesReflections" + suffix, probes: true, ambientTargets: false),
            _ => CreateScene("Shaders.sdfSceneGBuffer" + suffix, probes: false, ambientTargets: true, fallbackSlots: Defers(program, _variant)),
        };
    }

    private static string ProgramName(Program program) => program switch
    {
        Program.Sky => "Shaders.sdfScene",
        Program.Reflections => "Shaders.sdfSceneReflections",
        Program.ProbesReflections => "Shaders.sdfSceneProbesReflections",
        _ => "Shaders.sdfSceneGBuffer",
    };

    /// <summary>The fallback pass's program after the masked program of <paramref name="program"/>.</summary>
    private Fallback FallbackOf(Program program)
    {
        var index = 3 * (int)program + _variant;
        if (_fallback[index] is { } built) return built;
        var shader = SdfContext.LoadProgram(ProgramName(program) + SdfSceneData.ProgramSuffix(_variant) + "Fallback");
        SdfUniformLayout.ValidateScene(shader, program == Program.ProbesReflections);
        return _fallback[index] = new Fallback(_ctx.Renderer.CreateComputePipeline(shader, "fallbackMain"),
            _ctx.Renderer.CreateComputePipeline(shader, "fallbackResetMain"), SdfContext.FindGroup(shader, 0));
    }

    /// <summary>The resolve pass's program after the fallback pass of <paramref name="program"/>.</summary>
    private Variant ResolveOf(Program program)
    {
        var gBuffer = program == Program.GBuffer;
        if (_resolve[gBuffer ? 1 : 0] is { } built) return built;
        var shader = SdfContext.LoadProgram(gBuffer ? "Shaders.sdfSceneGBufferFallbackResolve" : "Shaders.sdfSceneFallbackResolve");
        return _resolve[gBuffer ? 1 : 0] = new Variant(_ctx.Renderer.CreatePipeline(shader, SdfTargets.HdrFormat,
            additionalColorFormats: gBuffer ? s_ambientFormats : default), SdfContext.FindGroup(shader, 0));
    }

    /// <summary>Groups of 64 threads the fallback pass dispatches, each thread shading every such-th
    /// listed pixel (<c>SDF_FALLBACK_GROUPS</c> in sdfSceneMain.slang): only the GPU knows how many
    /// it listed.</summary>
    internal const int FallbackGroups = 256;

    /// <summary>Whether the masked program of <paramref name="program"/>, in field variant
    /// <paramref name="variant"/>, leaves the terms the mask does not give to the fallback pass.
    /// Only the grid's programs do: in the scenes the grid does not serve, the fallback pass took
    /// about as long as marching those terms in place (<c>garden</c>, <c>shapes64</c>,
    /// <c>ground16</c>: 1.5 to 5% slower). Nor do the programs that trace reflections: shading such
    /// a pixel again traces its reflection again, which cost more than its shadows did in place.</summary>
    private static bool Defers(Program program, int variant) => variant > 0 && (program is Program.Sky or Program.GBuffer);

    /// <summary>The fallback list holds one pixel in this many of the frame's. Past it a pixel marches
    /// what the mask lacks where it is, as it did before the list: the benchmark's scenes list
    /// 0.02 to 1.1% of their pixels, at silhouettes and creases.</summary>
    internal const int FallbackShare = 16;

    /// <summary>The fallback results' row, in texels (<c>SDF_FALLBACK_ROW</c> in sdfFallback.slang).</summary>
    internal const uint FallbackRow = 2048;

    /// <summary>For tests: the fallback list's length in place of the frame's share; past it a
    /// pixel marches what the mask lacks where it is.</summary>
    internal ulong? FallbackCapacityForTests { get; set; }

    /// <summary>For tests: leaves the listed pixels without their marched terms, as the scene pass
    /// shaded them, by dispatching the fallback pass's shading over no group: the resolve pass
    /// then writes what the last frame that shaded them left in their slots.</summary>
    internal bool SkipsFallbackForTests { get; set; }

    private void EnsureFallbackList()
    {
        var capacity = FallbackCapacityForTests ?? Math.Max(1024UL, (ulong)_ctx.Width * _ctx.Height / FallbackShare);
        var bytes = capacity * 16UL;
        if (_fallbackPixels.IsValid && _fallbackPixelBytes == bytes) return;
        if (_fallbackPixels.IsValid) _ctx.Renderer.DestroyBuffer(_fallbackPixels);
        _fallbackPixels = _ctx.Renderer.CreateBuffer(new BufferDesc("SdfFallbackPixels", bytes, BufferUsage.Storage));
        _fallbackPixelBytes = bytes;
        // A color a listed pixel, and the G-buffer program's two ambient targets after it, a row of
        // FallbackRow at a time (SDF_FALLBACK_ROW in sdfFallback.slang).
        _ctx.Targets.Ensure(SdfTargets.FallbackResults, new TextureDesc(null, FallbackRow,
            (uint)((3UL * capacity + FallbackRow - 1) / FallbackRow), 1, 1, 1, TextureDimension.D2, SdfTargets.HdrFormat,
            TextureUsage.StorageBinding | TextureUsage.TextureBinding));
        if (!_fallbackCount.IsValid)
            _fallbackCount = _ctx.Renderer.CreateBufferWithData<uint>(new BufferDesc("SdfFallbackCount", 4, BufferUsage.Storage | BufferUsage.CopyDst), [0u]);
    }

    private Variant CreateScene(string name, bool probes, bool ambientTargets, bool cone = false, bool fallbackSlots = false)
    {
        var program = SdfContext.LoadProgram(name);
        SdfUniformLayout.ValidateScene(program, probes);
        if (cone) SdfUniformLayout.ValidateCone(program);
        // Every fragment writes its own depth, including 1 for the sky, so nothing may be rejected.
        var pipeline = _ctx.Renderer.CreatePipeline(program, SdfTargets.HdrFormat,
            depthStencilFormat: SdfTargets.DepthFormat, depthWriteEnabled: true, depthCompare: CompareFunction.Always,
            additionalColorFormats: ambientTargets ? (fallbackSlots ? s_ambientSlotFormats : s_ambientFormats) : fallbackSlots ? s_slotFormats : default);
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
        // Published in the frames the shadow mask pass ran in, with the eye depth its programs shade from.
        _usesMask = frame.Blackboard.TryGet(SdfResults.EyeDepth, out var eyeDepth)
            & frame.Blackboard.TryGet(SdfResults.MaskTerms, out var maskTerms)
            & frame.Blackboard.TryGet(SdfResults.MaskPoints, out var maskPoints)
            & frame.Blackboard.TryGet(SdfResults.MaskNormals, out var maskNormals);
        UsedShadowMask = _usesMask;
        // Published only for a grid scene, in a frame the cone feature runs in. The eye-depth pass
        // starts its rays there in a frame the mask runs in, and the scene pass marches none.
        var cone = default(GraphBinding);
        UsedCone = false;
        if (UsedGrid && frame.Blackboard.TryGet(SdfResults.ConeStarts, out var coneStarts))
        {
            cone = GraphBinding.Texture(13, coneStarts);
            UsedCone = true;
        }
        _sceneVariant = UsedCone && !_usesMask ? _variant + 2 : _variant;
        var coneUniforms = GraphBinding.Buffer(14, _ctx.ConeUniforms, 0, SdfContext.ConeBytes);
        var program = UsedReflections ? (UsedProbes ? Program.ProbesReflections : Program.Reflections)
            : UsedProbes ? Program.GBuffer : Program.Sky;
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
        // Whether the scene pass leaves the terms the mask does not give to the fallback pass.
        var defers = _usesMask && Defers(program, _variant);
        if (_usesMask)
        {
            offered[count++] = GraphBinding.Texture(15, maskTerms);
            offered[count++] = GraphBinding.Texture(16, maskPoints);
            offered[count++] = GraphBinding.Texture(17, maskNormals);
            offered[count++] = GraphBinding.Texture(18, eyeDepth);
        }
        if (defers)
        {
            EnsureFallbackList();
            offered[count++] = GraphBinding.Buffer(19, _fallbackCount, 0, 4);
            offered[count++] = GraphBinding.Buffer(20, _fallbackPixels, 0, _fallbackPixelBytes);
        }
        else if (UsedCone)
        {
            offered[count++] = cone;
            offered[count++] = coneUniforms;
        }
        scenePass.BindGroup(0, name, scene.Layout, SdfContext.Declared(scene.Layout, offered.AsSpan(0, count), _sceneBindings));
        scenePass.Record(this, RecordScene, (int)program);

        var toIrradiance = default(GraphTexture);
        var toSharp = default(GraphTexture);
        if (program == Program.GBuffer)
        {
            // Declared only in the frames whose ambient pass reads them.
            _ctx.Targets.Ensure(SdfTargets.AmbientIrradiance, _ctx.FrameTarget(SdfTargets.AmbientFormat));
            _ctx.Targets.Ensure(SdfTargets.AmbientSharp, _ctx.FrameTarget(SdfTargets.AmbientFormat));
            toIrradiance = graph.Texture(SdfTargets.AmbientIrradiance);
            toSharp = graph.Texture(SdfTargets.AmbientSharp);
            scenePass
                .Color(1, toIrradiance, LoadOp.Clear, clear: default)
                .Color(2, toSharp, LoadOp.Clear, clear: default);
        }

        if (defers)
        {
            // Each pixel's slot in the fallback list, after the scene pass's other targets.
            _ctx.Targets.Ensure(SdfTargets.FallbackSlots, _ctx.FrameTarget(SdfTargets.FallbackSlotsFormat));
            var slots = graph.Texture(SdfTargets.FallbackSlots);
            scenePass.Color(program == Program.GBuffer ? 3 : 1, slots, LoadOp.Clear, clear: default);
            // The pixels the scene pass listed, shaded again together, then written over what the
            // scene pass wrote there before anything reads it.
            var fallback = FallbackOf(program);
            _fallbackIndex = 3 * (int)program + _variant;
            var results = graph.Texture(SdfTargets.FallbackResults);
            offered[count++] = GraphBinding.StorageTexture(21, results);
            graph.AddComputePass("Sdf.SceneFallback", RenderPassEvent.Opaque, offset: 1)
                .BindGroup(0, name + "Fallback", fallback.Layout, SdfContext.Declared(fallback.Layout, offered.AsSpan(0, count), _fallbackBindings))
                .Record(this, RecordFallback);
            var resolve = ResolveOf(program);
            _resolveIndex = program == Program.GBuffer ? 1 : 0;
            var resolvePass = graph.AddRasterPass("Sdf.SceneFallbackResolve", RenderPassEvent.Opaque, offset: 2)
                .Color(0, hdr, LoadOp.Load);
            if (program == Program.GBuffer) resolvePass.Color(1, toIrradiance, LoadOp.Load).Color(2, toSharp, LoadOp.Load);
            resolvePass
                .BindGroup(0, "SdfSceneFallbackResolve" + (program == Program.GBuffer ? "GBuffer" : ""), resolve.Layout,
                    SdfContext.Declared(resolve.Layout,
                        [GraphBinding.Texture(21, results), GraphBinding.Texture(22, slots)], _resolveBindings))
                .Record(this, RecordResolve);
        }

        if (program == Program.GBuffer)
        {
            graph.AddRasterPass("Sdf.Ambient", RenderPassEvent.Opaque, offset: 3)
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

    private static void RecordFallback(SdfSceneFeature self, ref PassRecording pass, int _)
    {
        var fallback = self._fallback[self._fallbackIndex]!;
        pass.Encoder.SetComputePipeline(fallback.Shade);
        pass.SetBindGroup(0);
        if (!self.SkipsFallbackForTests) pass.Encoder.Dispatch(new DispatchCommand(FallbackGroups, 1, 1));
        // Once every listed pixel is read, the list is empty for the next frame's scene pass.
        pass.Encoder.SetComputePipeline(fallback.Reset);
        pass.SetBindGroup(0);
        pass.Encoder.Dispatch(new DispatchCommand(1, 1, 1));
    }

    private static void RecordResolve(SdfSceneFeature self, ref PassRecording pass, int _) =>
        SdfContext.DrawFullscreen(ref pass, self._resolve[self._resolveIndex]!.Pipeline);

    public void Dispose()
    {
        foreach (var variants in (Variant?[][])[_scene, _sceneReflections, _sceneProbesReflections, _sceneGBuffer,
            _masked, _resolve, _ambient])
            foreach (var variant in variants)
                if (variant is not null) _ctx.Renderer.DestroyPipeline(variant.Pipeline);
        foreach (var fallback in _fallback)
        {
            if (fallback is null) continue;
            _ctx.Renderer.DestroyComputePipeline(fallback.Shade);
            _ctx.Renderer.DestroyComputePipeline(fallback.Reset);
        }
        if (_fallbackPixels.IsValid) _ctx.Renderer.DestroyBuffer(_fallbackPixels);
        if (_fallbackCount.IsValid) _ctx.Renderer.DestroyBuffer(_fallbackCount);
    }

    private sealed record Variant(PipelineHandle Pipeline, BindGroupLayoutDesc Layout);

    private sealed record Fallback(ComputePipelineHandle Shade, ComputePipelineHandle Reset, BindGroupLayoutDesc Layout);
}
