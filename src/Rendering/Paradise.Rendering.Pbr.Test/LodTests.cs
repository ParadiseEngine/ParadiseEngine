using System.Numerics;
using Paradise.Rendering.Pbr.Test.Baseline;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

public class LodTests
{
    private const uint Size = 64;
    private static readonly PbrMeshLod[] s_thresholds =
    [
        new PbrMeshLod([], 0.5f),
        new PbrMeshLod([], 0.2f),
    ];

    private static PbrPrimitive Box(Vector3 min, Vector3 max) => new(default, default, 36, 0, 0, 0, min, max);

    [Test]
    public async Task without_history_the_level_is_the_coarsest_whose_threshold_the_size_is_below()
    {
        await Assert.That(LodSelection.Level(0.8f, s_thresholds, 0, 0f)).IsEqualTo(0);
        await Assert.That(LodSelection.Level(0.5f, s_thresholds, 0, 0f)).IsEqualTo(0);
        await Assert.That(LodSelection.Level(0.49f, s_thresholds, 0, 0f)).IsEqualTo(1);
        await Assert.That(LodSelection.Level(0.1f, s_thresholds, 0, 0f)).IsEqualTo(2);
        await Assert.That(LodSelection.Level(0.1f, s_thresholds, 7, 0f)).IsEqualTo(2);
        await Assert.That(LodSelection.Level(float.PositiveInfinity, s_thresholds, 2, 0.1f)).IsEqualTo(0);
        await Assert.That(LodSelection.Level(0.1f, [], 0, 0.1f)).IsEqualTo(0);
    }

    [Test]
    public async Task a_level_changes_only_once_the_size_is_past_the_hysteresis_band()
    {
        // Entering level 1 needs a size below 0.45 and leaving it back to level 0 one of 0.55 or more.
        await Assert.That(LodSelection.Level(0.47f, s_thresholds, 0, 0.1f)).IsEqualTo(0);
        await Assert.That(LodSelection.Level(0.44f, s_thresholds, 0, 0.1f)).IsEqualTo(1);
        await Assert.That(LodSelection.Level(0.53f, s_thresholds, 1, 0.1f)).IsEqualTo(1);
        await Assert.That(LodSelection.Level(0.55f, s_thresholds, 1, 0.1f)).IsEqualTo(0);
        await Assert.That(LodSelection.Level(0.19f, s_thresholds, 1, 0.1f)).IsEqualTo(1);
        await Assert.That(LodSelection.Level(0.1f, s_thresholds, 0, 0.1f)).IsEqualTo(2);
    }

    [Test]
    public async Task screen_size_is_the_projected_diameter_over_the_view_height()
    {
        PbrPrimitive[] box = [Box(new Vector3(-1, -2, -1), new Vector3(1, 0, 1))];
        var radius = MathF.Sqrt(3f);
        var view = PbrMath.LookAt(new Vector3(0, -1, 10), new Vector3(0, -1, 0), Vector3.UnitY);
        var perspective = PbrMath.Perspective(MathF.PI / 3f, 1.5f, 0.1f, 100f);
        var expected = radius / (10f * MathF.Tan(MathF.PI / 6f));
        await Assert.That(LodSelection.ScreenSize(box, Matrix4x4.Identity, view * PbrMath.ReverseDepth(perspective), perspective.M22))
            .IsEqualTo(expected).Within(1e-5f);
        // The largest axis scale bounds the instance, and the distance is to its transformed center.
        var model = Matrix4x4.CreateScale(2f, 0.5f, 1f) * Matrix4x4.CreateTranslation(0, 0, 5);
        await Assert.That(LodSelection.ScreenSize(box, model, view * perspective, perspective.M22))
            .IsEqualTo(2f * radius / (5f * MathF.Tan(MathF.PI / 6f))).Within(1e-5f);

        var orthographic = Matrix4x4.CreateOrthographic(8f, 4f, 0.1f, 100f);
        await Assert.That(LodSelection.ScreenSize(box, Matrix4x4.Identity, view * orthographic, orthographic.M22))
            .IsEqualTo(2f * radius / 4f).Within(1e-5f);

        await Assert.That(LodSelection.ScreenSize(box, Matrix4x4.CreateTranslation(0, 0, 20), view * perspective, perspective.M22))
            .IsEqualTo(float.PositiveInfinity);
        await Assert.That(LodSelection.ScreenSize([Box(default, default)], Matrix4x4.Identity, view * perspective, perspective.M22))
            .IsEqualTo(float.PositiveInfinity);
    }

    [Test]
    public async Task instances_remember_their_levels_and_shadows_take_a_coarser_bias()
    {
        var mesh = new PbrMesh([Box(new Vector3(-0.5f), new Vector3(0.5f))]) { Lods = s_thresholds };
        var instance = new PbrInstance { Mesh = mesh };
        var settings = new PbrLod();
        var scene = new PbrScene();
        var selection = new LodSelection();
        var radius = MathF.Sqrt(3f) / 2f;
        LodLevels At(PbrScene frame, float size)
        {
            selection.Begin(frame);
            // An orthographic projection whose scale makes the projected size proportional to it.
            return selection.Select(instance, settings, Matrix4x4.Identity, size / radius, Size);
        }

        await Assert.That(At(scene, 0.6f)).IsEqualTo(new LodLevels(0, 1));
        await Assert.That(At(scene, 0.47f)).IsEqualTo(new LodLevels(0, 1));
        await Assert.That(At(scene, 0.44f)).IsEqualTo(new LodLevels(1, 1));
        await Assert.That(At(scene, 0.53f)).IsEqualTo(new LodLevels(1, 1));
        await Assert.That(At(scene, 0.3f)).IsEqualTo(new LodLevels(1, 2));
        // Another scene, or an instance missing for a frame, starts without hysteresis.
        await Assert.That(At(new PbrScene(), 0.53f)).IsEqualTo(new LodLevels(0, 1));
        await Assert.That(At(scene, 0.44f)).IsEqualTo(new LodLevels(1, 1));
        selection.Begin(scene);
        await Assert.That(At(scene, 0.53f)).IsEqualTo(new LodLevels(0, 1));

        instance.LodBias = 4f;
        await Assert.That(At(scene, 0.44f)).IsEqualTo(new LodLevels(0, 0));
        instance.LodBias = 1f;
        settings.ShadowBias = 1f;
        settings.Hysteresis = 0f;
        await Assert.That(At(scene, 0.3f)).IsEqualTo(new LodLevels(1, 1));
        settings.ForcedLevel = 9;
        await Assert.That(At(scene, 0.9f)).IsEqualTo(new LodLevels(2, 2));
    }

    private static readonly PbrMeshLod[] s_errors = [PbrMeshLod.ByError([], 0f), PbrMeshLod.ByError([], 0.01f), PbrMeshLod.ByError([], 0.05f)];

    [Test]
    public async Task by_error_the_level_is_the_coarsest_whose_error_covers_no_more_than_the_pixels_allowed()
    {
        // 0.01 and 0.05 of a unit, at 10, 20, 100 and 101 pixels a unit, against one pixel.
        await Assert.That(LodSelection.LevelByError(10f, s_errors, 0, 0f, 1f)).IsEqualTo(3);
        await Assert.That(LodSelection.LevelByError(20f, s_errors, 0, 0f, 1f)).IsEqualTo(3);
        await Assert.That(LodSelection.LevelByError(99f, s_errors, 0, 0f, 1f)).IsEqualTo(2);
        await Assert.That(LodSelection.LevelByError(101f, s_errors, 3, 0f, 1f)).IsEqualTo(1);
        // A level without error is level 0 with fewer triangles, however near; pixels allowed scale the choice.
        await Assert.That(LodSelection.LevelByError(1e9f, s_errors, 3, 0f, 1f)).IsEqualTo(1);
        await Assert.That(LodSelection.LevelByError(101f, s_errors, 0, 0f, 2f)).IsEqualTo(2);
        await Assert.That(LodSelection.LevelByError(101f, s_errors, 0, 0f, 0f)).IsEqualTo(1);
        // Within a tenth of the pixels allowed the level stays what it was.
        await Assert.That(LodSelection.LevelByError(95f, s_errors, 1, 0.1f, 1f)).IsEqualTo(1);
        await Assert.That(LodSelection.LevelByError(89f, s_errors, 1, 0.1f, 1f)).IsEqualTo(2);
        await Assert.That(LodSelection.LevelByError(109f, s_errors, 2, 0.1f, 1f)).IsEqualTo(2);
        await Assert.That(LodSelection.LevelByError(111f, s_errors, 2, 0.1f, 1f)).IsEqualTo(1);
    }

    [Test]
    public async Task a_projected_error_follows_distance_scale_field_of_view_and_render_height()
    {
        PbrPrimitive[] box = [Box(new Vector3(-1), new Vector3(1))];
        var radius = MathF.Sqrt(3f);
        var view = PbrMath.LookAt(new Vector3(0, 0, 10), Vector3.Zero, Vector3.UnitY);
        float At(Matrix4x4 model, float fieldOfView, float height)
        {
            var projection = PbrMath.Perspective(fieldOfView, 1.5f, 0.1f, 100f);
            return LodSelection.PixelsPerUnit(box, model, view * PbrMath.ReverseDepth(projection), projection.M22, height);
        }

        // Across the view at the sphere's nearest depth, where half the height is depth times the tangent of half the angle.
        var expected = 540f / ((10f - radius) * MathF.Tan(MathF.PI / 6f));
        await Assert.That(At(Matrix4x4.Identity, MathF.PI / 3f, 1080f)).IsEqualTo(expected).Within(expected * 1e-4f);
        await Assert.That(At(Matrix4x4.Identity, MathF.PI / 3f, 2160f)).IsEqualTo(expected * 2f).Within(expected * 2e-4f);
        var scope = 540f / ((10f - radius) * MathF.Tan(MathF.PI / 60f));
        await Assert.That(At(Matrix4x4.Identity, MathF.PI / 30f, 1080f)).IsEqualTo(scope).Within(scope * 1e-4f);
        var near = 540f / ((5f - radius) * MathF.Tan(MathF.PI / 6f));
        await Assert.That(At(Matrix4x4.CreateTranslation(0, 0, 5), MathF.PI / 3f, 1080f)).IsEqualTo(near).Within(near * 1e-4f);
        var scaled = 2f * 540f / ((10f - 2f * radius) * MathF.Tan(MathF.PI / 6f));
        await Assert.That(At(Matrix4x4.CreateScale(1f, 2f, 0.5f), MathF.PI / 3f, 1080f)).IsEqualTo(scaled).Within(scaled * 1e-4f);
        // The sphere reaches the camera's plane before its center does.
        await Assert.That(At(Matrix4x4.CreateTranslation(0, 0, 9), MathF.PI / 3f, 1080f)).IsEqualTo(float.PositiveInfinity);

        // Depth does not change what an orthographic view covers.
        var orthographic = Matrix4x4.CreateOrthographic(8f, 4f, 0.1f, 100f);
        foreach (var z in new[] { 0f, -40f })
            await Assert.That(LodSelection.PixelsPerUnit(box, Matrix4x4.CreateTranslation(0, 0, z), view * orthographic, orthographic.M22, 1080f))
                .IsEqualTo(270f).Within(0.05f);
        await Assert.That(LodSelection.PixelsPerUnit([Box(default, default)], Matrix4x4.Identity, view * orthographic, orthographic.M22, 1080f))
            .IsEqualTo(float.PositiveInfinity);
    }

    [Test]
    public async Task biases_and_a_forced_level_mean_for_errors_what_they_mean_for_sizes()
    {
        var instance = new PbrInstance { Mesh = new PbrMesh([Box(new Vector3(-0.5f), new Vector3(0.5f))]) { Lods = s_errors } };
        var settings = new PbrLod();
        var scene = new PbrScene();
        // An orthographic projection that covers a unit with as many pixels as asked for; a scene of its own forgets the levels.
        LodLevels At(float pixels, bool remember = false)
        {
            var selection = remember ? _remembering : new LodSelection();
            selection.Begin(scene);
            return selection.Select(instance, settings, Matrix4x4.Identity, pixels * 2f / Size, Size);
        }

        await Assert.That(At(150f)).IsEqualTo(new LodLevels(1, 2));
        settings.ShadowBias = 1f;
        await Assert.That(At(150f)).IsEqualTo(new LodLevels(1, 1));
        settings.Bias = 0.1f;
        await Assert.That(At(150f)).IsEqualTo(new LodLevels(3, 3));
        instance.LodBias = 10f;
        await Assert.That(At(150f)).IsEqualTo(new LodLevels(1, 1));
        settings.MaxErrorPixels = 2f;
        await Assert.That(At(150f)).IsEqualTo(new LodLevels(2, 2));
        settings.MaxErrorPixels = float.NaN;
        await Assert.That(At(150f)).IsEqualTo(new LodLevels(1, 1));
        settings.ForcedLevel = 2;
        await Assert.That(At(150f)).IsEqualTo(new LodLevels(2, 2));

        settings.ForcedLevel = -1;
        await Assert.That(At(95f, remember: true)).IsEqualTo(new LodLevels(2, 2));
        await Assert.That(At(105f, remember: true)).IsEqualTo(new LodLevels(2, 2));
        await Assert.That(At(115f, remember: true)).IsEqualTo(new LodLevels(1, 1));
        await Assert.That(At(95f, remember: true)).IsEqualTo(new LodLevels(1, 1));
    }

    private readonly LodSelection _remembering = new();

    private static IReadbackRenderer? Backend()
    {
        // Baseline capabilities: the levels are told apart by their buffers, which multi-draw pools into one page.
        try { return TestBackend.CreateHeadlessBaseline(Size, Size); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter: {error.Message}");
            return null;
        }
    }

    private sealed record Levels(PbrPrimitive Fine, PbrPrimitive Medium, PbrPrimitive Coarse);

    private static (PbrScene Scene, Levels Levels) Scene(PbrRenderer pbr)
    {
        var (vertices, indices) = Procedural.UnitCube();
        var material = pbr.Materials.AddDefaultMaterial(new Vector4(0.6f, 0.8f, 0.4f, 1f));
        var levels = new Levels(pbr.UploadPrimitive(vertices, indices, material),
            pbr.UploadPrimitive(vertices, indices, material), pbr.UploadPrimitive(vertices, indices, material));
        var mesh = new PbrMesh([levels.Fine])
        {
            Lods = [new PbrMeshLod([levels.Medium], 0.5f), new PbrMeshLod([levels.Coarse], 0.2f), new PbrMeshLod([], 0.02f)],
        };
        var scene = new PbrScene
        {
            Camera = new PbrCamera { View = Matrix4x4.Identity, Projection = PbrMath.Perspective(MathF.PI / 2f, 1f, 0.1f, 200f) },
            ClearColor = new ColorRgba(0, 0, 0, 1),
        };
        scene.Lights.Add(new PbrLight { Type = PbrLightType.Directional, Direction = -Vector3.UnitY, CastsShadows = true });
        scene.Instances.Add(new PbrInstance { Mesh = mesh });
        return (scene, levels);
    }

    // The unit cube's bounding radius is √3/2 and the projection's Y scale 1, so its projected
    // size at distance d is √3/(2d).
    private static Matrix4x4 AtSize(float size) => Matrix4x4.CreateTranslation(0, 0, -MathF.Sqrt(3f) / 2f / size);

    private static int Binds(RecordingRenderer recording, PbrPrimitive primitive) =>
        recording.LastPresentedFrame.Commands.Count(command =>
            command.Kind == RenderCommandKind.SetIndexBuffer && command.SetIndexBuffer.Buffer == primitive.IndexBuffer);

    [Test]
    public async Task the_camera_and_shadow_maps_draw_the_levels_their_sizes_select()
    {
        using var backend = Backend();
        if (backend is null) return;
        var recording = new RecordingRenderer(backend) { HideMergedDraws = true };
        using var pbr = new PbrRenderer(recording, new FeatureSwitches(), Size, Size);
        var (scene, levels) = Scene(pbr);
        var instance = scene.Instances[0];

        instance.Model = AtSize(0.3f);
        pbr.RenderFrame(scene);
        var cameraBinds = Binds(recording, levels.Medium);
        await Assert.That(cameraBinds).IsGreaterThan(0);
        await Assert.That(Binds(recording, levels.Coarse)).IsGreaterThan(0);
        await Assert.That(Binds(recording, levels.Fine)).IsEqualTo(0);
        // The camera's level stays out of the shadow maps when the shadow level differs.
        scene.Lights[0].CastsShadows = false;
        pbr.RenderFrame(scene);
        await Assert.That(Binds(recording, levels.Medium)).IsEqualTo(cameraBinds);
        await Assert.That(Binds(recording, levels.Coarse)).IsEqualTo(0);
        scene.Lights[0].CastsShadows = true;

        // Hysteresis keeps level 1 just above its threshold, until the size clears the band.
        instance.Model = AtSize(0.52f);
        pbr.RenderFrame(scene);
        await Assert.That(Binds(recording, levels.Fine)).IsEqualTo(0);
        await Assert.That(Binds(recording, levels.Medium)).IsGreaterThan(0);
        instance.Model = AtSize(0.6f);
        pbr.RenderFrame(scene);
        await Assert.That(Binds(recording, levels.Fine)).IsGreaterThan(0);
        await Assert.That(Binds(recording, levels.Medium)).IsGreaterThan(0);

        // An empty last level draws nothing at all.
        instance.Model = AtSize(0.005f);
        pbr.RenderFrame(scene);
        await Assert.That(Binds(recording, levels.Fine) + Binds(recording, levels.Medium) + Binds(recording, levels.Coarse)).IsEqualTo(0);

        scene.Lod.ForcedLevel = 0;
        pbr.RenderFrame(scene);
        await Assert.That(Binds(recording, levels.Fine)).IsGreaterThan(0);
        await Assert.That(Binds(recording, levels.Medium) + Binds(recording, levels.Coarse)).IsEqualTo(0);
    }

    [Test]
    public async Task screen_sizes_must_decrease_from_level_to_level()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var (scene, levels) = Scene(pbr);
        scene.Instances[0] = new PbrInstance
        {
            Mesh = scene.Instances[0].Mesh with { Lods = [new PbrMeshLod([levels.Medium], 0.2f), new PbrMeshLod([levels.Coarse], 0.2f)] },
        };
        await Assert.That(() => pbr.RenderFrame(scene)).Throws<ArgumentException>();
    }

    [Test]
    public async Task errors_must_be_finite_and_not_decrease_and_every_level_has_one_or_none_does()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var (scene, levels) = Scene(pbr);
        var mesh = scene.Instances[0].Mesh;
        void Render(params PbrMeshLod[] lods)
        {
            scene.Instances[0] = new PbrInstance { Mesh = mesh with { Lods = lods } };
            pbr.RenderFrame(scene);
        }
        PbrMeshLod Medium(float error) => PbrMeshLod.ByError([levels.Medium], error);
        PbrMeshLod Coarse(float error) => PbrMeshLod.ByError([levels.Coarse], error);

        Render(Medium(0f), Coarse(0f));
        Render(Medium(0.1f), Coarse(0.1f));
        await Assert.That(() => Render(Medium(0.2f), Coarse(0.1f))).Throws<ArgumentException>();
        await Assert.That(() => Render(Medium(-0.1f))).Throws<ArgumentException>();
        await Assert.That(() => Render(Medium(float.NaN))).Throws<ArgumentException>();
        await Assert.That(() => Render(Medium(0.1f), Coarse(float.PositiveInfinity))).Throws<ArgumentException>();
        await Assert.That(() => Render(Medium(0.1f), new PbrMeshLod([levels.Coarse], 0.2f))).Throws<ArgumentException>();
        await Assert.That(() => Render(new PbrMeshLod([levels.Medium], 0.2f), Coarse(0.1f))).Throws<ArgumentException>();
    }
}
