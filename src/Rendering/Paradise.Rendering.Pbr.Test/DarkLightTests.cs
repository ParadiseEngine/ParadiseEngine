using System.Numerics;
using System.Runtime.InteropServices;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Lights of zero intensity or color are left out of the frame, for every feature at once, and the picture is the
/// one they were in.</summary>
public class DarkLightTests
{
    private const uint Size = 128;

    // Adds nothing to any sum that is not zero and encodes to zero on its own, yet is not zero: such a light goes through
    // the whole frame, as a dark one did before it was left out.
    private const float Faint = 1e-20f;

    private static IReadbackRenderer? Backend()
    {
        try { return TestBackend.CreateHeadless(Size, Size); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter available: {error.Message}");
            return null;
        }
    }

    private static PbrScene Room(PbrRenderer pbr)
    {
        var eye = new Vector3(4, 4, 6);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                Position = eye,
                View = PbrMath.LookAt(eye, new Vector3(0, 0.5f, 0), Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 3, 1, 0.1f, 60),
            },
            Ambient = new PbrAmbient { Sky = new Vector3(0.05f), Equator = new Vector3(0.05f), Ground = new Vector3(0.05f), Flat = true },
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
        };
        var (vertices, indices) = Procedural.UnitCube();
        var mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, pbr.Materials.AddDefaultMaterial(new Vector4(0.7f, 0.7f, 0.7f, 1), roughness: 0.4f))]);
        scene.Instances.Add(new PbrInstance { Mesh = mesh, Model = Matrix4x4.CreateScale(10, 0.1f, 10) * Matrix4x4.CreateTranslation(0, -0.05f, 0) });
        scene.Instances.Add(new PbrInstance { Mesh = mesh, Model = Matrix4x4.CreateScale(0.8f, 1.6f, 0.8f) * Matrix4x4.CreateTranslation(0, 0.8f, 0) });
        return scene;
    }

    /// <summary>Six lit lights, each behind two dark ones, two more of them shadowed; <paramref name="dark"/> is what the dark
    /// ones' color and intensity are.</summary>
    private static void Light(PbrScene scene, Func<int, (Vector3 Color, float Intensity)> dark)
    {
        for (var i = 0; i < 6; i++)
        {
            for (var d = 0; d < 2; d++)
            {
                var (color, intensity) = dark(i * 2 + d);
                scene.Lights.Add(new PbrLight
                {
                    Type = (PbrLightType)((i + d) % 3), Position = new Vector3(i - 3, 3, d * 2 - 1), Direction = Vector3.Normalize(new Vector3(0.3f, 1, d)),
                    Color = color, Intensity = intensity, Range = d == 0 ? 8 : 0, SpotOuterDegrees = 70, CastsShadows = i < 2 && d == 0,
                    ShadowResolution = 128,
                });
            }
            scene.Lights.Add(new PbrLight
            {
                Type = (PbrLightType)(i % 3), Position = new Vector3(2 - i, 3, 1.5f), Direction = Vector3.Normalize(new Vector3(-0.5f, 1, 0.3f)),
                Color = new Vector3(1, 0.8f, 0.6f), Intensity = i % 3 == 0 ? 0.3f : 4, Range = 9, SpotOuterDegrees = 70, CastsShadows = i < 3,
                ShadowResolution = 256,
            });
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task leaving_dark_lights_out_changes_no_pixel(bool fogAndGi, bool withoutCulling)
    {
        using var backend = Backend();
        if (backend is null) return;
        byte[] Render(Func<int, (Vector3, float)> dark, out int binned)
        {
            using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            if (withoutCulling) pbr.Switches.Set(PbrFeatures.LightCulling.Id, false);
            var scene = Room(pbr);
            Light(scene, dark);
            if (fogAndGi)
            {
                scene.Fog = new PbrFog { Enabled = true, Density = 0.05f };
                pbr.Pipeline.Find<ProbeGiFeature>()!.Settings = new PbrGi
                {
                    Enabled = true, RaysPerProbe = 64,
                    Volume = new PbrProbeVolume(new Vector3(-3, 0.3f, -3), new Vector3(1.5f, 1, 1.5f), 5, 3, 5),
                };
                pbr.BuildTraceGeometry();
            }
            for (var frame = 0; frame < 4; frame++) pbr.RenderFrame(scene);
            binned = pbr.Pipeline.Find<LightCullingFeature>()!.LightsForTest.Length;
            return (byte[])backend.ReadbackColor(out _, out _).Clone();
        }

        var drawn = Render(_ => (Vector3.One, Faint), out var all);
        var left = Render(i => i % 2 == 0 ? (Vector3.One, 0) : (Vector3.Zero, 5), out var lit);
        var bright = Render(_ => (Vector3.One, 0.2f), out _);
        await Assert.That(left.AsSpan().SequenceEqual(drawn)).IsTrue();
        await Assert.That(left.AsSpan().SequenceEqual(bright)).IsFalse();
        if (!withoutCulling) await Assert.That((all, lit)).IsEqualTo((18, 6));
    }

    /// <summary>The sky's reflection shows its sun in the first directional light's direction whatever its intensity, so a dark
    /// one still gives it, from past the lights and the shadow views.</summary>
    [Test]
    public async Task a_dark_sun_keeps_its_place_in_the_sky_s_reflection()
    {
        using var backend = Backend();
        if (backend is null) return;
        byte[] Render(float sun, Vector3 direction, bool listed = true)
        {
            using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            var scene = Room(pbr);
            scene.HasSkyBackground = scene.SkyReflections = scene.SkySunEnabled = true;
            scene.SkyTopColor = scene.SkyHorizonColor = new Vector3(0.1f, 0.2f, 0.4f);
            scene.SkySunDirection = Vector3.Normalize(new Vector3(-4, 3.5f, -6));
            scene.SkySunColorEnergy = Vector3.One;
            scene.SkySunSizeCos = 0.99f;
            scene.SkySunAngleMaxCos = 0.8f;
            if (listed) scene.Lights.Add(new PbrLight { Direction = direction, Intensity = sun });
            scene.Lights.Add(new PbrLight { Type = PbrLightType.Point, Position = new Vector3(2, 3, 2), Range = 9, Intensity = 4, CastsShadows = true });
            scene.Lights.Add(new PbrLight { Direction = Vector3.Normalize(new Vector3(-1, 0.4f, 0)), Intensity = 0.2f });
            pbr.RenderFrame(scene);
            return (byte[])backend.ReadbackColor(out _, out _).Clone();
        }

        // Where the camera sees the floor reflect it.
        var ahead = Vector3.Normalize(new Vector3(-4, 3.5f, -6));
        var dark = Render(0, ahead);
        await Assert.That(dark.AsSpan().SequenceEqual(Render(Faint, ahead))).IsTrue();
        await Assert.That(dark.AsSpan().SequenceEqual(Render(0, ahead, listed: false))).IsFalse();
    }

    [Test]
    public async Task dark_lights_take_no_place_in_the_budget_and_shadows_still_name_the_scene_s_light()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16) { LightBudget = 3 };
        var scene = Room(pbr);
        // More dark lights than any frame shades.
        const int dark = FrameUniformsGpu.MaxSceneLights + 10;
        for (var i = 0; i < dark; i++) scene.Lights.Add(new PbrLight { Type = PbrLightType.Point, Range = 5, Intensity = 0, CastsShadows = true });
        for (var i = 0; i < 4; i++)
            scene.Lights.Add(new PbrLight { Type = PbrLightType.Spot, Position = new Vector3(i, 3, 0), Range = 5, CastsShadows = i == 2 });
        pbr.RenderFrame(scene);

        var shadows = pbr.Pipeline.Find<ShadowFeature>()!;
        var lighting = pbr.Pipeline.Find<FrameLightingFeature>()!;
        await Assert.That(pbr.LastDroppedLights).IsEqualTo(1);
        await Assert.That(pbr.Pipeline.Find<LightCullingFeature>()!.LightsForTest.Length).IsEqualTo(3);
        await Assert.That(shadows.Views.Select(view => view.LightIndex)).IsEquivalentTo(new[] { dark + 2 });
        await Assert.That(shadows.LightsWithoutShadow).IsEqualTo(0);
        await Assert.That(Enumerable.Range(0, 3).Select(slot => lighting.LightForTest(slot).SpotAngles.Z)).IsEquivalentTo(new[] { -1f, -1f, 0f });
        await Assert.That(lighting.LightForTest(2).PositionAndType.X).IsEqualTo(2f);

        foreach (var light in scene.Lights) light.Intensity = 0;
        pbr.RenderFrame(scene);
        await Assert.That(pbr.LastDroppedLights).IsEqualTo(0);
        await Assert.That(shadows.Views.Count).IsEqualTo(0);
        var uniforms = backend.Buffers.Single(entry => entry.Value.Name == "PbrFrameUniforms").Key;
        await Assert.That(MemoryMarshal.Read<FrameUniformsGpu>(backend.BufferData[uniforms]).AmbientEquator.W).IsEqualTo(0f);
    }

    /// <summary>In a full atlas a dark light's room would go to the others, and back when it returns: each change redraws
    /// them. It keeps its place, so nothing moves.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task a_flickering_light_moves_no_tile_of_a_full_atlas(bool share)
    {
        using var pbr = new PbrRenderer(new ResourceTrackingRenderer(), new FeatureSwitches(), 16, 16);
        var shadows = pbr.Pipeline.Find<ShadowFeature>()!;
        shadows.AtlasSize = 2048;
        shadows.ShareAtlas = share;
        var scene = Room(pbr);
        for (var i = 0; i < 11; i++)
            scene.Lights.Add(new PbrLight { Type = PbrLightType.Point, Position = new Vector3(i % 4, 3, i / 4), Range = 12, CastsShadows = true, ShadowResolution = 512 });
        pbr.RenderFrame(scene);
        var tiles = shadows.Views.Where(view => view.LightIndex != 1).ToArray();
        var all = shadows.Views.Count;
        await Assert.That(all - tiles.Length).IsEqualTo(6);
        for (var cycle = 0; cycle < 3; cycle++)
        {
            scene.Lights[1].Intensity = 0;
            pbr.RenderFrame(scene);
            await Assert.That(shadows.Views.ToArray()).IsEquivalentTo(tiles);
            await Assert.That(shadows.CacheStatistics.RedrawnViews).IsEqualTo(0);
            scene.Lights[1].Intensity = 1;
            pbr.RenderFrame(scene);
            await Assert.That(shadows.CacheStatistics.KeptViews).IsEqualTo(all);
        }

        scene.Lights[1].Intensity = 0;
        for (var frame = 0; frame <= ShadowFeature.HeldFrames; frame++) pbr.RenderFrame(scene);
        await Assert.That(shadows.Views.ToArray().SequenceEqual(tiles)).IsFalse();
    }
}
