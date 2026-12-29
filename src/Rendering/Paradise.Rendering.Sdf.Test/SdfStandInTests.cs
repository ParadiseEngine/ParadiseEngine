using Paradise.Features;

namespace Paradise.Rendering.Sdf.Test;

/// <summary>Stand-ins for groups whose instances look small (SdfShapeGroup.StandIn): which group
/// each instance is drawn as, what the field refuses, how the grid sizes its cells around them,
/// and that the renderer draws what it chose.</summary>
public class SdfStandInTests
{
    private const uint Height = 100;

    /// <summary>A ball of radius 0.5 about its group's origin, which a box stands in for below 16
    /// pixels, and a sphere for the box below 4.</summary>
    private static SdfScene Scene(SdfCamera camera)
    {
        var scene = new SdfScene { Camera = camera };
        var ball = new SdfShapeGroup { StandIn = new SdfStandIn(1, 16f) };
        ball.Shapes.Add(SdfShape.Sphere(Vector3.Zero, 0.5f));
        var box = new SdfShapeGroup { StandIn = new SdfStandIn(2, 4f) };
        box.Shapes.Add(SdfShape.Box(Matrix4x4.Identity, new Vector3(0.4f)));
        var dot = new SdfShapeGroup();
        dot.Shapes.Add(SdfShape.Sphere(Vector3.Zero, 0.45f));
        scene.Groups.AddRange([ball, box, dot]);
        return scene;
    }

    /// <summary>The eye at the origin looking down -z through a 60° field: a radius r at distance d
    /// spans r * 1.732 * 100 / d pixels, so the ball spans 86.6 / d.</summary>
    private static SdfCamera Camera(Vector3 eye) => new()
    {
        View = Matrix4x4.CreateLookAt(eye, eye - Vector3.UnitZ, Vector3.UnitY),
        Projection = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 500f),
    };

    /// <summary>The groups the instances are drawn as, in order.</summary>
    private static string Drawn(SdfStandIns standIns, SdfScene scene, Vector3 eye) =>
        string.Join(",", standIns.Choose(scene, eye, scene.Camera.Projection, Height).ToArray().Select(instance => instance.Group));

    private static SdfInstance At(float distance, float scale = 1f) =>
        new(0, Matrix4x4.CreateScale(scale) * Matrix4x4.CreateTranslation(0f, 0f, -distance));

    [Test]
    public async Task an_instance_draws_the_stand_in_whose_threshold_its_sphere_falls_below()
    {
        var scene = Scene(Camera(Vector3.Zero));
        // 43, 17.3, 15.7, 8.7 and 2.9 pixels, and the last at 10 m scaled to 34.6.
        scene.Instances.AddRange([At(2f), At(5f), At(5.5f), At(10f), At(30f), At(10f, 4f)]);
        var standIns = new SdfStandIns();
        await Assert.That(Drawn(standIns, scene, Vector3.Zero)).IsEqualTo("0,0,1,1,2,0");
        await Assert.That(standIns.Count).IsEqualTo(3);

        // An instance that names a stand-in itself is measured by it: the box spans 3 pixels at 40 m.
        scene.Instances.Add(new SdfInstance(1, Matrix4x4.CreateTranslation(0f, 0f, -40f)));
        await Assert.That(Drawn(standIns, scene, Vector3.Zero)).IsEqualTo("0,0,1,1,2,0,2");
    }

    [Test]
    public async Task without_stand_ins_the_scene_s_own_instances_are_drawn()
    {
        var scene = Scene(Camera(Vector3.Zero));
        foreach (var group in scene.Groups) group.StandIn = null;
        scene.Instances.AddRange([At(2f), At(30f)]);
        var standIns = new SdfStandIns();
        var drawn = standIns.Choose(scene, Vector3.Zero, scene.Camera.Projection, Height);
        await Assert.That(drawn == System.Runtime.InteropServices.CollectionsMarshal.AsSpan(scene.Instances)).IsTrue();
        await Assert.That(standIns.Count).IsEqualTo(0);
    }

    [Test]
    public async Task the_choice_holds_until_the_eye_moves_a_tenth_of_the_nearest_change()
    {
        var scene = Scene(Camera(Vector3.Zero));
        // 16.3 pixels: drawn as itself; the ball changes at 5.41 m, the box at 21.6 m.
        scene.Instances.AddRange([At(5.3f), At(40f)]);
        var standIns = new SdfStandIns();
        await Assert.That(Drawn(standIns, scene, Vector3.Zero)).IsEqualTo("0,2");

        // 0.4 m back puts it at 15.2 pixels, but within a tenth of 5.41 m the choice stands.
        var back = new Vector3(0f, 0f, 0.4f);
        await Assert.That(Drawn(standIns, scene, back)).IsEqualTo("0,2");
        // A scene that changes is chosen for again at once.
        scene.Instances.Add(At(30f));
        await Assert.That(Drawn(standIns, scene, back)).IsEqualTo("1,2,2");
        scene.Instances.RemoveAt(2);
        await Assert.That(Drawn(standIns, scene, Vector3.Zero)).IsEqualTo("0,2");
        await Assert.That(Drawn(standIns, scene, new Vector3(0f, 0f, 0.6f))).IsEqualTo("1,2");
        // So is one whose threshold changes.
        scene.Groups[0].StandIn = new SdfStandIn(1, 12f);
        await Assert.That(Drawn(standIns, scene, new Vector3(0f, 0f, 0.6f))).IsEqualTo("0,2");
    }

    [Test]
    public async Task through_an_orthographic_projection_distance_changes_nothing()
    {
        // 10 m across 100 pixels: the ball spans 10 pixels wherever it stands.
        var scene = Scene(new SdfCamera { View = Matrix4x4.Identity, Projection = Matrix4x4.CreateOrthographic(10f, 10f, 0.1f, 500f) });
        scene.Instances.AddRange([At(1f), At(100f), At(1f, 2f)]);
        await Assert.That(Drawn(new SdfStandIns(), scene, Vector3.Zero)).IsEqualTo("1,1,0");
    }

    [Test]
    public async Task stand_ins_that_name_no_other_group_or_lead_back_are_refused()
    {
        // Itself, no group, a loop back through the box and the dot, and sizes that are no size.
        (int Group, SdfStandIn StandIn)[] refused =
        [
            (0, new SdfStandIn(0)), (0, new SdfStandIn(3)), (0, new SdfStandIn(-1)), (2, new SdfStandIn(0)),
            (0, new SdfStandIn(1, float.NaN)), (0, new SdfStandIn(1, -1f)), (0, new SdfStandIn(1, float.PositiveInfinity)),
        ];
        foreach (var (group, standIn) in refused)
        {
            var scene = Scene(Camera(Vector3.Zero));
            scene.Instances.Add(At(2f));
            scene.Groups[group].StandIn = standIn;
            await Assert.That(() => new SdfField().Set(scene)).Throws<ArgumentException>();
            await Assert.That(() => new SdfStandIns().Choose(scene, Vector3.Zero, scene.Camera.Projection, Height)).Throws<ArgumentException>();
        }

        // A size that stops being one after the groups were packed, which the field never sees again.
        var packed = Scene(Camera(Vector3.Zero));
        packed.Instances.Add(At(2f));
        var standIns = new SdfStandIns();
        await Assert.That(Drawn(standIns, packed, Vector3.Zero)).IsEqualTo("0");
        foreach (var size in new[] { float.PositiveInfinity, float.NaN, -1f })
        {
            packed.Groups[0].StandIn = new SdfStandIn(1, size);
            await Assert.That(() => standIns.Choose(packed, Vector3.Zero, packed.Camera.Projection, Height)).Throws<ArgumentException>();
        }
    }

    [Test]
    public async Task stand_ins_size_no_cells()
    {
        // Small balls and the large spheres standing in for them, half and half over a square.
        var scene = new SdfScene();
        var small = new SdfShapeGroup { StandIn = new SdfStandIn(1) };
        small.Shapes.Add(SdfShape.Sphere(new Vector3(0f, 0.1f, 0f), 0.1f));
        var large = new SdfShapeGroup();
        large.Shapes.Add(SdfShape.Sphere(new Vector3(0f, 1f, 0f), 1f));
        scene.Groups.AddRange([small, large]);
        var random = new Random(7);
        for (var i = 0; i < 200; i++)
            scene.Instances.Add(new SdfInstance(i % 2, Matrix4x4.CreateTranslation(15f * random.NextSingle(), 0f, 15f * random.NextSingle())));
        var field = new SdfField();
        field.Set(scene);
        var grid = new SdfGrid();
        grid.PlanGpu(field.Packed, field.Count, field.PlacedInstances, field.PackedInstances, field.InstanceCount, field.PackedGroupShapes,
            standInGroups: field.StandInGroups);
        // Half the mean grown diameter of the small balls alone, as they are placed.
        float Placed(int group) => SdfGrid.InstanceShapeRadius(in field.PackedGroupShapes[group], in field.PackedInstances[group], 1f, false);
        await Assert.That(grid.Cell).IsEqualTo(Placed(0)).Within(1e-6f);

        // The CPU's build sizes them the same, to the bit.
        var (spheres, entries) = SdfGridTests.Place(field);
        var built = new SdfGrid();
        built.Build(field.Packed, field.Count, spheres, entries, field.PlacedInstances, field.StandInGroups);
        await Assert.That(built.Data[..SdfGrid.HeaderUints].SequenceEqual(grid.Data[..SdfGrid.HeaderUints])).IsTrue();

        // Where every instance stands in, the stand-ins size them.
        for (var i = 0; i < scene.Instances.Count; i++) scene.Instances[i] = scene.Instances[i] with { Group = 1 };
        field.Set(scene);
        grid.PlanGpu(field.Packed, field.Count, field.PlacedInstances, field.PackedInstances, field.InstanceCount, field.PackedGroupShapes,
            standInGroups: field.StandInGroups);
        await Assert.That(grid.Cell).IsEqualTo(Placed(1)).Within(1e-5f);
    }

    [Test]
    public async Task a_plan_after_instances_change_to_and_from_stand_ins_is_the_plan_of_the_whole_scene_on_its_grid()
    {
        var scene = SdfGridTests.Mixed(out _);
        var standIn = new SdfShapeGroup();
        standIn.Shapes.Add(SdfShape.Sphere(new Vector3(0f, 0.5f, 0f), 0.45f) with { Smoothness = 0.1f });
        scene.Groups.Add(standIn);
        scene.Groups[0].StandIn = new SdfStandIn(3);
        static SdfGrid.GpuPlan Plan(SdfField f, SdfGrid g, bool changed) => g.PlanGpu(f.Packed, f.Count, f.PlacedInstances, f.PackedInstances, f.InstanceCount,
            f.PackedGroupShapes, changed, f.ChangedShapes, f.ChangedInstances, f.StandInGroups);
        var field = new SdfField();
        var grid = new SdfGrid();
        field.Set(scene);
        Plan(field, grid, false);
        var random = new Random(11);
        for (var round = 0; round < 12; round++)
        {
            // A few of the blobs drawn as their stand-in, or as themselves again, as a moving eye would.
            for (var m = 0; m < 5; m++)
            {
                var k = 3 * random.Next(scene.Instances.Count / 3);
                scene.Instances[k] = scene.Instances[k] with { Group = scene.Instances[k].Group == 0 ? 3 : 0 };
            }
            field.Set(scene);
            await Assert.That(field.Incremental).IsTrue();
            var plan = Plan(field, grid, field.Incremental);
            await Assert.That(grid.Followed).IsTrue();

            // The plan keeps its cells while the sizes ask for about the same, and is the whole
            // scene's on them.
            var freshField = new SdfField();
            freshField.Set(scene);
            var exact = new SdfGrid();
            Plan(freshField, exact, false);
            await Assert.That(grid.Cell / exact.Cell).IsEqualTo(1f).Within(0.02f);
            var fresh = new SdfGrid();
            fresh.PlanOnGridOf(grid);
            await Assert.That(plan).IsEqualTo(Plan(freshField, fresh, false));
            await Assert.That(grid.Data[..SdfGrid.HeaderUints].SequenceEqual(fresh.Data[..SdfGrid.HeaderUints])).IsTrue();
        }
    }

    [Test]
    public async Task past_the_most_cells_the_cells_are_about_the_narrowest_that_fit_wherever_they_start()
    {
        var (min, max) = (new Vector3(-300f, 0f, -300f), new Vector3(300f, 4f, 300f));
        var fitted = SdfGrid.Fit(min, max, 0.05f);
        static long Cells(Vector3 min, Vector3 max, float cell)
        {
            var size = max - min + new Vector3(cell);
            return (long)MathF.Ceiling(size.X / cell) * (long)MathF.Ceiling(size.Y / cell) * (long)MathF.Ceiling(size.Z / cell);
        }
        await Assert.That((long)fitted.Dims.X * fitted.Dims.Y * fitted.Dims.Z).IsLessThanOrEqualTo(SdfGrid.MaxCells);
        await Assert.That(Cells(min, max, fitted.Cell / 1.02f)).IsGreaterThan(SdfGrid.MaxCells);
        foreach (var start in new[] { 0.2f, 0.5f, 0.6f })
            await Assert.That(SdfGrid.Fit(min, max, start)).IsEqualTo(fitted);
        // A start wide enough is kept.
        await Assert.That(SdfGrid.Fit(min, max, 2f).Cell).IsEqualTo(2f);
    }

    [Test]
    public async Task the_renderer_draws_each_instance_as_the_group_it_chose()
    {
        const uint size = 96;
        using var backend = TestFrame.Backend(size);
        if (backend is null) return;
        // A row of red balls receding from the eye, the far ones standing in as green boxes, on a ground.
        SdfScene Row(bool resolved)
        {
            var scene = new SdfScene { Camera = TestFrame.Perspective(new Vector3(0f, 1.2f, 3f), new Vector3(0f, 0.3f, -10f), far: 60f) };
            scene.Shapes.Add(SdfShape.Plane() with { Material = new SdfMaterial(new Vector3(0.6f), 1f) });
            scene.Lights.Add(new SdfLight { Direction = new Vector3(0.5f, 0.9f, 0.35f), Intensity = 2f });
            var ball = new SdfShapeGroup { StandIn = new SdfStandIn(1, 16f) };
            ball.Shapes.Add(SdfShape.Sphere(new Vector3(0f, 0.5f, 0f), 0.5f) with { Material = new SdfMaterial(new Vector3(0.9f, 0.2f, 0.2f), 0.5f) });
            var box = new SdfShapeGroup();
            box.Shapes.Add(SdfShape.Box(Matrix4x4.CreateTranslation(0f, 0.4f, 0f), new Vector3(0.4f), 0.05f) with { Material = new SdfMaterial(new Vector3(0.2f, 0.8f, 0.3f), 0.5f) });
            scene.Groups.AddRange([ball, box]);
            // 96 pixels through a 60° field: the ball spans 83.1 / d pixels, 16 at 5.2 m. The nearest
            // stands 2.4 m from the eye, the next 5.7 m.
            for (var i = 0; i < 8; i++)
            {
                var at = new Vector3(1.2f * (i % 2 * 2 - 1), 0f, 1f - 3.5f * i);
                var far = Vector3.Distance(new Vector3(0f, 1.2f, 3f), at + new Vector3(0f, 0.5f, 0f)) > 5.2f;
                scene.Instances.Add(new SdfInstance(resolved && far ? 1 : 0, Matrix4x4.CreateTranslation(at)));
            }
            return scene;
        }
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), size, size);
        var chosen = TestFrame.Render(backend, renderer, Row(resolved: false));
        var feature = renderer.Pipeline.Find<SdfSceneFeature>()!;
        await Assert.That(feature.InstanceCount).IsEqualTo(8);
        await Assert.That(feature.StandInCount).IsEqualTo(7);

        // The same frame as one whose instances name the groups it chose, to the byte.
        using var placing = TestFrame.Renderer(backend, new FeatureSwitches(), size, size);
        var placed = TestFrame.Render(backend, placing, Row(resolved: true));
        await Assert.That(placing.Pipeline.Find<SdfSceneFeature>()!.StandInCount).IsEqualTo(0);
        await Assert.That(chosen.AsSpan().SequenceEqual(placed)).IsTrue();

        // And not that of the balls alone.
        var balls = Row(resolved: false);
        balls.Groups[0].StandIn = null;
        await Assert.That(TestFrame.Render(backend, renderer, balls).AsSpan().SequenceEqual(chosen)).IsFalse();
        await Assert.That(feature.StandInCount).IsEqualTo(0);
    }
}
