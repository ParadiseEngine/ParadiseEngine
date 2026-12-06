using System.Numerics;

namespace Paradise.Rendering.Sdf.Benchmarks;

/// <summary>A named scene the benchmark renders, still, at a given aspect ratio.</summary>
/// <param name="MinimumWarmup">Frames to render before timing, at least: probes need about a
/// hundred to converge before their image means anything.</param>
internal sealed record BenchScene(string Name, Func<float, SdfScene> Build, int MinimumWarmup = 0);

/// <summary>The scenes the README's Cost section names, and the ones issues compare images on.</summary>
internal static class BenchScenes
{
    /// <summary>Animation time the garden is frozen at.</summary>
    private const float GardenTime = 3f;

    private static readonly Vector3 s_target = new(0f, 1.1f, 0f);
    private static readonly Vector3 s_die = new(-3.2f, 0.9f, 0.4f);
    private static readonly SdfMaterial s_ground = new(new Vector3(0.42f, 0.4f, 0.37f), 0.9f);
    private static readonly SdfMaterial s_ivory = new(new Vector3(0.88f, 0.84f, 0.74f), 0.35f);
    private static readonly SdfMaterial s_gold = new(new Vector3(1f, 0.77f, 0.34f), 0.28f, 1f);
    private static readonly SdfMaterial s_moss = new(new Vector3(0.25f, 0.62f, 0.3f), 0.6f);
    private static readonly SdfMaterial s_slate = new(new Vector3(0.36f, 0.4f, 0.48f), 0.45f);
    private static readonly SdfMaterial s_brick = new(new Vector3(0.78f, 0.22f, 0.12f), 0.8f);
    private static readonly SdfMaterial s_plaster = new(new Vector3(0.8f, 0.8f, 0.78f), 0.9f);
    private static readonly SdfMaterial s_chrome = new(new Vector3(0.95f, 0.95f, 0.97f), 0.05f, 1f);

    private static readonly Vector3[] s_blobColors =
    [
        new(0.92f, 0.22f, 0.2f), new(0.95f, 0.55f, 0.12f), new(0.2f, 0.5f, 0.95f),
        new(0.6f, 0.25f, 0.85f), new(0.15f, 0.75f, 0.7f),
    ];

    public static readonly BenchScene[] All =
    [
        new("blended12", aspect => Garden(aspect, extras: false)),
        new("blended12-unshadowed", aspect => Unshadowed(Garden(aspect, extras: false))),
        new("ground16", Ground16),
        new("ground16-unshadowed", aspect => Unshadowed(Ground16(aspect))),
        new("shapes64", aspect => Field(aspect, 64)),
        new("shapes128", aspect => Field(aspect, 128)),
        new("shapes256", aspect => Field(aspect, 256)),
        new("shapes1024", aspect => Field(aspect, 1024)),
        new("shapes4096", aspect => Field(aspect, 4096)),
        // Under the grid's threshold, then the same crowd on the grid: what the grid changes.
        new("crowd60", aspect => Crowd(aspect, 60, instanced: false)),
        new("crowd60-grid", aspect => Buried(Crowd(aspect, 60, instanced: false))),
        // Each crowd also placed as instances of its five groups, which always run the grid programs.
        new("crowd60-instanced", aspect => Crowd(aspect, 60, instanced: true)),
        new("crowd512", aspect => Crowd(aspect, 512, instanced: false)),
        new("crowd512-instanced", aspect => Crowd(aspect, 512, instanced: true)),
        new("crowd2048", aspect => Crowd(aspect, 2048, instanced: false)),
        new("crowd2048-instanced", aspect => Crowd(aspect, 2048, instanced: true)),
        new("crowd3072", aspect => Crowd(aspect, 3072, instanced: false)),
        new("crowd3072-instanced", aspect => Crowd(aspect, 3072, instanced: true)),
        new("crowd16384-instanced", aspect => Crowd(aspect, 16384, instanced: true)),
        new("crowd65536-instanced", aspect => Crowd(aspect, 65536, instanced: true)),
        new("street4096", aspect => Street(aspect, 4096)),
        new("street16384", aspect => Street(aspect, 16384)),
        new("street65536", aspect => Street(aspect, 65536)),
        // #493: tracing distance cut where the last ray leaves the field's box: the ceiling of ending sky rays there.
        new("street4096-clipped", aspect => Street(aspect, 4096, clipped: true)),
        new("street16384-clipped", aspect => Street(aspect, 16384, clipped: true)),
        new("street65536-clipped", aspect => Street(aspect, 65536, clipped: true)),
        new("crowd512-clipped", aspect => Crowd(aspect, 512, instanced: false, clipped: true)),
        new("crowd3072-clipped", aspect => Crowd(aspect, 3072, instanced: false, clipped: true)),
        new("crowd3072-instanced-clipped", aspect => Crowd(aspect, 3072, instanced: true, clipped: true)),
        new("crowd65536-instanced-clipped", aspect => Crowd(aspect, 65536, instanced: true, clipped: true)),
        // #493 item 7: the instanced crowds with stand-ins for their five groups, from eye height, and
        // the larger two also seen from above, where the far crowd fills the frame.
        new("crowd3072-instanced-standins", aspect => Crowd(aspect, 3072, instanced: true, standIns: true)),
        new("crowd16384-instanced-standins", aspect => Crowd(aspect, 16384, instanced: true, standIns: true)),
        new("crowd65536-instanced-standins", aspect => Crowd(aspect, 65536, instanced: true, standIns: true)),
        new("crowd16384-instanced-aerial", aspect => Crowd(aspect, 16384, instanced: true, aerial: true)),
        new("crowd16384-instanced-aerial-standins", aspect => Crowd(aspect, 16384, instanced: true, standIns: true, aerial: true)),
        new("crowd65536-instanced-aerial", aspect => Crowd(aspect, 65536, instanced: true, aerial: true)),
        new("crowd65536-instanced-aerial-standins", aspect => Crowd(aspect, 65536, instanced: true, standIns: true, aerial: true)),
        new("lamps32", aspect => Lamps(Field(aspect, 64), 32, shadowed: 3)),
        new("lamps128", aspect => Lamps(Field(aspect, 64), 128, shadowed: 3)),
        // With the sun, as many lights as a scene may hold.
        new("lamps255", aspect => Lamps(Field(aspect, 64), 255, shadowed: 3)),
        // MEASUREMENT (#493): more lamps casting shadows, past what the mask holds by index.
        new("lamps32-shadowed8", aspect => Lamps(Field(aspect, 64), 32, shadowed: 8)),
        new("lamps32-shadowed32", aspect => Lamps(Field(aspect, 64), 32, shadowed: 32)),
        new("lamps128-shadowed16", aspect => Lamps(Field(aspect, 64), 128, shadowed: 16)),
        new("lamps128-shadowed128", aspect => Lamps(Field(aspect, 64), 128, shadowed: 128)),
        new("thin64", Thin64),
        new("late-blend64", LateBlend64),
        new("garden", aspect => Garden(aspect, extras: true)),
        new("garden-unshadowed", aspect => Unshadowed(Garden(aspect, extras: true))),
        new("garden-reflections", aspect => Garden(aspect, extras: true, reflections: true)),
        new("garden-gi", aspect => Garden(aspect, extras: true, gi: true), 120),
        new("garden-gi-unweighed", aspect => Unweighed(Garden(aspect, extras: true, gi: true)), 120),
        new("garden-gi-unread", aspect => Unread(Garden(aspect, extras: true, gi: true)), 120),
        new("garden-all", aspect => Garden(aspect, extras: true, reflections: true, gi: true, post: true), 120),
        new("garden-fxaa", aspect => With(Garden(aspect, extras: true), scene => scene.Fxaa = new SdfFxaa { Enabled = true })),
        new("garden-temporal", aspect => With(Garden(aspect, extras: true), scene => scene.Temporal = new SdfTemporal { Enabled = true })),
        new("primitives-475", Primitives475),
        new("aa-torus", AaTorus),
        new("aa-torus-fxaa", aspect => With(AaTorus(aspect), scene => scene.Fxaa = new SdfFxaa { Enabled = true })),
        new("aa-torus-temporal", aspect => With(AaTorus(aspect), scene => scene.Temporal = new SdfTemporal { Enabled = true })),
        new("aa-capsules", AaCapsules),
        new("aa-capsules-fxaa", aspect => With(AaCapsules(aspect), scene => scene.Fxaa = new SdfFxaa { Enabled = true })),
        new("aa-capsules-temporal", aspect => With(AaCapsules(aspect), scene => scene.Temporal = new SdfTemporal { Enabled = true })),
        new("shadow-s4", aspect => Shadows(aspect, 4f)),
        new("shadow-s16", aspect => Shadows(aspect, 16f)),
        new("shadow-s64", aspect => Shadows(aspect, 64f)),
        new("shadow-low-sun", LowSun),
    ];

    /// <summary>Probes traced and blended but read by no pixel: the probe program and passes alone.</summary>
    private static SdfScene Unread(SdfScene scene)
    {
        scene.Gi = scene.Gi with { Intensity = 0f };
        return scene;
    }

    /// <summary>Probes that light every pixel without weighing them by whether the field is clear on the way.</summary>
    private static SdfScene Unweighed(SdfScene scene)
    {
        scene.Gi = scene.Gi with { Visibility = false };
        return scene;
    }

    private static SdfScene Unshadowed(SdfScene scene)
    {
        scene.Tracing = scene.Tracing with { Shadows = false };
        return scene;
    }

    /// <summary>Count instances of three figures, a tree and a lamp post, about 20 shapes each,
    /// scattered over a ground plane two metres apart and seen from eye height at the edge, as a
    /// town square. Instanced, the scene places its five groups; otherwise every instance's shapes
    /// are expanded into the scene's own list, as a host would without instancing. With stand-ins,
    /// each group names a simpler one to draw where its instances look small.</summary>
    /// <summary>MEASUREMENT (#493): the last crowd built: each copied shape's instance (-1 for none),
    /// where each instance stands, whether it is a figure (which walks) and the field's half side.</summary>
    internal static (List<int> Owners, Vector3[] Standing, bool[] Walkers, float Half)? LastCrowd;

    private static SdfScene Crowd(float aspect, int count, bool instanced, bool clipped = false, bool standIns = false, bool aerial = false)
    {
        var side = MathF.Sqrt(count) * 2f;
        var scene = NewScene(default);
        var eye = aerial ? new Vector3(-0.1f * side, 0.2f * side, 0.5f * side + 2f) : new Vector3(-0.1f * side, 1.7f, 0.5f * side + 2f);
        scene.Camera = new SdfCamera
        {
            View = Matrix4x4.CreateLookAt(eye, aerial ? Vector3.Zero : new Vector3(0.1f * side, 0.8f, -0.5f * side), Vector3.UnitY),
            Projection = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, aspect, 0.1f, 1.6f * side + 10f),
        };
        scene.Tracing = scene.Tracing with { MaxDistance = clipped ? Leaving(eye, 0.5f * side + 1.2f, 4.2f) : 1.6f * side + 10f };
        scene.Lights.Add(Sun());
        scene.Shapes.Add(SdfShape.Plane() with { Material = s_ground });
        var groups = CrowdGroups();
        if (standIns)
        {
            // MEASUREMENT (#493): SDF_MEASURE_AUTOSTANDINS=k makes them from the groups, k parts each.
            var simple = int.TryParse(Environment.GetEnvironmentVariable("SDF_MEASURE_AUTOSTANDINS"), out var parts)
                ? groups.Select(group => AutoStandIns.Make(group, parts)).ToArray()
                : StandIns();
            for (var g = 0; g < simple.Length; g++) groups[g].StandIn = new SdfStandIn(groups.Length + g);
            groups = [.. groups, .. simple];
        }
        var random = new Random(394);
        // MEASUREMENT (#493): which instance each copied shape belongs to, and where each stands.
        var owners = new List<int> { -1 };
        var standing = new Vector3[count];
        var walkers = new bool[count];
        LastCrowd = (owners, standing, walkers, 0.5f * side);
        for (var i = 0; i < count; i++)
        {
            var at = new Vector3(((float)random.NextDouble() - 0.5f) * side, 0f, ((float)random.NextDouble() - 0.5f) * side);
            var group = i % 7 < 5 ? i % 3 : 3 + i % 2;
            standing[i] = at;
            walkers[i] = group < 3;
            var scale = 0.85f + 0.3f * (float)random.NextDouble();
            var place = Matrix4x4.CreateScale(scale)
                * Matrix4x4.CreateRotationY((float)random.NextDouble() * MathF.Tau) * Matrix4x4.CreateTranslation(at);
            if (instanced)
            {
                scene.Instances.Add(new SdfInstance(group, place));
            }
            else
            {
                // A copy keeps its blend radii in world units, where an instance scales them.
                foreach (var shape in groups[group].Shapes)
                {
                    scene.Shapes.Add(shape with { Transform = shape.Transform * place });
                    owners.Add(i);
                }
            }
        }
        if (instanced) scene.Groups.AddRange(groups);
        return scene;
    }

    /// <summary>The scene with small spheres buried in its ground, enough that it folds through
    /// the grid: against the scene alone, what the grid changes. Buried rather than far, so that
    /// the grid's cells stay as narrow as the scene's own shapes make them.</summary>
    private static SdfScene Buried(SdfScene scene)
    {
        for (var i = 0; scene.Shapes.Count <= 1100; i++)
            scene.Shapes.Add(SdfShape.Sphere(new Vector3((i % 30) * 0.4f - 6f, -1f - (i / 900) * 0.4f, (i / 30 % 30) * 0.4f - 6f), 0.12f));
        return scene;
    }

    /// <summary>The farthest a ray from the eye travels before it leaves the box over a square field
    /// of that half side and height for good: past it no ray can hit a shape of the field.</summary>
    private static float Leaving(Vector3 eye, float halfSide, float top)
    {
        var farthest = 0f;
        foreach (var x in (ReadOnlySpan<float>)[-halfSide, halfSide])
        foreach (var y in (ReadOnlySpan<float>)[0f, top])
        foreach (var z in (ReadOnlySpan<float>)[-halfSide, halfSide])
            farthest = MathF.Max(farthest, Vector3.Distance(eye, new Vector3(x, y, z)));
        return farthest + 0.5f;
    }

    /// <summary>Stand-ins for the crowd's five groups, in the same order, in their colors and about
    /// their outlines: a figure as its legs, body, arms and head, and a hat where it wears one; a
    /// tree as its trunk and three crowns; a lamp post as its pole, lamp and cap.</summary>
    private static SdfShapeGroup[] StandIns()
    {
        static SdfShapeGroup Figure(Vector3 shirt, bool hat)
        {
            var group = new SdfShapeGroup();
            var skin = new SdfMaterial(new Vector3(0.85f, 0.65f, 0.5f), 0.6f);
            var cloth = new SdfMaterial(shirt, 0.8f);
            var dark = new SdfMaterial(new Vector3(0.15f, 0.15f, 0.2f), 0.7f);
            var s = group.Shapes;
            s.Add(SdfShape.Box(Matrix4x4.CreateTranslation(0f, 0.38f, 0.01f), new Vector3(0.17f, 0.38f, 0.09f), 0.07f) with { Material = dark });
            s.Add(SdfShape.RoundCone(Matrix4x4.CreateTranslation(0f, 0.95f, 0f), 0.2f, 0.16f, 0.25f) with { Material = cloth, Smoothness = 0.08f });
            s.Add(SdfShape.Capsule(Matrix4x4.CreateRotationZ(0.25f) * Matrix4x4.CreateTranslation(-0.28f, 1.0f, 0f), 0.06f, 0.29f) with { Material = cloth, Smoothness = 0.05f });
            s.Add(SdfShape.Capsule(Matrix4x4.CreateRotationZ(-0.25f) * Matrix4x4.CreateTranslation(0.28f, 1.0f, 0f), 0.06f, 0.29f) with { Material = cloth, Smoothness = 0.05f });
            s.Add(SdfShape.Sphere(new Vector3(0f, 1.57f, 0.01f), 0.16f) with { Material = skin, Smoothness = 0.06f });
            if (hat) s.Add(SdfShape.Cylinder(Matrix4x4.CreateTranslation(0f, 1.76f, 0f), 0.12f, 0.1f, 0.01f) with { Material = dark });
            return group;
        }
        var tree = new SdfShapeGroup();
        var leaves = new SdfMaterial(new Vector3(0.25f, 0.55f, 0.2f), 0.8f);
        tree.Shapes.Add(SdfShape.Cylinder(Matrix4x4.CreateTranslation(0f, 1f, 0f), 0.12f, 1f, 0.03f) with { Material = new SdfMaterial(new Vector3(0.4f, 0.28f, 0.18f), 0.9f) });
        tree.Shapes.Add(SdfShape.Sphere(new Vector3(0.2f, 2.3f, 0.15f), 0.62f) with { Material = leaves, Smoothness = 0.25f });
        tree.Shapes.Add(SdfShape.Sphere(new Vector3(-0.22f, 2.4f, -0.12f), 0.6f) with { Material = leaves, Smoothness = 0.25f });
        tree.Shapes.Add(SdfShape.Sphere(new Vector3(0f, 2.85f, 0f), 0.45f) with { Material = leaves, Smoothness = 0.25f });
        var post = new SdfShapeGroup();
        var iron = new SdfMaterial(new Vector3(0.2f, 0.2f, 0.22f), 0.4f, 1f);
        post.Shapes.Add(SdfShape.Cylinder(Matrix4x4.CreateTranslation(0f, 1.5f, 0f), 0.06f, 1.5f) with { Material = iron });
        post.Shapes.Add(SdfShape.Box(Matrix4x4.CreateTranslation(0f, 3.1f, 0f), new Vector3(0.14f, 0.18f, 0.14f), 0.02f) with { Material = new SdfMaterial(Vector3.One, 0.3f, 0f, new Vector3(4f, 3.4f, 2.4f)) });
        post.Shapes.Add(SdfShape.RoundCone(Matrix4x4.CreateTranslation(0f, 3.32f, 0f), 0.18f, 0.03f, 0.12f) with { Material = iron, Smoothness = 0.03f });
        return [Figure(new Vector3(0.8f, 0.25f, 0.2f), false), Figure(new Vector3(0.2f, 0.4f, 0.8f), true), Figure(new Vector3(0.9f, 0.8f, 0.3f), true), tree, post];
    }

    private static SdfShapeGroup[] CrowdGroups()
    {
        static SdfShapeGroup Figure(Vector3 shirt, bool hat)
        {
            var group = new SdfShapeGroup();
            var skin = new SdfMaterial(new Vector3(0.85f, 0.65f, 0.5f), 0.6f);
            var cloth = new SdfMaterial(shirt, 0.8f);
            var dark = new SdfMaterial(new Vector3(0.15f, 0.15f, 0.2f), 0.7f);
            var s = group.Shapes;
            s.Add(SdfShape.Capsule(Matrix4x4.CreateTranslation(-0.09f, 0.42f, 0f), 0.08f, 0.32f) with { Material = dark });
            s.Add(SdfShape.Capsule(Matrix4x4.CreateTranslation(0.09f, 0.42f, 0f), 0.08f, 0.32f) with { Material = dark, Smoothness = 0.05f });
            s.Add(SdfShape.RoundCone(Matrix4x4.CreateTranslation(0f, 0.95f, 0f), 0.2f, 0.16f, 0.25f) with { Material = cloth, Smoothness = 0.08f });
            s.Add(SdfShape.Capsule(Matrix4x4.CreateRotationZ(0.25f) * Matrix4x4.CreateTranslation(-0.27f, 1.05f, 0f), 0.055f, 0.25f) with { Material = cloth, Smoothness = 0.05f });
            s.Add(SdfShape.Capsule(Matrix4x4.CreateRotationZ(-0.25f) * Matrix4x4.CreateTranslation(0.27f, 1.05f, 0f), 0.055f, 0.25f) with { Material = cloth, Smoothness = 0.05f });
            s.Add(SdfShape.Sphere(new Vector3(-0.33f, 0.78f, 0f), 0.06f) with { Material = skin, Smoothness = 0.04f });
            s.Add(SdfShape.Sphere(new Vector3(0.33f, 0.78f, 0f), 0.06f) with { Material = skin, Smoothness = 0.04f });
            s.Add(SdfShape.Capsule(Matrix4x4.CreateTranslation(0f, 1.38f, 0f), 0.05f, 0.05f) with { Material = skin, Smoothness = 0.04f });
            s.Add(SdfShape.Sphere(new Vector3(0f, 1.58f, 0f), 0.15f) with { Material = skin, Smoothness = 0.06f });
            s.Add(SdfShape.Sphere(new Vector3(-0.05f, 1.62f, 0.13f), 0.025f) with { Operation = SdfOperation.Subtraction, Smoothness = 0.01f });
            s.Add(SdfShape.Sphere(new Vector3(0.05f, 1.62f, 0.13f), 0.025f) with { Operation = SdfOperation.Subtraction, Smoothness = 0.01f });
            s.Add(SdfShape.RoundCone(Matrix4x4.CreateRotationX(MathF.PI / 2f) * Matrix4x4.CreateTranslation(0f, 1.56f, 0.14f), 0.025f, 0.012f, 0.03f) with { Material = skin, Smoothness = 0.02f });
            s.Add(SdfShape.Box(Matrix4x4.CreateTranslation(0f, 1.5f, 0.11f), new Vector3(0.04f, 0.008f, 0.03f), 0.005f) with { Operation = SdfOperation.Subtraction });
            s.Add(SdfShape.Sphere(new Vector3(-0.15f, 1.6f, 0f), 0.035f) with { Material = skin, Smoothness = 0.03f });
            s.Add(SdfShape.Sphere(new Vector3(0.15f, 1.6f, 0f), 0.035f) with { Material = skin, Smoothness = 0.03f });
            s.Add(SdfShape.Box(Matrix4x4.CreateTranslation(-0.09f, 0.04f, 0.04f), new Vector3(0.06f, 0.04f, 0.11f), 0.02f) with { Material = dark });
            s.Add(SdfShape.Box(Matrix4x4.CreateTranslation(0.09f, 0.04f, 0.04f), new Vector3(0.06f, 0.04f, 0.11f), 0.02f) with { Material = dark });
            s.Add(SdfShape.Torus(Matrix4x4.CreateTranslation(0f, 0.72f, 0f), 0.17f, 0.03f) with { Material = dark, Smoothness = 0.02f });
            if (hat)
            {
                s.Add(SdfShape.Cylinder(Matrix4x4.CreateTranslation(0f, 1.78f, 0f), 0.12f, 0.08f, 0.01f) with { Material = dark });
                s.Add(SdfShape.RevolvedRectangle(Matrix4x4.CreateTranslation(0f, 1.7f, 0f), 0.1f, 0.08f, 0.01f, 0.005f) with { Material = dark });
            }
            return group;
        }
        var tree = new SdfShapeGroup();
        var bark = new SdfMaterial(new Vector3(0.4f, 0.28f, 0.18f), 0.9f);
        var leaves = new SdfMaterial(new Vector3(0.25f, 0.55f, 0.2f), 0.8f);
        tree.Shapes.Add(SdfShape.Cylinder(Matrix4x4.CreateTranslation(0f, 1f, 0f), 0.12f, 1f, 0.03f) with { Material = bark });
        for (var b = 0; b < 12; b++)
        {
            var angle = b * 2.4f;
            var height = 2.1f + 0.08f * b;
            tree.Shapes.Add(SdfShape.Sphere(new Vector3(0.45f * MathF.Cos(angle), height, 0.45f * MathF.Sin(angle)), 0.45f - 0.015f * b) with { Material = leaves, Smoothness = 0.25f });
        }
        var post = new SdfShapeGroup();
        var iron = new SdfMaterial(new Vector3(0.2f, 0.2f, 0.22f), 0.4f, 1f);
        post.Shapes.Add(SdfShape.Cylinder(Matrix4x4.CreateTranslation(0f, 0.08f, 0f), 0.18f, 0.08f, 0.02f) with { Material = iron });
        post.Shapes.Add(SdfShape.Cylinder(Matrix4x4.CreateTranslation(0f, 1.5f, 0f), 0.05f, 1.5f) with { Material = iron, Smoothness = 0.05f });
        post.Shapes.Add(SdfShape.Torus(Matrix4x4.CreateTranslation(0f, 2.6f, 0f), 0.1f, 0.02f) with { Material = iron });
        post.Shapes.Add(SdfShape.Box(Matrix4x4.CreateTranslation(0f, 3.1f, 0f), new Vector3(0.14f, 0.18f, 0.14f), 0.02f) with { Material = new SdfMaterial(Vector3.One, 0.3f, 0f, new Vector3(4f, 3.4f, 2.4f)) });
        post.Shapes.Add(SdfShape.RoundCone(Matrix4x4.CreateTranslation(0f, 3.32f, 0f), 0.18f, 0.03f, 0.12f) with { Material = iron, Smoothness = 0.03f });
        return [Figure(new Vector3(0.8f, 0.25f, 0.2f), false), Figure(new Vector3(0.2f, 0.4f, 0.8f), true), Figure(new Vector3(0.9f, 0.8f, 0.3f), true), tree, post];
    }

    /// <summary>The field of count shapes seen from eye height at its edge, looking across it to
    /// the far side, with the far plane and the tracing distance past the field: rays pass near
    /// many shapes on their way, as through a town.</summary>
    private static SdfScene Street(float aspect, int count, bool clipped = false)
    {
        var scene = Field(aspect, count);
        var side = MathF.Sqrt(count - 1) * 1.3f;
        var eye = new Vector3(-0.1f * side, 1.7f, 0.45f * side);
        scene.Camera = new SdfCamera
        {
            View = Matrix4x4.CreateLookAt(eye, new Vector3(0.1f * side, 0.6f, -0.5f * side), Vector3.UnitY),
            Projection = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, aspect, 0.1f, 1.5f * side),
        };
        scene.Tracing = scene.Tracing with { MaxDistance = clipped ? MathF.Min(1.5f * side, Leaving(eye, 0.5f * side + 1f, 1.7f)) : 1.5f * side };
        return scene;
    }

    private static SdfCamera Orbit(float aspect, Vector3 target, float yaw, float pitch, float distance)
    {
        var eye = target + distance * new Vector3(MathF.Cos(pitch) * MathF.Sin(yaw), MathF.Sin(pitch), MathF.Cos(pitch) * MathF.Cos(yaw));
        return new SdfCamera
        {
            View = Matrix4x4.CreateLookAt(eye, target, Vector3.UnitY),
            Projection = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 4f, aspect, 0.1f, 100f),
        };
    }

    private static SdfLight Sun() => new()
    {
        Direction = new Vector3(0.45f, 0.85f, 0.3f),
        Color = new Vector3(1f, 0.95f, 0.88f),
        Intensity = 0.9f,
    };

    private static SdfLight Lamp(float t) => new()
    {
        Type = SdfLightType.Point,
        Position = new Vector3(3.5f * MathF.Cos(0.5f * t), 2.6f, 3.5f * MathF.Sin(0.5f * t)),
        Color = new Vector3(0.4f, 0.6f, 1f),
        Intensity = 6f,
        Range = 9f,
    };

    private static SdfScene NewScene(SdfCamera camera)
    {
        var scene = new SdfScene { Camera = camera };
        scene.Sky = scene.Sky with { AmbientIntensity = 0.35f };
        return scene;
    }

    /// <summary>The kinds #475 added: round cones as a tapered post and a limb blended into a
    /// sphere, and revolved rectangles as a ring, a disc and a washer.</summary>
    private static SdfScene Primitives475(float aspect)
    {
        var scene = NewScene(Orbit(aspect, new Vector3(0f, 0.6f, 0f), 0.5f, 0.35f, 6f));
        scene.Lights.Add(Sun());
        scene.Shapes.Add(SdfShape.Plane() with { Material = new SdfMaterial(new Vector3(0.6f, 0.58f, 0.55f), 0.9f) });
        scene.Shapes.Add(SdfShape.RoundCone(Matrix4x4.CreateTranslation(-1.6f, 0.85f, 0f), 0.35f, 0.12f, 0.6f) with
        {
            Material = new SdfMaterial(new Vector3(0.8f, 0.3f, 0.2f), 0.5f),
        });
        scene.Shapes.Add(SdfShape.Sphere(new Vector3(0f, 0.5f, 0f), 0.45f) with { Material = new SdfMaterial(new Vector3(0.2f, 0.5f, 0.8f), 0.4f) });
        scene.Shapes.Add(SdfShape.RoundCone(Matrix4x4.CreateRotationZ(-1.1f) * Matrix4x4.CreateTranslation(0.45f, 0.8f, 0f), 0.2f, 0.07f, 0.45f) with
        {
            Smoothness = 0.15f,
            Material = new SdfMaterial(new Vector3(0.2f, 0.5f, 0.8f), 0.4f),
        });
        scene.Shapes.Add(SdfShape.RevolvedRectangle(Matrix4x4.CreateRotationX(MathF.PI / 2f) * Matrix4x4.CreateTranslation(1.6f, 0.7f, -0.3f), 0.5f, 0.12f, 0.06f, 0.03f) with
        {
            Material = new SdfMaterial(new Vector3(0.9f, 0.75f, 0.3f), 0.3f, 1f),
        });
        scene.Shapes.Add(SdfShape.RevolvedRectangle(Matrix4x4.CreateTranslation(0.4f, 0.06f, 1.4f), 0f, 0.5f, 0.06f, 0.04f) with
        {
            Material = new SdfMaterial(new Vector3(0.3f, 0.7f, 0.4f), 0.6f),
        });
        scene.Shapes.Add(SdfShape.RevolvedRectangle(Matrix4x4.CreateTranslation(-1.2f, 0.08f, 1.3f), 0.35f, 0.2f, 0.08f, 0.02f) with
        {
            Material = new SdfMaterial(new Vector3(0.7f, 0.7f, 0.75f), 0.35f, 1f),
        });
        return scene;
    }

    /// <summary>For anti-aliasing (#474): a flat torus whose tube is about half a pixel across at
    /// 1920x1080, beside a box and a sphere whose edges show stair steps.</summary>
    private static SdfScene AaTorus(float aspect)
    {
        var scene = NewScene(Orbit(aspect, Vector3.Zero, 0.35f, 0.42f, 9f));
        scene.Lights.Add(Sun());
        scene.Shapes.Add(SdfShape.Plane() with { Material = new SdfMaterial(new Vector3(0.55f, 0.5f, 0.45f), 0.9f) });
        scene.Shapes.Add(SdfShape.Torus(Matrix4x4.CreateTranslation(0f, 0.6f, 0f), 2.5f, 0.0025f) with
        {
            Material = new SdfMaterial(new Vector3(0.95f, 0.85f, 0.3f), 0.4f, 1f),
        });
        scene.Shapes.Add(SdfShape.Box(Matrix4x4.CreateRotationY(0.4f) * Matrix4x4.CreateTranslation(-0.6f, 0.5f, 0.2f), new Vector3(0.5f), 0.02f) with
        {
            Material = new SdfMaterial(new Vector3(0.8f, 0.2f, 0.15f), 0.5f),
        });
        scene.Shapes.Add(SdfShape.Sphere(new Vector3(0.9f, 0.6f, -0.3f), 0.6f) with { Material = new SdfMaterial(new Vector3(0.2f, 0.45f, 0.85f), 0.3f) });
        return scene;
    }

    /// <summary>For anti-aliasing (#474): rows of thin capsules lying on the ground and running away
    /// from a low camera, so they shrink below a pixel and alias into moire in the distance.</summary>
    private static SdfScene AaCapsules(float aspect)
    {
        var scene = NewScene(Orbit(aspect, new Vector3(0f, 0f, -12f), 0.2f, 0.16f, 12f));
        scene.Lights.Add(Sun());
        scene.Shapes.Add(SdfShape.Plane() with { Material = new SdfMaterial(new Vector3(0.3f, 0.35f, 0.3f), 0.9f) });
        var material = new SdfMaterial(new Vector3(0.9f, 0.9f, 0.85f), 0.5f);
        for (var row = 0; row < 24; row++)
        for (var column = 0; column < 9; column++)
        {
            var transform = Matrix4x4.CreateRotationZ(MathF.PI / 2f) * Matrix4x4.CreateTranslation((column - 4) * 1.6f, 0.012f, -row * 1.5f);
            scene.Shapes.Add(SdfShape.Capsule(transform, 0.01f, 0.6f) with { Material = material });
        }
        return scene;
    }

    private static SdfScene With(SdfScene scene, Action<SdfScene> change)
    {
        change(scene);
        return scene;
    }

    /// <summary>The sample garden: its first version's 12 shapes and two lights, or today's 16
    /// shapes and three lights, with the optional lighting asked for.</summary>
    private static SdfScene Garden(float aspect, bool extras, bool reflections = false, bool gi = false, bool post = false)
    {
        const float t = GardenTime;
        var scene = NewScene(Orbit(aspect, s_target, 0.55f, 0.4f, 8.5f));
        scene.Lights.Add(Sun());
        scene.Lights.Add(Lamp(t));
        if (extras)
        {
            scene.Lights.Add(new SdfLight
            {
                Type = SdfLightType.Spot,
                Position = s_die + new Vector3(0f, 3.6f, 0f),
                Direction = Vector3.UnitY,
                Color = new Vector3(1f, 0.8f, 0.55f),
                Intensity = 14f,
                Range = 8f,
                InnerConeAngle = 0.3f,
                OuterConeAngle = 0.5f,
            });
        }
        if (gi) scene.Gi = new SdfGi { Enabled = true, BoundsMin = new Vector3(-7f, -0.5f, -6f), BoundsMax = new Vector3(7f, 4.5f, 6f) };
        if (reflections) scene.Reflections = new SdfReflections { Enabled = true };
        if (post)
        {
            scene.Fog = new SdfFog { Enabled = true, Density = 0.012f, HeightFalloff = 0.25f, StartDistance = 4f };
            scene.Bloom = new SdfBloom { Enabled = true };
            scene.Fxaa = new SdfFxaa { Enabled = true };
        }

        var shapes = scene.Shapes;
        shapes.Add(SdfShape.Box(Matrix4x4.CreateRotationY(0.25f * t) * Matrix4x4.CreateTranslation(s_die), new Vector3(0.9f)) with { Material = s_ivory });
        shapes.Add(SdfShape.Sphere(s_die, 1.2f) with { Operation = SdfOperation.Intersection, Smoothness = 0.05f, Material = s_ivory });
        var cutter = s_die + new Vector3(0.95f * MathF.Cos(0.7f * t), 0.35f * MathF.Sin(1.1f * t), 0.95f * MathF.Sin(0.7f * t));
        shapes.Add(SdfShape.Sphere(cutter, 0.5f) with { Operation = SdfOperation.Subtraction, Smoothness = 0.08f });
        shapes.Add(SdfShape.Plane() with { Material = s_ground });
        for (var i = 0; i < s_blobColors.Length; i++)
        {
            var phase = i * (MathF.Tau / s_blobColors.Length);
            var center = new Vector3(
                1.15f * MathF.Cos(0.6f * t + phase),
                1.55f + 0.6f * MathF.Sin(0.9f * t + 1.7f * phase),
                1.15f * MathF.Sin(0.78f * t + phase));
            shapes.Add(SdfShape.Sphere(center, 0.48f + 0.12f * MathF.Sin(1.3f * t + phase)) with
            {
                Smoothness = 0.6f,
                Material = new SdfMaterial(s_blobColors[i], 0.3f),
            });
        }
        shapes.Add(SdfShape.Torus(
            Matrix4x4.CreateRotationX(0.8f * t) * Matrix4x4.CreateRotationY(0.3f * t) * Matrix4x4.CreateTranslation(3.1f, 1.4f, 0.2f),
            0.85f, 0.22f) with { Material = s_gold });
        shapes.Add(SdfShape.Capsule(Matrix4x4.CreateRotationZ(0.5f) * Matrix4x4.CreateTranslation(1.6f, 0.7f, 2.6f), 0.3f, 0.55f) with
        {
            Smoothness = 0.25f,
            Material = s_moss,
        });
        shapes.Add(SdfShape.Cylinder(Matrix4x4.CreateTranslation(-1.6f, 0.6f, 3f), 0.45f, 0.6f, 0.08f) with { Material = s_slate });
        if (!extras) return scene;

        shapes.Add(SdfShape.Box(Matrix4x4.CreateTranslation(-0.6f, 1.3f, -4.2f), new Vector3(2.6f, 1.3f, 0.15f), 0.02f) with { Material = s_brick });
        shapes.Add(SdfShape.Box(Matrix4x4.CreateTranslation(4.3f, 2.3f, -3f), new Vector3(1.5f, 0.08f, 1.5f), 0.02f) with { Material = s_plaster });
        shapes.Add(SdfShape.Cylinder(Matrix4x4.CreateTranslation(4.3f, 1.15f, -3f), 0.12f, 1.15f, 0.02f) with { Material = s_plaster });
        shapes.Add(SdfShape.Sphere(new Vector3(-0.2f, 0.55f, 3.4f), 0.55f) with { Material = s_chrome });
        return scene;
    }

    /// <summary>A ground plane and 15 hard-edged shapes in a grid, under the garden's two lights.</summary>
    private static SdfScene Ground16(float aspect)
    {
        var scene = NewScene(Orbit(aspect, new Vector3(0f, 0.4f, 0f), 0.55f, 0.5f, 9f));
        scene.Lights.Add(Sun());
        scene.Lights.Add(Lamp(GardenTime));
        scene.Shapes.Add(SdfShape.Plane() with { Material = s_ground });
        for (var i = 0; i < 15; i++)
        {
            var position = new Vector3((i % 5 - 2) * 1.5f, 0f, (i / 5 - 1) * 1.6f);
            scene.Shapes.Add(Primitive(i, position, 0.45f, 0.4f * i));
        }
        return scene;
    }

    /// <summary>A ground plane and count - 1 shapes of every kind scattered over a square that
    /// grows with the count, a quarter of them blended into their neighbors.</summary>
    private static SdfScene Field(float aspect, int count)
    {
        var random = new Random(394);
        var side = MathF.Sqrt(count - 1) * 1.3f;
        var scene = NewScene(Orbit(aspect, new Vector3(0f, 0.3f, 0f), 0.55f, 0.6f, side * 0.9f + 3f));
        scene.Lights.Add(Sun());
        scene.Lights.Add(Lamp(GardenTime));
        scene.Shapes.Add(SdfShape.Plane() with { Material = s_ground });
        for (var i = 1; i < count; i++)
        {
            var size = 0.25f + 0.25f * (float)random.NextDouble();
            var position = new Vector3(((float)random.NextDouble() - 0.5f) * side, 0f, ((float)random.NextDouble() - 0.5f) * side);
            var shape = Primitive(i, position, size, (float)random.NextDouble() * MathF.Tau);
            scene.Shapes.Add(i % 4 == 0 ? shape with { Smoothness = 0.2f } : shape);
        }
        return scene;
    }

    /// <summary>The scene with its lamp replaced by count point lamps over its ground, each reaching
    /// 4 m, the first few of them casting shadows: a night scene with lamps along the paths. The
    /// lamps spread over the field, or past 32 of them wider as they grow in number, so that about
    /// as many reach a point whatever their count. (Up to 32 they keep the layout lamps32 was first
    /// measured with.)</summary>
    private static SdfScene Lamps(SdfScene scene, int count, int shadowed)
    {
        var random = new Random(3941);
        var side = MathF.Max(2f * MathF.Max(MathF.Abs(scene.Shapes.Max(shape => shape.Transform.Translation.X)), 4f),
            count > 32 ? 2f * MathF.Sqrt(count) : 0f);
        scene.Lights.RemoveAll(light => light.Type == SdfLightType.Point);
        for (var i = 0; i < count; i++)
        {
            scene.Lights.Add(new SdfLight
            {
                Type = SdfLightType.Point,
                Position = new Vector3(((float)random.NextDouble() - 0.5f) * side, 1.2f, ((float)random.NextDouble() - 0.5f) * side),
                Color = s_blobColors[i % s_blobColors.Length],
                Intensity = 3f,
                Range = 4f,
                CastsShadows = i < shadowed,
            });
        }
        return scene;
    }

    /// <summary>A ground plane and 63 long, thin capsules and boxes lying across each other: bounding
    /// spheres many times wider than the shapes.</summary>
    private static SdfScene Thin64(float aspect)
    {
        var random = new Random(469);
        const float side = 12f;
        var scene = NewScene(Orbit(aspect, new Vector3(0f, 0.3f, 0f), 0.55f, 0.6f, side * 0.9f + 3f));
        scene.Lights.Add(Sun());
        scene.Lights.Add(Lamp(GardenTime));
        scene.Shapes.Add(SdfShape.Plane() with { Material = s_ground });
        for (var i = 1; i < 64; i++)
        {
            var position = new Vector3(((float)random.NextDouble() - 0.5f) * side, 0.1f + 0.6f * (float)random.NextDouble(), ((float)random.NextDouble() - 0.5f) * side);
            var lie = Matrix4x4.CreateRotationZ(MathF.PI / 2f) * Matrix4x4.CreateRotationY((float)random.NextDouble() * MathF.Tau) * Matrix4x4.CreateTranslation(position);
            var material = new SdfMaterial(s_blobColors[i % s_blobColors.Length] * 0.9f, 0.4f);
            scene.Shapes.Add(i % 2 == 0
                ? SdfShape.Capsule(lie, 0.06f, 1.8f) with { Material = material }
                : SdfShape.Box(lie, new Vector3(0.07f, 1.8f, 0.07f), 0.02f) with { Material = material });
        }
        return scene;
    }

    /// <summary>The 64-shape field with every shape hard but the last, a widely blended sphere in a
    /// corner: a margin taken over the rest of the list widens every shape's selection.</summary>
    private static SdfScene LateBlend64(float aspect)
    {
        var scene = Field(aspect, 64);
        var shapes = scene.Shapes;
        for (var i = 0; i < shapes.Count; i++) shapes[i] = shapes[i] with { Smoothness = 0f };
        var side = MathF.Sqrt(63) * 1.3f;
        shapes[^1] = SdfShape.Sphere(new Vector3(side * 0.5f, 0.6f, -side * 0.5f), 0.6f) with
        {
            Smoothness = 0.8f,
            Material = new SdfMaterial(s_blobColors[2], 0.3f),
        };
        return scene;
    }

    /// <summary>One of the five bounded kinds, resting on the ground at a position, in a color of its own.</summary>
    private static SdfShape Primitive(int index, Vector3 position, float size, float yaw)
    {
        var material = new SdfMaterial(s_blobColors[index % s_blobColors.Length] * 0.9f, 0.3f + 0.1f * (index % 5));
        var turn = Matrix4x4.CreateRotationY(yaw);
        return (index % 5) switch
        {
            0 => SdfShape.Sphere(position + new Vector3(0f, size, 0f), size),
            1 => SdfShape.Box(turn * Matrix4x4.CreateTranslation(position + new Vector3(0f, size, 0f)), new Vector3(size, size, size * 0.7f), 0.05f),
            2 => SdfShape.Capsule(Matrix4x4.CreateRotationZ(0.4f) * turn * Matrix4x4.CreateTranslation(position + new Vector3(0f, size * 1.6f, 0f)), size * 0.5f, size),
            3 => SdfShape.Cylinder(turn * Matrix4x4.CreateTranslation(position + new Vector3(0f, size * 1.2f, 0f)), size * 0.8f, size * 1.2f, 0.04f),
            _ => SdfShape.Torus(Matrix4x4.CreateRotationX(1.2f) * turn * Matrix4x4.CreateTranslation(position + new Vector3(0f, size * 1.3f, 0f)), size, size * 0.3f),
        } with { Material = material };
    }

    /// <summary>A box and a thin capsule casting onto the ground under one sun, at a penumbra sharpness.</summary>
    private static SdfScene Shadows(float aspect, float sharpness)
    {
        var scene = NewScene(Orbit(aspect, new Vector3(0f, 0.3f, 0f), 0.3f, 0.75f, 6f));
        scene.Tracing = scene.Tracing with { ShadowSharpness = sharpness };
        scene.Lights.Add(new SdfLight { Direction = new Vector3(-0.6f, 0.55f, -0.35f), Intensity = 1.2f });
        scene.Shapes.Add(SdfShape.Plane() with { Material = s_ground });
        scene.Shapes.Add(SdfShape.Box(Matrix4x4.CreateRotationY(0.5f) * Matrix4x4.CreateTranslation(-0.9f, 0.5f, 0.6f), new Vector3(0.5f)) with { Material = s_ivory });
        scene.Shapes.Add(SdfShape.Capsule(Matrix4x4.CreateRotationX(0.15f) * Matrix4x4.CreateTranslation(0.9f, 0.75f, 0.2f), 0.05f, 0.65f) with { Material = s_slate });
        return scene;
    }

    /// <summary>A thin post under a sun a few degrees above the horizon, whose shadow runs far across the ground.</summary>
    private static SdfScene LowSun(float aspect)
    {
        var scene = NewScene(Orbit(aspect, new Vector3(0f, 0f, -3f), 0.2f, 0.9f, 9f));
        scene.Lights.Add(new SdfLight { Direction = new Vector3(0f, 0.12f, 1f), Intensity = 1.5f });
        scene.Shapes.Add(SdfShape.Plane() with { Material = s_ground });
        scene.Shapes.Add(SdfShape.Cylinder(Matrix4x4.CreateTranslation(0f, 0.8f, 0.5f), 0.08f, 0.8f) with { Material = s_slate });
        scene.Shapes.Add(SdfShape.Sphere(new Vector3(-1.2f, 0.4f, 0f), 0.4f) with { Material = s_ivory });
        return scene;
    }
}
