using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Sdf;

// EXPERIMENT (#472): reflections traced from the ambient pass, and what an extra attachment costs
// the scene pass, chosen at startup by PARADISE_SDF_EXPERIMENT so one build measures every
// variant against main. Not for merging as it stands.
//
//   refl-half    reflection frames write the half-float G-buffer; the ambient pass traces them
//   refl-exact   the same with the normal in full precision (Rgba32Float + Rgba16Float)
//   refl-refold  half-float G-buffer; the ambient pass folds the field again where it traces
//   zero1, zero2 frames without probes or reflections run the plain program with one or two
//                extra Rgba16Float attachments holding zeros, and no ambient pass
public sealed partial class SdfSceneFeature
{
    private const string ExperimentVariable = "PARADISE_SDF_EXPERIMENT";

    private readonly Experiment? _experiment;
    private Variant? _experimentScene;
    private Variant? _experimentAmbient;

    private sealed record Experiment(
        bool Zero, TextureFormat[] Formats, string[] Targets,
        Variant? SceneReflections, Variant? SceneProbesReflections,
        Variant? AmbientReflections, Variant? AmbientProbesReflections);

    private Experiment? CreateExperiment(string? mode)
    {
        const TextureFormat Half = TextureFormat.Rgba16Float;
        switch (mode)
        {
            case null or "" or "main":
                return null;
            case "zero1" or "zero2":
            {
                var count = mode == "zero1" ? 1 : 2;
                var formats = count == 1 ? new[] { Half } : new[] { Half, Half };
                var scene = ExperimentScene($"Shaders.sdfExpSceneZero{count}", formats);
                return new Experiment(true, formats, count == 1 ? ["SdfExpZero1"] : ["SdfExpZero1", "SdfExpZero2"],
                    scene, null, null, null);
            }
            case "refl-half" or "refl-refold" or "refl-exact":
            {
                var exact = mode == "refl-exact";
                var formats = exact ? new[] { TextureFormat.Rgba32Float, Half } : new[] { Half, Half };
                var suffix = exact ? "Exact" : "";
                var ambientSuffix = mode switch { "refl-exact" => "Exact", "refl-refold" => "Refold", _ => "" };
                return new Experiment(false, formats,
                    exact ? ["SdfExpSurface", "SdfExpWeights"] : ["SdfExpToIrradiance", "SdfExpToSharp"],
                    ExperimentScene($"Shaders.sdfExpSceneTraced{suffix}", formats),
                    ExperimentScene($"Shaders.sdfExpSceneProbesTraced{suffix}", formats),
                    ExperimentAmbient($"Shaders.sdfExpAmbientReflections{ambientSuffix}", probes: false),
                    ExperimentAmbient($"Shaders.sdfExpAmbientProbesReflections{ambientSuffix}", probes: true));
            }
            default:
                throw new InvalidOperationException($"{ExperimentVariable}: unknown experiment '{mode}'.");
        }
    }

    private Variant ExperimentScene(string name, TextureFormat[] formats)
    {
        var program = SdfContext.LoadProgram(name);
        SdfUniformLayout.ValidateScene(program, probes: false);
        var pipeline = _ctx.Renderer.CreatePipeline(program, SdfTargets.HdrFormat,
            depthStencilFormat: SdfTargets.DepthFormat, depthWriteEnabled: true, depthCompare: CompareFunction.Always,
            additionalColorFormats: formats);
        return new Variant(pipeline, SdfContext.FindGroup(program, 0));
    }

    private Variant ExperimentAmbient(string name, bool probes)
    {
        var program = SdfContext.LoadProgram(name);
        SdfUniformLayout.ValidateScene(program, probes);
        var pipeline = _ctx.Renderer.CreatePipeline(program, SdfTargets.HdrFormat, blend: BlendMode.Additive);
        return new Variant(pipeline, SdfContext.FindGroup(program, 0));
    }

    private void SetupExperiment(Experiment experiment, FrameGraph graph, GraphTexture hdr, GraphTexture depth,
        GraphBinding frameUniforms, GraphBinding shapes, GraphTexture probes)
    {
        _experimentScene = experiment.Zero || !UsedProbes ? experiment.SceneReflections! : experiment.SceneProbesReflections!;
        var scenePass = graph.AddRasterPass("Sdf.Scene", RenderPassEvent.Opaque)
            .Color(0, hdr, LoadOp.Clear, clear: new ColorRgba(0f, 0f, 0f, 1f))
            .Depth(depth, LoadOp.Clear, clear: 1f)
            .BindGroup(0, "SdfScene", _experimentScene.Layout, [frameUniforms, shapes]);
        var targets = new GraphTexture[experiment.Targets.Length];
        for (var i = 0; i < targets.Length; i++)
        {
            _ctx.Targets.Ensure(experiment.Targets[i], _ctx.FrameTarget(experiment.Formats[i]));
            targets[i] = graph.Texture(experiment.Targets[i]);
            scenePass.Color(i + 1, targets[i], LoadOp.Clear, clear: default);
        }
        scenePass.Record(this, RecordExperimentScene, 0);
        if (experiment.Zero) return;

        _experimentAmbient = UsedProbes ? experiment.AmbientProbesReflections! : experiment.AmbientReflections!;
        var ambientPass = graph.AddRasterPass("Sdf.Ambient", RenderPassEvent.Opaque, offset: 1)
            .Color(0, hdr, LoadOp.Load);
        var depthBinding = GraphBinding.Texture(4, depth);
        var first = GraphBinding.Texture(5, targets[0]);
        var second = GraphBinding.Texture(6, targets[1]);
        if (UsedProbes)
        {
            ambientPass.BindGroup(0, "SdfExpAmbientProbes", _experimentAmbient.Layout,
            [
                frameUniforms, shapes,
                GraphBinding.Texture(2, probes),
                GraphBinding.Buffer(3, _ctx.GiUniforms, 0, SdfContext.GiBytes),
                depthBinding, first, second,
            ]);
        }
        else
        {
            ambientPass.BindGroup(0, "SdfExpAmbient", _experimentAmbient.Layout, [frameUniforms, shapes, depthBinding, first, second]);
        }
        ambientPass.Record(this, RecordExperimentAmbient, 0);
    }

    private static void RecordExperimentScene(SdfSceneFeature self, ref PassRecording pass, int _) =>
        SdfContext.DrawFullscreen(ref pass, self._experimentScene!.Pipeline);

    private static void RecordExperimentAmbient(SdfSceneFeature self, ref PassRecording pass, int _) =>
        SdfContext.DrawFullscreen(ref pass, self._experimentAmbient!.Pipeline);

    private void DisposeExperiment()
    {
        if (_experiment is null) return;
        foreach (var variant in new[]
                 {
                     _experiment.SceneReflections, _experiment.SceneProbesReflections,
                     _experiment.AmbientReflections, _experiment.AmbientProbesReflections,
                 })
        {
            if (variant is not null) _ctx.Renderer.DestroyPipeline(variant.Pipeline);
        }
    }
}
