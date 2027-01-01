using System.Numerics;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>A feature creates its pipelines in the first frame that draws with them (#652), or when the host warms it up.</summary>
public class OnDemandPipelineTests
{
    private static readonly string[] s_exposure = ["logLuminanceFragment", "reduceLuminanceFragment", "adaptExposureFragment", "applyExposureFragment"];
    private static readonly string[] s_bloom = ["brightFragment", "downsampleFragment", "upsampleFragment"];
    private static readonly string[] s_postEffects =
    [
        "depthOfFieldFragment", "motionBlurFragment", "colorGradingFragment", "lensDistortionFragment", "chromaticAberrationFragment",
        "vignetteFragment", "filmGrainFragment", "sharpeningFragment",
    ];

    private static string[] FragmentEntries(ResourceTrackingRenderer backend) =>
        [.. backend.Pipelines.Keys.Select(pipeline => backend.PipelineFragmentEntry[pipeline]).OfType<string>()];

    private static string?[] Programs(ResourceTrackingRenderer backend) =>
        [.. backend.Pipelines.Values.Concat(backend.ComputePipelines.Values).Select(program => program.Name)];

    private static PbrScene Scene(PbrRenderer pbr)
    {
        var (vertices, indices) = Procedural.UnitCube();
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(new Vector3(0, 1, 6), Vector3.Zero, Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 3f, 1f, 0.1f, 100f),
                Position = new Vector3(0, 1, 6),
            },
        };
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, pbr.Materials.AddDefaultMaterial(Vector4.One))]) });
        return scene;
    }

    private static void EnableEffects(PbrScene scene)
    {
        scene.Exposure = new PbrExposure { Enabled = true, Automatic = true };
        scene.Bloom = new PbrBloom { Enabled = true };
        scene.DepthOfField = new PbrDepthOfField { Enabled = true };
        scene.MotionBlur = new PbrMotionBlur { Enabled = true };
        scene.ColorGrading = new PbrColorGrading { Enabled = true };
        scene.LensDistortion = new PbrLensDistortion { Enabled = true };
        scene.ChromaticAberration = new PbrChromaticAberration { Enabled = true };
        scene.Vignette = new PbrVignette { Enabled = true };
        scene.FilmGrain = new PbrFilmGrain { Enabled = true };
        scene.Sharpening = new PbrSharpening { Enabled = true };
    }

    [Test]
    public async Task a_renderer_creates_no_pipeline_before_its_first_frame()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);

        await Assert.That(Programs(backend)).IsEmpty();
    }

    [Test]
    public async Task an_effect_creates_its_pipelines_in_the_first_frame_it_is_on_and_not_again()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 64, 64);
        var scene = Scene(pbr);
        string[] effects = [.. s_exposure, .. s_bloom, .. s_postEffects];

        scene.Bloom = new PbrBloom { Enabled = false };
        pbr.RenderFrame(scene);
        await Assert.That(FragmentEntries(backend).Intersect(effects)).IsEmpty();
        await Assert.That(Programs(backend)).DoesNotContain("Shaders.presentation");

        EnableEffects(scene);
        pbr.RenderFrame(scene);
        await Assert.That(effects.Except(FragmentEntries(backend))).IsEmpty();
        await Assert.That(Programs(backend)).Contains("Shaders.presentation");

        var created = backend.PipelineCreations.Count;
        pbr.RenderFrame(scene);
        await Assert.That(backend.PipelineCreations.Count).IsEqualTo(created);
    }

    [Test]
    public async Task reloading_a_program_replaces_the_pipelines_that_exist_and_creates_no_others()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 64, 64);
        var scene = Scene(pbr);
        scene.Bloom = new PbrBloom { Enabled = false };
        scene.Vignette = new PbrVignette { Enabled = true };
        pbr.RenderFrame(scene);
        var effects = backend.Pipelines.Where(entry => entry.Value.Name == "Shaders.postEffects").Select(entry => entry.Key).ToArray();
        await Assert.That(effects.Length).IsEqualTo(1);

        var bloom = ShaderPrograms.Load("Shaders.bloom") with { Name = "reloaded bloom" };
        pbr.ReloadEngineProgram("Shaders.bloom", bloom);
        pbr.ReloadEngineProgram("Shaders.postEffects", ShaderPrograms.Load("Shaders.postEffects") with { Name = "reloaded effects" });

        await Assert.That(backend.Pipelines.ContainsKey(effects[0])).IsFalse();
        var reloaded = backend.Pipelines.Where(entry => entry.Value.Name == "reloaded effects").Select(entry => entry.Key).ToArray();
        await Assert.That(reloaded.Length).IsEqualTo(1);
        await Assert.That(backend.PipelineFragmentEntry[reloaded[0]]).IsEqualTo("vignetteFragment");
        await Assert.That(Programs(backend)).DoesNotContain("reloaded bloom");

        // One created after the reload is created from the replacement.
        scene.Bloom = new PbrBloom { Enabled = true };
        pbr.RenderFrame(scene);
        await Assert.That(Programs(backend).Count(name => name == "reloaded bloom")).IsEqualTo(3);
        await Assert.That(Programs(backend)).DoesNotContain("Shaders.bloom");
    }

    [Test]
    public async Task warming_up_an_effect_leaves_its_first_frame_nothing_to_create()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 64, 64);
        var scene = Scene(pbr);
        scene.Bloom = new PbrBloom { Enabled = false };
        pbr.RenderFrame(scene);

        foreach (var feature in new[] { PbrFeatures.Bloom, PbrFeatures.Vignette, PbrFeatures.Composite, PbrFeatures.Presentation, PbrFeatures.TemporalAntiAliasing,
            PbrFeatures.MotionVectors })
            pbr.WarmUp(feature.Id);
        var created = backend.PipelineCreations.Count;
        await Assert.That(s_bloom.Except(FragmentEntries(backend))).IsEmpty();

        scene.Bloom = new PbrBloom { Enabled = true };
        scene.Vignette = new PbrVignette { Enabled = true };
        pbr.RenderFrame(scene);
        await Assert.That(backend.PipelineCreations.Count).IsEqualTo(created);

        pbr.WarmUp(PbrFeatures.Bloom.Id);
        pbr.WarmUp(new FeatureId("Test.NotThere"));
        await Assert.That(backend.PipelineCreations.Count).IsEqualTo(created);
    }

    [Test]
    public async Task every_feature_warms_up_and_releases_what_it_created()
    {
        string[] fixedPrograms =
        [
            "Shaders.sky", "Shaders.shadow", "Shaders.shadowClear", "Shaders.depthNormalPrepass", "Shaders.composite", "Shaders.presentation", "Shaders.lightCull", "Shaders.blit",
            "Shaders.occlusionDepth", "Shaders.occlusionCull", "Shaders.occluderDepth", "Shaders.instanceCompact", "Shaders.gpuCull",
            "Shaders.gpuDepthPyramid", "Shaders.motionVectors", "Shaders.ssr", "Shaders.rtao", "Shaders.probeTrace", "Shaders.probeBlend",
            "Shaders.probeUpdate", "Shaders.probeCarry", "Shaders.probeDebug", "Shaders.fog", "Shaders.fogScatter", "Shaders.fogAccumulate",
            "Shaders.fogApply", "Shaders.taa", "Shaders.stretch", "Shaders.upscalePrepare", "Shaders.upscale", "Shaders.exposure", "Shaders.bloom", "Shaders.fxaa",
        ];
        var backend = new ResourceTrackingRenderer { SupportsIndirectFirstInstance = true };
        using (var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16))
        {
            foreach (var feature in pbr.Pipeline.Features) pbr.WarmUp(feature.Definition.Id);
            await Assert.That(s_postEffects.Except(FragmentEntries(backend))).IsEmpty();
            await Assert.That(FragmentEntries(backend).Count(entry => entry.StartsWith("depthOfField", StringComparison.Ordinal))).IsEqualTo(4);
            await Assert.That(fixedPrograms.Except(Programs(backend))).IsEmpty();
            pbr.RenderFrame(Scene(pbr));
        }
        await Assert.That(backend.ResourceCount).IsEqualTo(0);
    }

    [Test]
    public async Task the_renderer_says_whether_its_last_frame_was_submitted()
    {
        var backend = new ResourceTrackingRenderer { SubmissionsToDrop = 1 };
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var scene = Scene(pbr);
        await Assert.That(pbr.LastFrameSubmitted).IsFalse();
        pbr.RenderFrame(scene);
        await Assert.That(pbr.LastFrameSubmitted).IsFalse();
        pbr.RenderFrame(scene);
        await Assert.That(pbr.LastFrameSubmitted).IsTrue();
    }
}
