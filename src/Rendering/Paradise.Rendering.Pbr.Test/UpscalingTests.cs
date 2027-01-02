using System.Numerics;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>When the temporal upscaler runs, what it takes the place of and what starts it over (#654). No test here needs a GPU.</summary>
public class UpscalingTests
{
    private sealed class Rig : IDisposable
    {
        public readonly ResourceTrackingRenderer Backend = new();
        public readonly PbrRenderer Pbr;
        public PbrScene Scene;
        public UpscalingFeature Upscaling => Pbr.Pipeline.Find<UpscalingFeature>()!;
        public TemporalAntiAliasingFeature Taa => Pbr.Pipeline.Find<TemporalAntiAliasingFeature>()!;

        public Rig(float scale = PbrUpscaling.Quality)
        {
            Pbr = new PbrRenderer(Backend, new FeatureSwitches(), 1280, 720);
            Scene = new RenderScaleScene(Pbr, ScaleEffects.None).Scene;
            Scene.Upscaling.Scale = scale;
        }

        public void Draw(int frames = 1)
        {
            for (var i = 0; i < frames; i++) Pbr.RenderFrame(Scene);
        }

        public bool Ran(string pass) => Pbr.LastPassNames.Contains(pass);
        public void Dispose() => Pbr.Dispose();
    }

    [Test]
    [Arguments(1920u, 1080u, 1f, 8u)]
    [Arguments(1920u, 1080u, 1.5f, 18u)]
    [Arguments(1920u, 1080u, 2f, 32u)]
    [Arguments(1279u, 719u, 1.5f, 18u)]
    [Arguments(1920u, 1080u, 1.7f, 23u)]
    [Arguments(1920u, 1080u, 4f, 128u)]
    public async Task the_jitter_has_eight_positions_an_output_pixel(uint width, uint height, float scale, uint count)
    {
        var output = new FrameSize(width, height);
        var samples = AntiAliasingMath.SampleCountFor(PbrUpscaling.RenderSize(output, scale), output);
        await Assert.That(samples).IsEqualTo(count);
        var positions = Enumerable.Range(0, (int)samples).Select(i => AntiAliasingMath.Jitter((uint)i, samples)).ToArray();
        await Assert.That(positions.Distinct().Count()).IsEqualTo((int)count);
        await Assert.That(AntiAliasingMath.Jitter(samples, samples)).IsEqualTo(positions[0]);
        await Assert.That(positions.All(p => MathF.Abs(p.X) <= 0.5f && MathF.Abs(p.Y) <= 0.5f)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task a_lower_scale_turns_it_on_in_the_place_of_taa(bool taa)
    {
        using var rig = new Rig();
        rig.Scene.Taa.Enabled = taa;
        var projection = rig.Scene.Camera.Projection;
        rig.Draw(3);
        await Assert.That(rig.Ran("Upscaling.Prepare") && rig.Ran("Upscaling.Resolve") && rig.Ran("MotionVectors.Geometry")).IsTrue();
        await Assert.That(rig.Ran("Taa.Resolve") || rig.Ran("Upscaling.Stretch")).IsFalse();
        await Assert.That(rig.Upscaling.HistoryReady).IsTrue();
        await Assert.That(rig.Upscaling.JitterPixels).IsEqualTo(AntiAliasingMath.Jitter(2, 18));
        await Assert.That(rig.Taa.JitterPixels).IsEqualTo(Vector2.Zero);
        await Assert.That(rig.Scene.Camera.Projection).IsEqualTo(projection);

        rig.Scene.Upscaling.Filter = PbrUpscalingFilter.PlainStretch;
        rig.Draw(3);
        await Assert.That(rig.Ran("Upscaling.Stretch")).IsTrue();
        await Assert.That(rig.Ran("Upscaling.Resolve")).IsFalse();
        await Assert.That(rig.Ran("Taa.Resolve")).IsEqualTo(taa);
        await Assert.That(rig.Upscaling.JitterPixels).IsEqualTo(Vector2.Zero);

        rig.Scene.Upscaling = new PbrUpscaling();
        rig.Draw(3);
        await Assert.That(rig.Pbr.LastPassNames.Any(name => name.StartsWith("Upscaling", StringComparison.Ordinal))).IsFalse();
        await Assert.That(rig.Ran("Taa.Resolve")).IsEqualTo(taa);
        if (taa) await Assert.That(rig.Taa.JitterPixels).IsEqualTo(AntiAliasingMath.Jitter(2));
    }

    [Test]
    public async Task without_motion_it_is_the_plain_stretch_and_the_camera_stays_still()
    {
        using var rig = new Rig();
        rig.Scene.Taa.Enabled = true;
        rig.Draw(3);
        foreach (var needed in new[] { PbrFeatures.MotionVectors.Id, PbrFeatures.Scene.Id })
        {
            rig.Pbr.Switches.Set(needed, false);
            rig.Draw();
            await Assert.That(rig.Ran("Upscaling.Resolve") || rig.Ran("Taa.Resolve")).IsFalse();
            await Assert.That(rig.Upscaling.JitterPixels).IsEqualTo(Vector2.Zero);
            if (needed == PbrFeatures.MotionVectors.Id) await Assert.That(rig.Ran("Upscaling.Stretch")).IsTrue();
            rig.Pbr.Switches.Set(needed, true);
            rig.Draw();
            await Assert.That(rig.Ran("Upscaling.Resolve")).IsTrue();
            await Assert.That(rig.Upscaling.HistoryReady).IsFalse();
            rig.Draw();
            await Assert.That(rig.Upscaling.HistoryReady).IsTrue();
        }
        // Temporal antialiasing's own switch is not this one's.
        rig.Pbr.Switches.Set(PbrFeatures.TemporalAntiAliasing.Id, false);
        rig.Draw();
        await Assert.That(rig.Ran("Upscaling.Resolve")).IsTrue();
    }

    [Test]
    [Arguments("cut")]
    [Arguments("reset")]
    [Arguments("resize")]
    [Arguments("scale")]
    [Arguments("scene")]
    [Arguments("switch")]
    [Arguments("filter")]
    [Arguments("settings")]
    public async Task what_breaks_the_sequence_starts_it_over(string what)
    {
        using var rig = new Rig();
        rig.Draw(5);
        await Assert.That(rig.Upscaling.HistoryReady).IsTrue();
        switch (what)
        {
            case "cut": rig.Scene.TemporalHistoryVersion++; break;
            case "reset": rig.Upscaling.ResetHistory(); break;
            case "resize": rig.Pbr.Resize(1000, 700); break;
            case "scale": rig.Scene.Upscaling.Scale = PbrUpscaling.Performance; break;
            case "scene": rig.Scene = new RenderScaleScene(rig.Pbr, ScaleEffects.None).Scene; rig.Scene.Upscaling.Scale = PbrUpscaling.Quality; break;
            case "switch":
                rig.Pbr.Switches.Set(PbrFeatures.Upscaling.Id, false);
                rig.Draw();
                await Assert.That(rig.Pbr.RenderSize).IsEqualTo(rig.Pbr.OutputSize);
                rig.Pbr.Switches.Set(PbrFeatures.Upscaling.Id, true);
                break;
            case "filter":
                rig.Scene.Upscaling.Filter = PbrUpscalingFilter.PlainStretch;
                rig.Draw();
                rig.Scene.Upscaling.Filter = PbrUpscalingFilter.Temporal;
                break;
            case "settings": rig.Scene.Taa.HistoryWeight = 0.8f; break;
        }
        rig.Draw();
        await Assert.That(rig.Upscaling.HistoryReady).IsFalse();
        await Assert.That(rig.Upscaling.JitterPixels).IsEqualTo(AntiAliasingMath.Jitter(0));
        rig.Draw();
        await Assert.That(rig.Upscaling.HistoryReady).IsTrue();
    }

    /// <summary>The sky and blended surfaces move by the camera's matrices, which the upscaler keeps itself: a reset of the motion
    /// vectors alone must reach them too.</summary>
    [Test]
    public async Task resetting_the_motion_vectors_alone_drops_the_history()
    {
        using var rig = new Rig();
        rig.Draw(5);
        rig.Pbr.Pipeline.Find<MotionVectorsFeature>()!.ResetHistory();
        rig.Draw();
        await Assert.That(rig.Upscaling.HistoryReady).IsFalse();
        rig.Draw();
        await Assert.That(rig.Upscaling.HistoryReady).IsTrue();
    }

    [Test]
    public async Task settings_it_does_not_read_do_not_start_it_over()
    {
        using var rig = new Rig();
        rig.Draw(3);
        rig.Scene.Taa.JitterScale = 0.5f;
        rig.Scene.Taa.Enabled = true;
        rig.Draw();
        await Assert.That(rig.Upscaling.HistoryReady).IsTrue();
        await Assert.That(rig.Upscaling.JitterPixels).IsEqualTo(AntiAliasingMath.Jitter(3, 18));
    }

    [Test]
    public async Task a_dropped_frame_uses_no_sample_and_leaves_no_history()
    {
        using var rig = new Rig();
        var jitter = new List<Vector2>();
        var ready = new List<bool>();
        foreach (var dropped in new[] { true, false, false, true, false })
        {
            rig.Backend.SubmissionsToDrop = dropped ? 1 : 0;
            rig.Draw();
            jitter.Add(rig.Upscaling.JitterPixels);
            ready.Add(rig.Upscaling.HistoryReady);
        }
        await Assert.That(jitter.SequenceEqual(new uint[] { 0, 0, 1, 2, 2 }.Select(i => AntiAliasingMath.Jitter(i, 18)))).IsTrue();
        await Assert.That(ready.SequenceEqual([false, false, true, true, true])).IsTrue();
    }

    [Test]
    public async Task it_stays_within_what_a_browser_offers()
    {
        foreach (var name in new[] { "Shaders.upscalePrepare", "Shaders.upscale", "Shaders.upscalePrepareHistory", "Shaders.upscaleHistory" })
        {
            var entries = ShaderPrograms.FindGroup(ShaderPrograms.Load(name), 0).Entries;
            var storage = entries.Where(entry => entry.Type == BindingResourceType.StorageTexture).ToArray();
            // WebGPU's default limits: four storage textures and sixteen sampled ones a stage.
            await Assert.That(storage.Length).IsBetween(1, 4);
            await Assert.That(entries.Count(entry => entry.Type is BindingResourceType.SampledTexture or BindingResourceType.UnfilterableFloatTexture)).IsLessThanOrEqualTo(16);
            foreach (var entry in storage)
            {
                await Assert.That(entry.StorageFormat).IsEqualTo(TextureFormat.Rgba16Float);
                await Assert.That(entry.Access).IsEqualTo(StorageTextureAccess.WriteOnly);
            }
        }
    }
}
