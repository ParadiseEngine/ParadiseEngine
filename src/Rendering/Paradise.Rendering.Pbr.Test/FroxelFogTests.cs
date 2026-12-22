using System.Numerics;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Froxel fog against the per-pixel march and Beer–Lambert: same medium, same answer, at a
/// cost set by the grid rather than the target.</summary>
public class FroxelFogTests
{
    private const uint Size = 96;
    private static readonly string[] s_froxelPasses = ["Fog.Froxels.Scatter", "Fog.Froxels.Accumulate", "Fog.Froxels.Apply"];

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
            Enabled = true,
            Density = 0.2f,
            HeightFalloff = 0,
            MaxDistance = 4,
            Color = Vector3.Zero,
            LightScattering = false,
            Froxels = new PbrFroxelGrid(24, 24, 32),
            TemporalBlend = 0,
        },
    };

    [Test]
    public async Task the_froxel_programs_bind_their_grids_as_3d_textures()
    {
        var scatter = ShaderPrograms.Load("Shaders.fogScatter").Layout.Groups[0].Entries;
        var accumulate = ShaderPrograms.Load("Shaders.fogAccumulate").Layout.Groups[0].Entries;
        var apply = ShaderPrograms.Load("Shaders.fogApply").Layout.Groups[0].Entries;

        await Assert.That(scatter.Single(entry => entry.Binding == 0).Type).IsEqualTo(BindingResourceType.SampledTexture3D);
        var output = scatter.Single(entry => entry.Binding == 2);
        await Assert.That(output.Type).IsEqualTo(BindingResourceType.StorageTexture3D);
        await Assert.That(output.StorageFormat).IsEqualTo(TextureFormat.Rgba16Float);
        await Assert.That(output.Access).IsEqualTo(StorageTextureAccess.WriteOnly);
        await Assert.That(output.Visibility).IsEqualTo(ShaderStage.Compute);
        await Assert.That(accumulate.Single(entry => entry.Binding == 2).Type).IsEqualTo(BindingResourceType.StorageTexture3D);
        await Assert.That(apply.Single(entry => entry.Binding == 4).Type).IsEqualTo(BindingResourceType.SampledTexture3D);
    }

    [Test]
    public async Task froxel_jitter_covers_each_cell_and_stays_inside_it()
    {
        var sum = Vector3.Zero;
        for (var i = 0u; i < 16; i++)
        {
            var jitter = FroxelFogFeature.Jitter(i);
            await Assert.That(Vector3.Clamp(jitter, Vector3.Zero, new Vector3(0.9999f))).IsEqualTo(jitter);
            sum += jitter;
        }
        var mean = sum / 16;
        await Assert.That(mean.X).IsEqualTo(0.5f).Within(0.05f);
        await Assert.That(mean.Y).IsEqualTo(0.5f).Within(0.05f);
        await Assert.That(mean.Z).IsEqualTo(0.5f).Within(0.05f);
    }

    [Test]
    public async Task a_homogeneous_medium_matches_beer_lambert_and_replaces_the_march()
    {
        await Assert.That(new PbrFog().Integration).IsEqualTo(PbrFogIntegration.Froxels);
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene();

        pbr.RenderFrame(scene);

        var expected = ToSrgb(FogMath.Transmittance(0.2f, 4)) * 255;
        await Assert.That((float)Pixel(Pixels(backend), Size / 2, Size / 2)).IsEqualTo(expected).Within(2);
        foreach (var pass in s_froxelPasses) await Assert.That(pbr.LastPassNames.Contains(pass)).IsTrue();
        await Assert.That(pbr.LastPassNames.Contains("Fog.Integrate")).IsFalse();

        scene.Fog = scene.Fog with { Integration = PbrFogIntegration.RayMarch };
        pbr.RenderFrame(scene);
        await Assert.That((float)Pixel(Pixels(backend), Size / 2, Size / 2)).IsEqualTo(expected).Within(2);
        foreach (var pass in s_froxelPasses) await Assert.That(pbr.LastPassNames.Contains(pass)).IsFalse();
    }

    [Test]
    public async Task opaque_depth_ends_the_read_for_both_camera_projections()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene();
        scene.Ambient = new PbrAmbient { Flat = true, Sky = Vector3.One };
        AddWall(pbr, scene);
        foreach (var perspective in new[] { false, true })
        {
            scene.Camera = scene.Camera with
            {
                Projection = perspective
                ? PbrMath.Perspective(MathF.PI / 3, 1, 0.1f, 20) : PbrMath.Orthographic(4, 1, 0.1f, 20)
            };
            scene.Fog = scene.Fog with { Enabled = false };
            pbr.RenderFrame(scene);
            var baseline = ToLinear(Pixel(Pixels(backend), Size / 2, Size / 2));
            foreach (var maximum in new[] { 1f, 10f })
            {
                scene.Fog = scene.Fog with { Enabled = true, Density = 0.4f, StartDistance = 0.5f, MaxDistance = maximum };
                pbr.RenderFrame(scene);
                var length = MathF.Min(maximum, perspective ? 2f : 1.9f) - 0.5f;
                await Assert.That(ToLinear(Pixel(Pixels(backend), Size / 2, Size / 2)))
                    .IsEqualTo(baseline * MathF.Exp(-0.4f * length)).Within(0.015f);
            }
        }
    }

    [Test]
    public async Task directional_scattering_matches_the_march_through_the_grid()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene();
        scene.ClearColor = new ColorRgba(0, 0, 0, 1);
        scene.Camera = scene.Camera with { Projection = PbrMath.Perspective(MathF.PI / 3, 1, 0.1f, 20) };
        scene.Fog = scene.Fog with
        {
            Density = 0.3f,
            MaxDistance = 6,
            StartDistance = 1,
            Steps = 128,
            LightScattering = true,
            Albedo = Vector3.One,
            Anisotropy = 0.4f,
        };
        scene.Lights.Add(new PbrLight { Type = PbrLightType.Directional, Direction = Vector3.Normalize(new Vector3(0.3f, 0.2f, -1)), Intensity = 4 });

        pbr.RenderFrame(scene);
        var froxels = Pixels(backend, "froxel-scattering");
        scene.Fog = scene.Fog with { Integration = PbrFogIntegration.RayMarch };
        pbr.RenderFrame(scene);
        var marched = Pixels(backend, "marched-scattering");

        foreach (var (x, y) in new[] { (Size / 2, Size / 2), (Size / 5, Size / 3), (Size * 4 / 5, Size * 2 / 3) })
        {
            await Assert.That((int)Pixel(froxels, x, y)).IsEqualTo(Pixel(marched, x, y)).Within(3);
            await Assert.That(Pixel(froxels, x, y)).IsGreaterThan((byte)40);
        }
    }

    [Test]
    public async Task shadow_maps_occlude_froxel_scattering()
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
        scene.Lights.Add(new PbrLight { Type = PbrLightType.Directional, Direction = Vector3.UnitX, Intensity = 8, CastsShadows = true });

        pbr.RenderFrame(scene);
        var shadowed = Pixel(Pixels(backend), Size / 2, Size / 2);
        pbr.Switches.Set(PbrFeatures.Shadows.Id, false);
        pbr.RenderFrame(scene);
        var lit = Pixel(Pixels(backend), Size / 2, Size / 2);

        await Assert.That((int)lit - shadowed).IsGreaterThan(50);
    }

    /// <summary>Extinctions past Rgba16Float's range are capped rather than stored as Inf, which the
    /// accumulate would turn into NaN for the whole column and the history would keep.</summary>
    [Test]
    public async Task dense_height_fog_saturates_to_the_march_colour_instead_of_overflowing()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene();
        scene.ClearColor = new ColorRgba(0, 0, 0, 1);
        scene.Fog = scene.Fog with
        {
            Density = 0.02f, HeightFalloff = 1, BaseHeight = 18, Color = new Vector3(0.3f, 0.5f, 0.7f),
            LightScattering = true, Albedo = new Vector3(0.9f), Anisotropy = 0, TemporalBlend = 0.9f,
        };
        scene.Lights.Add(new PbrLight { Type = PbrLightType.Directional, Direction = -Vector3.UnitZ, Intensity = 4 });

        for (var frame = 0; frame < 6; frame++) pbr.RenderFrame(scene);
        var froxels = Pixels(backend);
        scene.Fog = scene.Fog with { Integration = PbrFogIntegration.RayMarch };
        pbr.RenderFrame(scene);
        var marched = Pixels(backend);

        foreach (var (x, y) in new[] { (Size / 2, Size / 2), (Size / 4, Size / 4), (Size * 3 / 4, Size * 3 / 4) })
        {
            for (var channel = 0; channel < 3; channel++)
                await Assert.That((int)Pixel(froxels, x, y, channel: channel)).IsEqualTo(Pixel(marched, x, y, channel: channel)).Within(2);
        }
        await Assert.That(new[] { 0, 1, 2 }.Max(channel => Pixel(froxels, Size / 2, Size / 2, channel: channel))).IsGreaterThan((byte)100);
    }

    [Test]
    public async Task cells_below_the_floor_hold_no_fog()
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

    [Test]
    public async Task history_blends_a_still_view_to_the_same_answer_and_resets_on_a_cut_or_a_new_grid()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var fog = pbr.Pipeline.Find<FroxelFogFeature>()!;
        var scene = Scene();
        scene.Fog = scene.Fog with { HeightFalloff = 0.5f };
        pbr.RenderFrame(scene);
        var unblended = Pixels(backend);
        await Assert.That(fog.HistoryReady).IsFalse();

        // The unblended frame's grid is history like any other.
        scene.Fog = scene.Fog with { TemporalBlend = 0.9f };
        pbr.RenderFrame(scene);
        await Assert.That(fog.HistoryReady).IsTrue();
        for (var frame = 0; frame < 40; frame++) pbr.RenderFrame(scene);
        var blended = Pixels(backend);
        foreach (var y in new[] { Size / 4, Size / 2, Size * 3 / 4 })
            await Assert.That((int)Pixel(blended, Size / 2, y)).IsEqualTo(Pixel(unblended, Size / 2, y)).Within(3);

        scene.TemporalHistoryVersion++;
        pbr.RenderFrame(scene);
        await Assert.That(fog.HistoryReady).IsFalse();
        pbr.RenderFrame(scene);
        await Assert.That(fog.HistoryReady).IsTrue();
        scene.Fog = scene.Fog with { Froxels = new PbrFroxelGrid(32, 32, 32) };
        pbr.RenderFrame(scene);
        await Assert.That(fog.HistoryReady).IsFalse();
        pbr.Switches.Set(PbrFeatures.Fog.Id, false);
        pbr.RenderFrame(scene);
        pbr.Switches.Set(PbrFeatures.Fog.Id, true);
        pbr.RenderFrame(scene);
        await Assert.That(fog.HistoryReady).IsFalse();
    }

    [Test]
    public async Task a_moving_camera_reprojects_history_instead_of_smearing_it()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene();
        scene.Ambient = new PbrAmbient { Flat = true, Sky = Vector3.One };
        AddWall(pbr, scene, Matrix4x4.CreateScale(0.25f, 1, 1) * Matrix4x4.CreateTranslation(0, 0, -1));
        scene.Camera = scene.Camera with { Projection = PbrMath.Perspective(MathF.PI / 3, 1, 0.1f, 20) };
        scene.Fog = scene.Fog with { Density = 0.4f, MaxDistance = 8, TemporalBlend = 0.9f, HeightFalloff = 0.3f };
        void Look(float x)
        {
            var eye = new Vector3(x, 0, 2);
            scene.Camera = scene.Camera with { View = PbrMath.LookAt(eye, new Vector3(x, 0, 0), Vector3.UnitY), Position = eye };
        }

        for (var frame = 0; frame <= 30; frame++)
        {
            Look(-0.6f + frame * 0.04f);
            pbr.RenderFrame(scene);
        }
        var moving = Pixels(backend);
        scene.Fog = scene.Fog with { TemporalBlend = 0 };
        pbr.RenderFrame(scene);
        var still = Pixels(backend);

        var worst = 0;
        for (var x = 0u; x < Size; x += 4)
            worst = Math.Max(worst, Math.Abs(Pixel(moving, x, Size / 2) - Pixel(still, x, Size / 2)));
        await Assert.That(worst).IsLessThan(12);
    }

    [Test]
    public async Task the_grid_survives_resizing_and_follows_its_settings()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene();
        scene.Taa = new PbrTaa { Enabled = true };
        scene.Fog = scene.Fog with { TemporalBlend = 0.9f };
        foreach (var size in new[] { Size, 97u, Size })
        {
            backend.Resize(size, size);
            pbr.Resize(size, size);
            for (var i = 0; i < 3; i++) pbr.RenderFrame(scene);
            var pixels = backend.ReadbackColor(out var width, out _);
            await Assert.That(width).IsEqualTo(size);
            await Assert.That((float)Pixel(pixels, size / 2, size / 2, size)).IsEqualTo(ToSrgb(MathF.Exp(-0.8f)) * 255).Within(2);
        }
        foreach (var grid in new[] { new PbrFroxelGrid(0, -3, 2000), new PbrFroxelGrid(1, 1, 1) })
        {
            scene.Fog = scene.Fog with { Froxels = grid, TemporalBlend = float.NaN };
            pbr.RenderFrame(scene);
            await Assert.That((float)Pixel(Pixels(backend), Size / 2, Size / 2)).IsEqualTo(ToSrgb(MathF.Exp(-0.8f)) * 255).Within(2);
        }
    }

    [Test]
    public async Task steady_froxel_frames_allocate_no_more_than_marched_ones()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene();
        scene.Fog = scene.Fog with { LightScattering = true, TemporalBlend = 0.9f };
        scene.Lights.Add(new PbrLight { Type = PbrLightType.Directional, Direction = -Vector3.UnitZ, Intensity = 2 });

        long Allocated(PbrFogIntegration integration)
        {
            scene.Fog = scene.Fog with { Integration = integration };
            for (var frame = 0; frame < 4; frame++) pbr.RenderFrame(scene);
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var frame = 0; frame < 8; frame++) pbr.RenderFrame(scene);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        // A backend's pools grow as deep as its work falls behind: the Vulkan backend's command buffers, staging chunks
        // and the queues holding them grow at the first frame whose segments are still running when it records the
        // next one, and another test loading the GPU decides which frame that is, past any warm-up. Steady is the least
        // of a few windows of each, taken in turn: what allocates every frame shows in all of them.
        var marched = long.MaxValue;
        var froxels = long.MaxValue;
        for (var window = 0; window < 3; window++)
        {
            marched = Math.Min(marched, Allocated(PbrFogIntegration.RayMarch));
            froxels = Math.Min(froxels, Allocated(PbrFogIntegration.Froxels));
        }

        await Assert.That(froxels).IsLessThanOrEqualTo(marched);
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

    private static float ToSrgb(float value) => value <= 0.0031308f ? value * 12.92f : 1.055f * MathF.Pow(value, 1f / 2.4f) - 0.055f;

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
