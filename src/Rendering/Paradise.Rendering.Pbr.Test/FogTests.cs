using System.Numerics;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>The per-pixel march, which scenes opt into with <see cref="PbrFogIntegration.RayMarch"/>.</summary>
public class FogTests
{
    private const uint Size = 96;

    private static IReadbackRenderer? Backend()
    {
        try { return TestBackend.CreateHeadless(Size, Size); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter: {error.Message}");
            return null;
        }
    }

    private static PbrScene Scene() => new()
    {
        Camera = new PbrCamera
        {
            View = PbrMath.LookAt(new Vector3(0, 0, 2), Vector3.Zero, Vector3.UnitY),
            Projection = PbrMath.Orthographic(4, 1, 0.1f, 20),
            Position = new Vector3(0, 0, 2),
        },
        ClearColor = new ColorRgba(1, 1, 1, 1),
        Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
        Fog = new PbrFog
        {
            Enabled = true, Density = 0.2f, HeightFalloff = 0, MaxDistance = 4,
            Color = Vector3.Zero, LightScattering = false, Integration = PbrFogIntegration.RayMarch,
        },
    };

    [Test]
    public async Task phase_function_integrates_to_unit_scattering()
    {
        foreach (var anisotropy in new[] { -0.7f, 0f, 0.7f })
        {
            double integral = 0;
            const int slices = 8192;
            for (var i = 0; i < slices; i++)
                integral += FogMath.HenyeyGreenstein(-1f + (i + 0.5f) * 2f / slices, anisotropy);
            integral *= 4 * Math.PI / slices;
            await Assert.That(integral).IsEqualTo(1.0).Within(0.0001);
        }
    }

    [Test]
    public async Task extinction_composes_across_independent_ray_segments()
    {
        await Assert.That(FogMath.Transmittance(0.3f, 3f) * FogMath.Transmittance(0.3f, 5f))
            .IsEqualTo(FogMath.Transmittance(0.3f, 8f)).Within(1e-6f);
        await Assert.That(FogMath.Transmittance(0, 100)).IsEqualTo(1f);
        await Assert.That(FogMath.Transmittance(100, 100)).IsEqualTo(0f);
    }

    [Test]
    public async Task gpu_homogeneous_fog_matches_beer_lambert_and_switches_retract()
    {
        using var backend = Backend();
        if (backend is null) return;
        var switches = new FeatureSwitches();
        using var pbr = new PbrRenderer(backend, switches, Size, Size);
        var scene = Scene();
        pbr.RenderFrame(scene);
        var fogged = backend.ReadbackColor(out _, out _).ToArray();
        var expected = ToSrgb(FogMath.Transmittance(0.2f, 4)) * 255;
        await Assert.That((float)fogged[((int)Size / 2 * (int)Size + (int)Size / 2) * 4]).IsEqualTo(expected).Within(2);
        await Assert.That(pbr.LastPassNames.Contains("Fog.Integrate")).IsTrue();
        switches.Set(PbrFeatures.Fog.Id, false);
        pbr.RenderFrame(scene);
        var off = backend.ReadbackColor(out _, out _).ToArray();
        await Assert.That(pbr.LastPassNames.Contains("Fog.Integrate")).IsFalse();
        await Assert.That(off[0]).IsEqualTo((byte)255);
        switches.Set(PbrFeatures.Fog.Id, true);
        scene.Fog = scene.Fog with { Density = 0 };
        pbr.RenderFrame(scene);
        await Assert.That(backend.ReadbackColor(out _, out _).AsSpan().SequenceEqual(off)).IsTrue();
        scene.Fog = scene.Fog with { Enabled = false, Density = 0.2f };
        pbr.RenderFrame(scene);
        await Assert.That(backend.ReadbackColor(out _, out _).AsSpan().SequenceEqual(off)).IsTrue();
    }

    [Test]
    public async Task local_volume_is_clipped_to_its_transformed_box()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene();
        scene.Fog = scene.Fog with { Density = 0, MaxDistance = 6, Steps = 96 };
        scene.FogVolumes.Add(new PbrFogVolume
        {
            Density = 1,
            Transform = Matrix4x4.CreateScale(1, 4, 2) * Matrix4x4.CreateTranslation(-1, 0, -1),
        });
        pbr.RenderFrame(scene);
        var pixels = backend.ReadbackColor(out _, out _).ToArray();
        var left = pixels[((int)Size / 2 * (int)Size + (int)Size / 4) * 4];
        var right = pixels[((int)Size / 2 * (int)Size + (int)Size * 3 / 4) * 4];
        await Assert.That((int)right - left).IsGreaterThan(80);
        await Assert.That(pbr.Pipeline.Find<RayMarchFogFeature>()!.VolumeCount).IsEqualTo(1);
        scene.FogVolumes.Clear();
        pbr.RenderFrame(scene);
        await Assert.That(backend.ReadbackColor(out _, out _)[((int)Size / 2 * (int)Size + (int)Size / 4) * 4])
            .IsEqualTo((byte)255);
    }

    [Test]
    public async Task directional_light_scattering_lights_an_empty_medium()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene();
        scene.ClearColor = new ColorRgba(0, 0, 0, 1);
        scene.Fog = scene.Fog with { LightScattering = true, Albedo = Vector3.One, Anisotropy = 0 };
        scene.Lights.Add(new PbrLight { Type = PbrLightType.Directional, Direction = -Vector3.UnitZ, Color = Vector3.UnitX, Intensity = 4 });
        pbr.RenderFrame(scene);
        var lit = backend.ReadbackColor(out _, out _).ToArray();
        await Assert.That(lit.Max()).IsEqualTo((byte)255);
        await Assert.That(lit.Where((_, i) => i % 4 != 3).Max()).IsGreaterThan((byte)80);
        scene.Fog = scene.Fog with { LightScattering = false };
        pbr.RenderFrame(scene);
        var dark = backend.ReadbackColor(out _, out _).ToArray();
        await Assert.That(dark.Where((_, i) => i % 4 != 3).Max()).IsEqualTo((byte)0);
    }

    private static float ToSrgb(float value) => value <= 0.0031308f ? value * 12.92f : 1.055f * MathF.Pow(value, 1f / 2.4f) - 0.055f;

    [Test]
    [Arguments(false, 33)]
    [Arguments(true, 33)]
    [Arguments(true, 90)]
    public async Task clustered_scattering_matches_all_lights_across_slices_and_outside_camera_depth(bool perspective, int slotsBefore)
    {
        using var backend = Backend();
        if (backend is null) return;
        var switches = new FeatureSwitches();
        using var pbr = new PbrRenderer(backend, switches, Size, Size);
        var scene = Scene();
        scene.ClearColor = new ColorRgba(0, 0, 0, 1);
        scene.Camera = scene.Camera with { Projection = perspective
            ? PbrMath.Perspective(MathF.PI / 3f, 1, 1f, 8f) : PbrMath.Orthographic(4f, 1, 1f, 8f) };
        scene.Fog = scene.Fog with
        {
            Density = 0.08f, MaxDistance = 12f, Steps = 96, LightScattering = true,
            Albedo = Vector3.One, Anisotropy = 0,
        };
        scene.Lights.Add(new PbrLight
        {
            Type = PbrLightType.Directional, Direction = -Vector3.UnitZ, Intensity = 0.1f,
        });
        // Perspective fog begins before near; both projections can march beyond far.
        scene.Lights.Add(new PbrLight
        {
            Type = PbrLightType.Point, Position = new Vector3(0, 0, 1.6f), Range = 0.3f, Intensity = 2f,
        });
        // No range: the scene pass bins it as a speck, the fog shades it everywhere, between the binned ones.
        scene.Lights.Add(new PbrLight
        {
            Type = PbrLightType.Point, Position = new Vector3(0.3f, 0.2f, -1f), Range = 0f, Intensity = 1f,
        });
        scene.Lights.Add(new PbrLight
        {
            Type = PbrLightType.Point, Position = new Vector3(0.75f, 0, -0.5f), Range = 1f, Intensity = 4f,
        });
        while (scene.Lights.Count < slotsBefore)
            scene.Lights.Add(new PbrLight { Type = PbrLightType.Point, Position = new Vector3(100), Range = 0.1f });
        scene.Lights.Add(new PbrLight
        {
            Type = PbrLightType.Point, Position = new Vector3(-0.75f, 0, -2f), Range = 1f, Intensity = 4f,
        });
        scene.Lights.Add(new PbrLight
        {
            Type = PbrLightType.Spot, Position = new Vector3(0, 0, -9f), Range = 2f, Intensity = 4f,
            Direction = -Vector3.UnitZ, SpotOuterDegrees = 150f,
        });
        pbr.RenderFrame(scene);
        var clustered = Pixels(backend);
        await Assert.That(pbr.Pipeline.Find<LightCullingFeature>()!.Active).IsTrue();
        switches.Set(PbrFeatures.LightCulling.Id, false);
        pbr.RenderFrame(scene);
        await Assert.That(Pixels(backend).SequenceEqual(clustered)).IsTrue();
        switches.Set(PbrFeatures.LightCulling.Id, true);
        pbr.RenderFrame(scene);
        await Assert.That(Pixels(backend).SequenceEqual(clustered)).IsTrue();
        // Sets split between masks and lists, the no-range light on either side of the split, merge to the same sum.
        var culling = pbr.Pipeline.Find<LightCullingFeature>()!;
        foreach (var maskedSlots in (int[])[0, 2, 3, 33])
        {
            culling.MaskedSlots = maskedSlots;
            pbr.RenderFrame(scene);
            await Assert.That(culling.HasLists).IsTrue();
            await Assert.That(Pixels(backend).SequenceEqual(clustered)).IsTrue().Because($"lists from slot {maskedSlots}");
        }
        culling.MaskedSlots = FroxelLightLayout.MaskedSlots;
        scene.Fog = scene.Fog with { LightScattering = false };
        pbr.RenderFrame(scene);
        var unlit = Pixels(backend);
        await Assert.That(clustered.Where((_, i) => i % 4 != 3).Max()).IsGreaterThan((byte)30);
        await Assert.That(unlit.Where((_, i) => i % 4 != 3).Max()).IsEqualTo((byte)0);
    }

    [Test]
    public async Task thin_local_volume_extinction_is_preserved_between_ray_samples()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene();
        scene.Fog = scene.Fog with { Density = 0, MaxDistance = 6, Steps = 1 };
        scene.FogVolumes.Add(new PbrFogVolume
        {
            Density = 100,
            Transform = Matrix4x4.CreateScale(1, 4, 0.01f) * Matrix4x4.CreateTranslation(-1, 0, -1),
        });
        pbr.RenderFrame(scene);
        var coarse = Pixels(backend, "thin-volume");
        await Assert.That((float)Pixel(coarse, Size / 4, Size / 2)).IsEqualTo(ToSrgb(MathF.Exp(-1)) * 255).Within(2);
        await Assert.That(Pixel(coarse, Size * 3 / 4, Size / 2)).IsEqualTo((byte)255);
        scene.Fog = scene.Fog with { Steps = 96 };
        pbr.RenderFrame(scene);
        await Assert.That((int)Pixel(Pixels(backend), Size / 4, Size / 2))
            .IsEqualTo(Pixel(coarse, Size / 4, Size / 2)).Within(2);
    }

    [Test]
    public async Task nonfinite_colors_are_sanitized_and_invalid_volume_transforms_are_rejected()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene();
        scene.Fog = scene.Fog with { Color = new Vector3(float.NaN, 0.2f, float.PositiveInfinity) };
        pbr.RenderFrame(scene);
        var sanitized = Pixels(backend);
        scene.Fog = scene.Fog with { Color = new Vector3(0, 0.2f, 0) };
        pbr.RenderFrame(scene);
        await Assert.That(Pixels(backend).SequenceEqual(sanitized)).IsTrue();
        var nonfinite = Matrix4x4.Identity;
        nonfinite.M11 = float.NaN;
        var projective = Matrix4x4.Identity;
        projective.M14 = 0.1f;
        foreach (var transform in new[] { Matrix4x4.CreateScale(0f), nonfinite, projective })
        {
            scene.FogVolumes.Clear();
            scene.FogVolumes.Add(new PbrFogVolume { Transform = transform });
            await Assert.That(() => pbr.RenderFrame(scene)).Throws<ArgumentException>();
        }
        // One more than a scene held before #621, which threw here.
        scene.FogVolumes.Clear();
        for (var i = 0; i <= FogMedium.InitialVolumes; i++) scene.FogVolumes.Add(new PbrFogVolume());
        pbr.RenderFrame(scene);
        await Assert.That(pbr.Pipeline.Find<RayMarchFogFeature>()!.VolumeCount).IsEqualTo(FogMedium.InitialVolumes + 1);
        await Assert.That(pbr.LastDroppedFogVolumes).IsEqualTo(0);
        scene.FogVolumes.Clear();
        pbr.RenderFrame(scene);
        await Assert.That(pbr.Pipeline.Find<RayMarchFogFeature>()!.VolumeCount).IsEqualTo(0);
    }

    private static void AddWall(PbrRenderer pbr, PbrScene scene, Matrix4x4? transform = null)
    {
        float[] vertices = [-4, -4, 0, 0, 0, 1, 0, 0, 1, 0, 0, 1,
            4, -4, 0, 0, 0, 1, 1, 0, 1, 0, 0, 1,
            4, 4, 0, 0, 0, 1, 1, 1, 1, 0, 0, 1,
            -4, 4, 0, 0, 0, 1, 0, 1, 1, 0, 0, 1];
        var material = pbr.Materials.AddDefaultMaterial(new Vector4(0.5f, 0.5f, 0.5f, 1), metallic: 0, roughness: 1);
        var primitive = pbr.UploadPrimitive(vertices, [0, 1, 2, 0, 2, 3], material);
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([primitive]), Model = transform ?? Matrix4x4.Identity });
    }

    [Test]
    public async Task opaque_depth_limits_fog_for_both_camera_projections()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene();
        scene.Ambient = new PbrAmbient { Flat = true, Sky = Vector3.One };
        AddWall(pbr, scene);
        foreach (var perspective in new[] { false, true })
        {
            scene.Camera = scene.Camera with { Projection = perspective
                ? PbrMath.Perspective(MathF.PI / 3, 1, 0.1f, 20) : PbrMath.Orthographic(4, 1, 0.1f, 20) };
            scene.Fog = scene.Fog with { Enabled = false };
            pbr.RenderFrame(scene);
            var baseline = ToLinear(Pixel(Pixels(backend), Size / 2, Size / 2));
            await Assert.That(baseline).IsGreaterThan(0.1f);
            foreach (var maximum in new[] { 1f, 10f })
            {
                scene.Fog = scene.Fog with { Enabled = true, Density = 0.4f, StartDistance = 0.5f, MaxDistance = maximum };
                pbr.RenderFrame(scene);
                var length = MathF.Min(maximum, perspective ? 2f : 1.9f) - 0.5f;
                await Assert.That(ToLinear(Pixel(Pixels(backend), Size / 2, Size / 2)))
                    .IsEqualTo(baseline * MathF.Exp(-0.4f * length)).Within(0.01f);
            }
        }
    }

    [Test]
    public async Task height_falloff_matches_density_at_each_orthographic_ray()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene();
        scene.Fog = scene.Fog with { HeightFalloff = 1 };
        pbr.RenderFrame(scene);
        var pixels = Pixels(backend);
        foreach (var y in new[] { Size / 4, Size * 3 / 4 })
        {
            var worldY = (1 - 2 * (y + 0.5f) / Size) * 2;
            var expected = ToSrgb(MathF.Exp(-0.2f * MathF.Exp(-worldY) * 4)) * 255;
            await Assert.That((float)Pixel(pixels, Size / 2, y)).IsEqualTo(expected).Within(2);
        }
    }

    [Test]
    public async Task fog_chains_with_aa_and_bloom_and_survives_resize_and_switches()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene();
        scene.Taa = new PbrTaa { Enabled = true };
        scene.Fxaa = new PbrFxaa { Enabled = true };
        scene.Bloom = new PbrBloom { Enabled = true, Threshold = 2 };
        foreach (var size in new[] { Size, 97u, Size })
        {
            backend.Resize(size, size);
            pbr.Resize(size, size);
            for (var i = 0; i < 3; i++) pbr.RenderFrame(scene);
            var pixels = backend.ReadbackColor(out var width, out var height);
            await Assert.That(width).IsEqualTo(size);
            await Assert.That(height).IsEqualTo(size);
            await Assert.That((float)Pixel(pixels, size / 2, size / 2, size))
                .IsEqualTo(ToSrgb(MathF.Exp(-0.8f)) * 255).Within(2);
            var passes = pbr.LastPassNames.ToList();
            await Assert.That(passes.IndexOf("Fog.Integrate")).IsGreaterThan(-1);
            await Assert.That(passes.IndexOf("Taa.Resolve")).IsGreaterThan(passes.IndexOf("Fog.Integrate"));
            await Assert.That(passes.FindIndex(name => name.StartsWith("Bloom.", StringComparison.Ordinal)))
                .IsGreaterThan(passes.IndexOf("Taa.Resolve"));
        }
        pbr.Switches.Set(PbrFeatures.Fog.Id, false);
        pbr.RenderFrame(scene);
        await Assert.That(pbr.LastPassNames.Contains("Fog.Integrate")).IsFalse();
        await Assert.That(Pixel(Pixels(backend), Size / 2, Size / 2)).IsEqualTo((byte)255);
        pbr.Switches.Set(PbrFeatures.Fog.Id, true);
        pbr.RenderFrame(scene);
        await Assert.That((float)Pixel(Pixels(backend), Size / 2, Size / 2))
            .IsEqualTo(ToSrgb(MathF.Exp(-0.8f)) * 255).Within(2);
    }

    [Test]
    public async Task shadow_maps_occlude_scattering_and_switching_restores_light()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene();
        scene.ClearColor = new ColorRgba(0, 0, 0, 1);
        scene.Fog = scene.Fog with { Density = 0.5f, LightScattering = true, Albedo = Vector3.One, Anisotropy = 0 };

        AddWall(pbr, scene, Matrix4x4.CreateRotationY(MathF.PI / 2) * Matrix4x4.CreateTranslation(0.5f, 0, 0));
        var shadows = pbr.Pipeline.Find<ShadowFeature>()!;
        shadows.DirectionalRadius = 4;
        shadows.MapSize = 512;
        foreach (var type in new[] { PbrLightType.Directional, PbrLightType.Point, PbrLightType.Spot })
        {
            scene.Lights.Clear();
            scene.Lights.Add(new PbrLight { Type = type, Direction = Vector3.UnitX,
                Position = new Vector3(2, 0, 0), Range = 8, SpotOuterDegrees = 120,
                Intensity = 8, CastsShadows = true });
            pbr.RenderFrame(scene);
            var shadowed = Pixel(Pixels(backend, $"{type}-shadowed"), Size / 2, Size / 2);
            pbr.Switches.Set(PbrFeatures.Shadows.Id, false);
            pbr.RenderFrame(scene);
            var lit = Pixel(Pixels(backend, $"{type}-unshadowed"), Size / 2, Size / 2);
            await Assert.That((int)lit - shadowed).IsGreaterThan(50);
            pbr.Switches.Set(PbrFeatures.Shadows.Id, true);
            pbr.RenderFrame(scene);
            await Assert.That((int)Pixel(Pixels(backend), Size / 2, Size / 2)).IsEqualTo(shadowed).Within(2);
        }
    }

    [Test]
    public async Task coarse_shadow_maps_do_not_lift_volume_samples_through_a_blocker()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene();
        scene.ClearColor = new ColorRgba(0, 0, 0, 1);
        scene.Fog = scene.Fog with { Density = 0.5f, LightScattering = true, Albedo = Vector3.One, Anisotropy = 0 };
        scene.Lights.Add(new PbrLight { Type = PbrLightType.Directional, Direction = Vector3.UnitX,
            Intensity = 4, CastsShadows = true });
        AddWall(pbr, scene, Matrix4x4.CreateRotationY(MathF.PI / 2) * Matrix4x4.CreateTranslation(0.045f, 0, 0));
        var shadows = pbr.Pipeline.Find<ShadowFeature>()!;
        shadows.DirectionalRadius = 4;
        shadows.MapSize = 256;
        pbr.RenderFrame(scene);
        var shadowed = Pixel(Pixels(backend), Size / 2, Size / 2);
        pbr.Switches.Set(PbrFeatures.Shadows.Id, false);
        pbr.RenderFrame(scene);
        await Assert.That((int)Pixel(Pixels(backend), Size / 2, Size / 2) - shadowed).IsGreaterThan(50);
    }

    [Test]
    public async Task point_range_and_spot_direction_bound_local_scattering()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene();
        scene.ClearColor = new ColorRgba(0, 0, 0, 1);
        scene.Fog = scene.Fog with { LightScattering = true, Albedo = Vector3.One, Anisotropy = 0 };
        var light = new PbrLight { Type = PbrLightType.Point, Position = Vector3.UnitY, Range = 4, Intensity = 4 };
        foreach (var type in new[] { PbrLightType.Point, PbrLightType.Spot })
        {
            scene.Lights.Clear();
            scene.Lights.Add(light with { Type = type, Direction = Vector3.UnitY });
            pbr.RenderFrame(scene);
            await Assert.That(Pixel(Pixels(backend), Size / 2, Size / 2)).IsGreaterThan((byte)30);
            scene.Lights[0] = type == PbrLightType.Point
                ? scene.Lights[0] with { Range = 0.01f }
                : scene.Lights[0] with { Direction = -Vector3.UnitY };
            pbr.RenderFrame(scene);
            await Assert.That(Pixel(Pixels(backend), Size / 2, Size / 2)).IsEqualTo((byte)0);
        }
    }

    [Test]
    public async Task overlapping_rotated_volumes_add_extinction_without_step_dependence()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene();
        scene.Fog = scene.Fog with { Density = 0, MaxDistance = 6, Steps = 1 };
        // Rotation around Z preserves the two-metre depth while exercising local-space clipping.
        scene.FogVolumes.Add(new PbrFogVolume { Density = 0.2f,
            Transform = Matrix4x4.CreateScale(2, 2, 2) * Matrix4x4.CreateRotationZ(0.7f) });
        scene.FogVolumes.Add(new PbrFogVolume { Density = 0.3f,
            Transform = Matrix4x4.CreateScale(2, 2, 1) * Matrix4x4.CreateTranslation(0, 0, -0.5f) });
        foreach (var steps in new[] { 1, 32, 128 })
        {
            scene.Fog = scene.Fog with { Steps = steps };
            pbr.RenderFrame(scene);
            await Assert.That((float)Pixel(Pixels(backend), Size / 2, Size / 2))
                .IsEqualTo(ToSrgb(MathF.Exp(-0.7f)) * 255).Within(2);
        }
        pbr.Switches.Set(PbrFeatures.Fog.Id, false);
        pbr.RenderFrame(scene);
        await Assert.That(pbr.Pipeline.Find<RayMarchFogFeature>()!.VolumeCount).IsEqualTo(0);
        pbr.Switches.Set(PbrFeatures.Fog.Id, true);
        scene.Fog = scene.Fog with { Enabled = false };
        pbr.RenderFrame(scene);
        await Assert.That(pbr.Pipeline.Find<RayMarchFogFeature>()!.VolumeCount).IsEqualTo(0);
    }

    [Test]
    public async Task infinite_far_projection_preserves_sky_and_surface_fog_distances()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene();
        foreach (var geometry in new[] { false, true })
        {
            if (geometry)
            {
                scene.Ambient = new PbrAmbient { Flat = true, Sky = Vector3.One };
                AddWall(pbr, scene);
            }
            scene.Camera = scene.Camera with { Projection = PbrMath.Perspective(MathF.PI / 3, 1, 0.1f, 100) };
            pbr.RenderFrame(scene);
            var finite = Pixel(Pixels(backend), Size / 2, Size / 2);
            scene.Camera = scene.Camera with { Projection = PbrMath.Perspective(MathF.PI / 3, 1, 0.1f, float.PositiveInfinity) };
            pbr.RenderFrame(scene);
            await Assert.That((int)Pixel(Pixels(backend), Size / 2, Size / 2)).IsEqualTo(finite).Within(2);
        }
    }

    [Test]
    public async Task a_descending_ray_stops_gathering_fog_at_the_floor()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene();
        scene.Camera = new PbrCamera
        {
            View = PbrMath.LookAt(new Vector3(0, 2, 0), Vector3.Zero, -Vector3.UnitZ),
            Projection = PbrMath.Orthographic(4, 1, 0.1f, 20),
            Position = new Vector3(0, 2, 0),
        };

        pbr.RenderFrame(scene);
        var open = Pixel(Pixels(backend), Size / 2, Size / 2);
        scene.Fog = scene.Fog with { FloorHeight = 0.5f };
        pbr.RenderFrame(scene);
        var floored = Pixel(Pixels(backend), Size / 2, Size / 2);

        // The orthographic ray starts at the near plane, 1.9 m up, and the floor ends it at 0.5 m.
        await Assert.That((float)open).IsEqualTo(ToSrgb(FogMath.Transmittance(0.2f, 4f)) * 255).Within(2);
        await Assert.That((float)floored).IsEqualTo(ToSrgb(FogMath.Transmittance(0.2f, 1.4f)) * 255).Within(2);
    }

    [Test]
    public async Task with_the_floor_at_the_water_level_a_deep_bed_fogs_as_if_it_lay_at_the_surface()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var eye = new Vector3(0, 10, 12);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(eye, new Vector3(0, -3, 0), Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 4, 1, 0.1f, 200),
                Position = eye,
            },
            ClearColor = new ColorRgba(0, 0, 0, 1),
            Ambient = new PbrAmbient { Flat = true, Sky = Vector3.Zero },
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
            Fog = new PbrFog
            {
                Enabled = true, Density = 0.05f, HeightFalloff = 0.07f, BaseHeight = 0f, MaxDistance = 200,
                Color = new Vector3(0.85f, 0.77f, 0.66f), LightScattering = false, Steps = 64,
                Integration = PbrFogIntegration.RayMarch,
            },
        };
        var (vertices, indices) = Procedural.UnitCube();
        var bed = new PbrInstance
        {
            Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, pbr.Materials.AddDefaultMaterial(new Vector4(0, 0, 0, 1)))]),
        };
        scene.Instances.Add(bed);
        Matrix4x4 BedTopAt(float height) => Matrix4x4.CreateScale(400, 0.1f, 400) * Matrix4x4.CreateTranslation(0, height - 0.05f, 0);

        bed.Model = BedTopAt(-9f);
        pbr.RenderFrame(scene);
        var deepWithoutFloor = Pixel(Pixels(backend), Size / 2, Size / 2);
        scene.Fog = scene.Fog with { FloorHeight = -3f };
        pbr.RenderFrame(scene);
        var deepWithFloor = Pixel(Pixels(backend), Size / 2, Size / 2);
        bed.Model = BedTopAt(-3f);
        scene.Fog = scene.Fog with { FloorHeight = null };
        pbr.RenderFrame(scene);
        var atTheSurface = Pixel(Pixels(backend), Size / 2, Size / 2);

        await Assert.That((int)deepWithFloor).IsEqualTo(atTheSurface).Within(2);
        await Assert.That(deepWithoutFloor - deepWithFloor).IsGreaterThan(20);
    }

    [Test]
    public async Task a_rising_ray_gathers_fog_from_exactly_where_it_crosses_the_floor()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene();
        scene.Camera = new PbrCamera
        {
            View = PbrMath.LookAt(new Vector3(0, -2, 0), Vector3.Zero, Vector3.UnitZ),
            Projection = PbrMath.Orthographic(4, 1, 0.1f, 20),
            Position = new Vector3(0, -2, 0),
        };
        scene.Fog = scene.Fog with { FloorHeight = 0.9f, Steps = 2 };

        pbr.RenderFrame(scene);

        // The 4 m ray rises from the near plane at -1.9 m, so 1.2 m of it lies above the floor: less
        // than one of its two steps, which a step-sized crossing would count whole.
        await Assert.That((float)Pixel(Pixels(backend), Size / 2, Size / 2)).IsEqualTo(ToSrgb(FogMath.Transmittance(0.2f, 1.2f)) * 255).Within(2);
    }

    [Test]
    public async Task rays_below_the_floor_gather_no_fog_and_rays_above_keep_theirs()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene();
        scene.Fog = scene.Fog with { FloorHeight = 0f };

        pbr.RenderFrame(scene);
        var pixels = Pixels(backend);

        await Assert.That((float)Pixel(pixels, Size / 2, Size / 4)).IsEqualTo(ToSrgb(FogMath.Transmittance(0.2f, 4f)) * 255).Within(2);
        await Assert.That(Pixel(pixels, Size / 2, Size * 3 / 4)).IsEqualTo((byte)255);
    }

    private static float ToLinear(byte value)
    {
        var x = value / 255f;
        return x <= 0.04045f ? x / 12.92f : MathF.Pow((x + 0.055f) / 1.055f, 2.4f);
    }

    private static byte[] Pixels(IReadbackRenderer backend, string? artifact = null)
    {
        var pixels = backend.ReadbackColor(out var width, out var height).ToArray();
        if (artifact is not null && Environment.GetEnvironmentVariable("PARADISE_FOG_ARTIFACTS") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            using var output = File.Create(Path.Combine(directory, artifact + ".png"));
            PngWriter.Write(output, new ColorReadback(pixels, width, height), backend.ColorFormat);
        }
        return pixels;
    }
    private static byte Pixel(byte[] pixels, uint x, uint y, uint width = Size, int channel = 0) =>
        pixels[(int)((y * width + x) * 4) + channel];
}
