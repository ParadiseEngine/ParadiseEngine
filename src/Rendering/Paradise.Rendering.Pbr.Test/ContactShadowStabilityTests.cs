using System.Numerics;
using System.Runtime.CompilerServices;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Contact shadows add no shadow where nothing blocks the light, and their dither moves
/// between frames when TAA can average it (#409).</summary>
public class ContactShadowStabilityTests
{
    private const uint Size = 192;

    private static WebGpuRenderer? Backend()
    {
        try { return WebGpuRenderer.CreateHeadless(Size, Size); }
        catch (Exception ex) when (ex is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter available: {ex.Message}");
            return null;
        }
    }

    private static int DarkenedPixels(byte[] clear, byte[] shadow) =>
        Enumerable.Range(0, clear.Length / 4).Count(i =>
            clear[i * 4] + clear[i * 4 + 1] + clear[i * 4 + 2] > shadow[i * 4] + shadow[i * 4 + 1] + shadow[i * 4 + 2] + 12);

    private static byte[] Capture(PbrRenderer pbr, WebGpuRenderer backend, PbrScene scene)
    {
        pbr.RenderFrame(scene);
        return (byte[])backend.ReadbackColor(out _, out _).Clone();
    }

    /// <summary>A slab whose top face fills the view, <paramref name="viewAngle"/> degrees off the camera
    /// axis, lit 33 degrees above the face from the side: nothing in the scene can block the light.</summary>
    private static PbrScene SlopeScene(PbrMesh slab, float viewAngle)
    {
        var tilt = Matrix4x4.CreateRotationX((90f - viewAngle) * MathF.PI / 180f);
        var normal = Vector3.TransformNormal(Vector3.UnitY, tilt);
        var eye = new Vector3(0, 0, 40);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                Position = eye,
                View = PbrMath.LookAt(eye, Vector3.Zero, Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 6, 1, 0.1f, 200),
            },
            Ambient = new PbrAmbient { Sky = new Vector3(0.03f), Equator = new Vector3(0.03f), Ground = new Vector3(0.03f), Flat = true },
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
        };
        scene.Instances.Add(new PbrInstance { Mesh = slab, Model = Matrix4x4.CreateScale(30, 0.2f, 30) * tilt });
        scene.Lights.Add(new PbrLight
        {
            Direction = Vector3.Normalize(normal * 0.55f + Vector3.UnitX * 0.84f),
            Intensity = 2,
            CastsShadows = true,
            SoftShadows = true,
        });
        return scene;
    }

    [Test]
    public async Task an_unblocked_slope_seen_at_a_grazing_angle_casts_no_contact_shadow_on_itself()
    {
        using var backend = Backend();
        if (backend is null) return;
        var switches = new FeatureSwitches();
        switches.Set(PbrFeatures.Shadows.Id, false);
        using var pbr = new PbrRenderer(backend, switches, Size, Size);
        var (vertices, indices) = Procedural.UnitCube();
        var material = pbr.Materials.AddDefaultMaterial(new Vector4(0.7f, 0.7f, 0.7f, 1), roughness: 1);
        var slab = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]);

        // Before the slope bias, 65, 70 and 75 degrees shadowed whole pixel rows of the slab.
        var falseShadow = new Dictionary<float, int>();
        foreach (var viewAngle in new[] { 50f, 60f, 65f, 70f, 75f, 80f, 85f })
        {
            var scene = SlopeScene(slab, viewAngle);
            var clear = Capture(pbr, backend, scene);
            scene.ContactShadows = new PbrContactShadows { Enabled = true, Length = 0.3f };
            falseShadow[viewAngle] = DarkenedPixels(clear, Capture(pbr, backend, scene));
        }

        await Assert.That(falseShadow.Values.Sum()).IsEqualTo(0);
    }

    /// <summary>A long wall on a floor, lit from behind, seen through an orthographic camera
    /// <paramref name="distance"/> metres back along its axis: the view is identical at any distance,
    /// and the wall's contact shadow runs along its whole base, across the frame.</summary>
    private static PbrScene OrthographicWallScene(PbrMesh box, float distance)
    {
        var axis = Vector3.Normalize(new Vector3(0, 1, 1));
        var eye = axis * distance;
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                Position = eye,
                View = PbrMath.LookAt(eye, Vector3.Zero, Vector3.UnitY),
                Projection = PbrMath.Orthographic(6, 1, distance - 30, distance + 30),
            },
            Ambient = new PbrAmbient { Sky = new Vector3(0.03f), Equator = new Vector3(0.03f), Ground = new Vector3(0.03f), Flat = true },
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
        };
        scene.Instances.Add(new PbrInstance { Mesh = box, Model = Matrix4x4.CreateScale(40, 0.1f, 40) * Matrix4x4.CreateTranslation(0, -0.05f, 0) });
        scene.Instances.Add(new PbrInstance { Mesh = box, Model = Matrix4x4.CreateScale(12, 1.2f, 0.4f) * Matrix4x4.CreateTranslation(0, 0.6f, -0.5f) });
        scene.Lights.Add(new PbrLight
        {
            Direction = Vector3.Normalize(new Vector3(0.2f, 0.7f, -1)),
            Intensity = 2,
            CastsShadows = true,
            SoftShadows = true,
        });
        return scene;
    }

    /// <summary>Every ray of an orthographic view runs along the camera's axis, so the slope bias must
    /// take its angle from that axis. Taken from the camera's position instead, a camera close to the
    /// scene overstates the slope off-centre until no real blocker fits inside the thickness.</summary>
    [Test]
    public async Task an_orthographic_cameras_distance_along_its_axis_does_not_change_contact_shadows()
    {
        using var backend = Backend();
        if (backend is null) return;
        var switches = new FeatureSwitches();
        switches.Set(PbrFeatures.Shadows.Id, false);
        using var pbr = new PbrRenderer(backend, switches, Size, Size);
        var (vertices, indices) = Procedural.UnitCube();
        var material = pbr.Materials.AddDefaultMaterial(new Vector4(0.7f, 0.7f, 0.7f, 1), roughness: 1);
        var box = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]);

        var darkened = new List<int>();
        foreach (var distance in new[] { 0.4f, 40f })
        {
            var scene = OrthographicWallScene(box, distance);
            var clear = Capture(pbr, backend, scene);
            scene.ContactShadows = new PbrContactShadows { Enabled = true, Length = 0.5f, Thickness = 0.2f };
            darkened.Add(DarkenedPixels(clear, Capture(pbr, backend, scene)));
        }

        await Assert.That(darkened[1]).IsGreaterThan(100);
        await Assert.That(Math.Abs(darkened[0] - darkened[1])).IsLessThanOrEqualTo(darkened[1] / 20);
    }

    [Test]
    public async Task the_frame_carries_the_taa_sample_and_zero_without_taa()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var buffer = backend.Buffers.Single(entry => entry.Value.Name == "PbrFrameUniforms").Key;
        var (vertices, indices) = Procedural.UnitCube();
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(new Vector3(0, 1, 6), Vector3.Zero, Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 3f, 1f, 0.1f, 100f),
                Position = new Vector3(0, 1, 6),
            },
            Taa = new PbrTaa { Enabled = true },
        };
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, pbr.Materials.AddDefaultMaterial(Vector4.One))]) });

        var samples = new List<float>();
        for (var frame = 0; frame < 3; frame++)
        {
            pbr.RenderFrame(scene);
            samples.Add(TemporalSample(backend, buffer));
        }
        scene.Taa = new PbrTaa();
        pbr.RenderFrame(scene);

        await Assert.That(samples).IsEquivalentTo(new[] { 1f, 2f, 3f });
        await Assert.That(TemporalSample(backend, buffer)).IsEqualTo(0f);
    }

    private static FrameUniformsGpu s_layout;

    private static float TemporalSample(ResourceTrackingRenderer backend, BufferHandle buffer)
    {
        var time = (int)Unsafe.ByteOffset(ref Unsafe.As<FrameUniformsGpu, byte>(ref s_layout), ref Unsafe.As<Vector4, byte>(ref s_layout.Time));
        return BitConverter.ToSingle(backend.BufferData[buffer], time + sizeof(float));
    }
}
