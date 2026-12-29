using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Sdf.Test;

/// <summary>Shared GPU-test plumbing: a headless backend, linear-output scenes and BGRA pixels.</summary>
internal static class TestFrame
{
    public static readonly Vector3 SkyBlue = new(0f, 0f, 1f);

    public static IReadbackRenderer? Backend(uint size)
    {
        try
        {
            return TestBackend.CreateHeadless(size, size);
        }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter: {error.Message}");
            return null;
        }
    }

    /// <summary>A renderer that builds the scene and probe programs its frames run, and no others.</summary>
    /// <remarks>A device compiles each program anew, and lavapipe keeps none between devices: built up front, as a
    /// game's renderer builds them, they took 228 of the suite's 344 seconds on Vulkan in CI.
    /// <see cref="SdfComputeProgramTests"/> builds them all.</remarks>
    public static SdfRenderer Renderer(IRenderer backend, FeatureSwitches switches, uint width, uint height) =>
        new(backend, switches, width, height, logger: null, buildsProgramsUpFront: false);

    /// <summary>A scene whose pixels are predictable: flat sky, no ambient, no tone curve.</summary>
    public static SdfScene LinearScene(SdfCamera camera) => new()
    {
        Camera = camera,
        Sky = new SdfSky { Zenith = SkyBlue, Horizon = SkyBlue, Ground = SkyBlue, AmbientIntensity = 0f },
        Tonemap = new SdfTonemap { Mode = SdfTonemapMode.Linear },
    };

    public static SdfCamera Perspective(Vector3 eye, Vector3 target, float fovY = MathF.PI / 3f, float near = 1f, float far = 30f) => new()
    {
        View = Matrix4x4.CreateLookAt(eye, target, Vector3.UnitY),
        Projection = Matrix4x4.CreatePerspectiveFieldOfView(fovY, 1f, near, far),
    };

    public static SdfCamera Orthographic(Vector3 eye, Vector3 target, float size) => new()
    {
        View = Matrix4x4.CreateLookAt(eye, target, Vector3.UnitY),
        Projection = Matrix4x4.CreateOrthographic(size, size, 0.1f, 30f),
    };

    public static SdfMaterial Emissive(float r, float g, float b) => new(Vector3.Zero, 1f, 0f, new Vector3(r, g, b));

    /// <summary>Every primitive kind and operation, each with its own emission, so a pixel's
    /// color says which shapes the trace blended.</summary>
    public static SdfScene ParityScene()
    {
        var scene = LinearScene(Perspective(new Vector3(2.5f, 2.2f, 4.5f), new Vector3(0f, 0.6f, 0f), MathF.PI / 3.5f, 0.5f));
        scene.Shapes.Add(SdfShape.Plane() with { Material = Emissive(0.2f, 0.2f, 0.2f) });
        scene.Shapes.Add(SdfShape.Sphere(new Vector3(0f, 0.9f, 0f), 0.8f) with
        {
            Smoothness = 0.3f,
            Material = Emissive(0.9f, 0.1f, 0.1f),
        });
        scene.Shapes.Add(SdfShape.Box(
            Matrix4x4.CreateRotationY(0.5f) * Matrix4x4.CreateTranslation(1.1f, 0.5f, 0.3f), new Vector3(0.5f), 0.1f) with
        {
            Smoothness = 0.25f,
            Material = Emissive(0.1f, 0.8f, 0.1f),
        });
        scene.Shapes.Add(SdfShape.Sphere(new Vector3(0.3f, 1.3f, 0.7f), 0.4f) with
        {
            Operation = SdfOperation.Subtraction,
            Smoothness = 0.1f,
        });
        scene.Shapes.Add(SdfShape.Torus(
            Matrix4x4.CreateRotationX(1.2f) * Matrix4x4.CreateTranslation(-1.4f, 0.8f, 0.4f), 0.5f, 0.18f) with
        {
            Material = Emissive(0.1f, 0.3f, 0.9f),
        });
        scene.Shapes.Add(SdfShape.Capsule(
            Matrix4x4.CreateScale(1.5f) * Matrix4x4.CreateRotationZ(0.6f) * Matrix4x4.CreateTranslation(-0.4f, 0.6f, 1.8f), 0.15f, 0.3f) with
        {
            Material = Emissive(0.9f, 0.8f, 0.1f),
        });
        scene.Shapes.Add(SdfShape.Cylinder(Matrix4x4.CreateTranslation(1.9f, 0.4f, 1.9f), 0.3f, 0.4f, 0.05f) with
        {
            Material = Emissive(0.7f, 0.2f, 0.8f),
        });
        scene.Shapes.Add(SdfShape.RoundCone(
            Matrix4x4.CreateScale(1.2f) * Matrix4x4.CreateRotationX(-0.5f) * Matrix4x4.CreateTranslation(0.7f, 0.45f, 1.9f), 0.22f, 0.08f, 0.3f) with
        {
            Smoothness = 0.15f,
            Material = Emissive(0.9f, 0.5f, 0.2f),
        });
        scene.Shapes.Add(SdfShape.RevolvedRectangle(
            Matrix4x4.CreateRotationZ(0.3f) * Matrix4x4.CreateTranslation(-0.9f, 0.25f, -0.9f), 0.35f, 0.15f, 0.08f, 0.03f) with
        {
            Smoothness = 0.1f,
            Material = Emissive(0.2f, 0.8f, 0.8f),
        });
        // Clips the ground to a disc, so the horizon is sky.
        scene.Shapes.Add(SdfShape.Sphere(Vector3.Zero, 5f) with
        {
            Operation = SdfOperation.Intersection,
            Material = Emissive(0.5f, 0.5f, 0.1f),
        });
        return scene;
    }

    /// <summary>Instances of three groups, every operation among them, rotated and scaled, some
    /// touching each other or within blend reach of a scene shape, each group with its own emission.</summary>
    public static SdfScene InstancedParityScene()
    {
        var scene = LinearScene(Perspective(new Vector3(2.5f, 2.2f, 4.5f), new Vector3(0f, 0.6f, 0f), MathF.PI / 3.5f, 0.5f));
        scene.Shapes.Add(SdfShape.Plane() with { Material = Emissive(0.2f, 0.2f, 0.2f) });
        // A blend and a subtraction in the scene, both reaching instances they must leave as they are.
        scene.Shapes.Add(SdfShape.Sphere(new Vector3(-0.2f, 0.5f, 0f), 0.45f) with { Smoothness = 0.4f, Material = Emissive(0.9f, 0.1f, 0.1f) });
        scene.Shapes.Add(SdfShape.Sphere(new Vector3(1.2f, 0.9f, 0.6f), 0.35f) with { Operation = SdfOperation.Subtraction, Smoothness = 0.1f });
        scene.Shapes.Add(SdfShape.Sphere(Vector3.Zero, 5f) with { Operation = SdfOperation.Intersection, Material = Emissive(0.5f, 0.5f, 0.1f) });

        var blob = new SdfShapeGroup();
        blob.Shapes.Add(SdfShape.Sphere(new Vector3(0f, 0.45f, 0f), 0.35f) with { Material = Emissive(0.1f, 0.8f, 0.1f) });
        blob.Shapes.Add(SdfShape.Box(Matrix4x4.CreateRotationY(0.4f) * Matrix4x4.CreateTranslation(0.3f, 0.3f, 0f), new Vector3(0.22f), 0.04f) with
        {
            Smoothness = 0.2f,
            Material = Emissive(0.1f, 0.3f, 0.9f),
        });
        blob.Shapes.Add(SdfShape.Sphere(new Vector3(0.1f, 0.65f, 0.25f), 0.15f) with { Operation = SdfOperation.Subtraction, Smoothness = 0.05f });
        blob.Shapes.Add(SdfShape.Torus(Matrix4x4.CreateTranslation(0f, 0.08f, 0f), 0.35f, 0.07f) with { Smoothness = 0.1f, Material = Emissive(0.9f, 0.8f, 0.1f) });
        // An intersection, which reaches wherever its instances do.
        var rounded = new SdfShapeGroup();
        rounded.Shapes.Add(SdfShape.Box(Matrix4x4.CreateTranslation(0f, 0.3f, 0f), new Vector3(0.3f)) with { Material = Emissive(0.7f, 0.2f, 0.8f) });
        rounded.Shapes.Add(SdfShape.Sphere(new Vector3(0f, 0.3f, 0f), 0.38f) with
        {
            Operation = SdfOperation.Intersection,
            Smoothness = 0.05f,
            Material = Emissive(0.2f, 0.8f, 0.8f),
        });
        // A small hard sphere a wide blend later pulls in: farther than the scene from much of
        // the blend, yet part of it.
        var pulled = new SdfShapeGroup();
        pulled.Shapes.Add(SdfShape.Sphere(new Vector3(0.9f, 0.3f, 0f), 0.08f) with { Material = Emissive(0.9f, 0.4f, 0.6f) });
        pulled.Shapes.Add(SdfShape.Sphere(new Vector3(0f, 0.3f, 0f), 0.22f) with { Smoothness = 1.2f, Material = Emissive(0.3f, 0.6f, 0.3f) });
        scene.Groups.AddRange([blob, rounded, new SdfShapeGroup(), pulled]);

        scene.Instances.Add(new SdfInstance(0, Matrix4x4.CreateTranslation(0.45f, 0f, 0.1f)));
        scene.Instances.Add(new SdfInstance(0, Matrix4x4.CreateScale(1.4f) * Matrix4x4.CreateRotationY(2.2f) * Matrix4x4.CreateTranslation(-1.4f, 0f, 0.3f)));
        scene.Instances.Add(new SdfInstance(0, Matrix4x4.CreateScale(0.6f) * Matrix4x4.CreateRotationZ(0.5f) * Matrix4x4.CreateTranslation(0.6f, 0.9f, 1.6f)));
        // Touching the first: the two meet at a crease.
        scene.Instances.Add(new SdfInstance(1, Matrix4x4.CreateRotationY(0.7f) * Matrix4x4.CreateTranslation(1.2f, 0f, 0.5f)));
        scene.Instances.Add(new SdfInstance(1, Matrix4x4.CreateScale(1.8f) * Matrix4x4.CreateRotationX(0.3f) * Matrix4x4.CreateTranslation(-0.6f, 0.1f, -1.4f)));
        scene.Instances.Add(new SdfInstance(2, Matrix4x4.CreateTranslation(0f, 0.5f, 1.5f)));
        scene.Instances.Add(new SdfInstance(3, Matrix4x4.CreateRotationY(-0.6f) * Matrix4x4.CreateTranslation(-0.9f, 0f, 1.3f)));
        return scene;
    }

    /// <summary>Adds small spheres buried in the ground plane every caller's scene stands on, out of
    /// sight and out of reach of every ray the frame casts, until the scene has more shapes than
    /// the grid's threshold: the frame then runs the grid programs and should draw what it drew
    /// before. Buried rather than far, so that the grid stays as fine as the scene's own shapes make it.</summary>
    public static SdfScene WithFarShapes(SdfScene scene)
    {
        var count = SdfGrid.MinShapes + 64 - scene.Shapes.Count;
        for (var i = 0; i < count; i++)
            scene.Shapes.Add(SdfShape.Sphere(new Vector3((i % 25) * 0.24f - 3f, -0.8f - (i / 625) * 0.3f, (i / 25 % 25) * 0.24f - 3f), 0.1f) with
            {
                Smoothness = i % 3 == 0 ? 0.2f : 0f,
                Material = Emissive(1f, 0f, 1f),
            });
        return scene;
    }

    public static float DeviceDepth(SdfScene scene, Vector3 point)
    {
        var clip = Vector4.Transform(new Vector4(point, 1f), scene.Camera.View * scene.Camera.Projection);
        return clip.Z / clip.W;
    }

    public static byte[] Render(IReadbackRenderer backend, SdfRenderer renderer, SdfScene scene)
    {
        renderer.RenderFrame(scene);
        return backend.ReadbackColor(out _, out _);
    }

    /// <summary>Red, green and blue of one pixel of a top-down BGRA readback.</summary>
    public static (int R, int G, int B) Pixel(byte[] pixels, uint size, int x, int y)
    {
        var offset = (y * (int)size + x) * 4;
        return (pixels[offset + 2], pixels[offset + 1], pixels[offset]);
    }

    public static float ToSrgb(float value)
    {
        value = Math.Clamp(value, 0f, 1f);
        return value <= 0.0031308f ? value * 12.92f : 1.055f * MathF.Pow(value, 1f / 2.4f) - 0.055f;
    }

    public static (int R, int G, int B) Encode(Vector3 linear) => (
        (int)MathF.Round(ToSrgb(linear.X) * 255f), (int)MathF.Round(ToSrgb(linear.Y) * 255f), (int)MathF.Round(ToSrgb(linear.Z) * 255f));

    public static bool Near((int R, int G, int B) a, (int R, int G, int B) b, int tolerance) =>
        Math.Abs(a.R - b.R) <= tolerance && Math.Abs(a.G - b.G) <= tolerance && Math.Abs(a.B - b.B) <= tolerance;

    /// <summary>Offsets from a pixel's center, in pixels, that still lie well inside it.</summary>
    /// <remarks>A pixel whose CPU answer is the same at all of them does not sit on a silhouette
    /// or seam, so no rounding difference between float pipelines excuses a GPU disagreement.</remarks>
    public static readonly Vector2[] Interior = [new(-0.25f, -0.25f), new(0.25f, -0.25f), new(-0.25f, 0.25f), new(0.25f, 0.25f)];

    public static Vector2 PixelCenter(int x, int y) => new(x + 0.5f, y + 0.5f);

    /// <summary>What the renderer traces through a screen point, evaluated on the CPU.</summary>
    public static bool TryCpuHit(SdfField field, SdfScene scene, uint size, Vector2 screen, out Vector3 point)
    {
        point = default;
        var viewProjection = scene.Camera.View * scene.Camera.Projection;
        if (!SdfMath.TryScreenPointToRay(screen, new Vector2(size), viewProjection,
                out var origin, out var direction, out var length))
            return false;
        var tracing = scene.Tracing;
        if (!field.TryRaycast(origin, direction, MathF.Min(length, tracing.MaxDistance), out var distance,
                tracing.MaxSteps, tracing.SurfaceEpsilon))
            return false;
        point = origin + direction * distance;
        return true;
    }
}
