namespace Paradise.Rendering.Sdf.Test;

/// <summary><see cref="SdfScene.Instances"/> on the CPU field: the semantics the instanced shader
/// programs share with it.</summary>
public class SdfInstanceFieldTests
{
    private static SdfShapeGroup Blob()
    {
        var group = new SdfShapeGroup();
        group.Shapes.Add(SdfShape.Sphere(new Vector3(0f, 0.5f, 0f), 0.4f) with { Material = new SdfMaterial(new Vector3(1f, 0f, 0f), 0.3f) });
        group.Shapes.Add(SdfShape.Box(Matrix4x4.CreateRotationY(0.5f) * Matrix4x4.CreateTranslation(0.4f, 0.3f, 0f), new Vector3(0.25f), 0.05f) with
        {
            Smoothness = 0.25f,
            Material = new SdfMaterial(new Vector3(0f, 1f, 0f), 0.7f, 1f),
        });
        group.Shapes.Add(SdfShape.Sphere(new Vector3(0.1f, 0.75f, 0.3f), 0.2f) with { Operation = SdfOperation.Subtraction, Smoothness = 0.08f });
        group.Shapes.Add(SdfShape.Torus(Matrix4x4.CreateTranslation(0f, 0.1f, 0f), 0.45f, 0.08f) with
        {
            Smoothness = 0.15f,
            Material = new SdfMaterial(new Vector3(0f, 0f, 1f), 0.5f, 0f, new Vector3(0.5f)),
        });
        return group;
    }

    private static SdfField Field(SdfScene scene)
    {
        var field = new SdfField();
        field.Set(scene);
        return field;
    }

    private static Vector3 Next(Random random, Vector3 center, float extent) => center + new Vector3(
        (random.NextSingle() - 0.5f) * extent, (random.NextSingle() - 0.5f) * extent, (random.NextSingle() - 0.5f) * extent);

    [Test]
    public async Task an_instance_folds_as_its_group_copied_into_place_with_its_blends_scaled()
    {
        var blob = Blob();
        const float Scale = 1.7f;
        var place = Matrix4x4.CreateScale(Scale) * Matrix4x4.CreateFromYawPitchRoll(0.8f, 0.3f, -0.2f) * Matrix4x4.CreateTranslation(3f, 1f, -2f);
        var instanced = new SdfScene();
        instanced.Groups.Add(blob);
        instanced.Instances.Add(new SdfInstance(0, place));
        var copied = new SdfScene();
        foreach (var shape in blob.Shapes) copied.Shapes.Add(shape with { Transform = shape.Transform * place, Smoothness = shape.Smoothness * Scale });
        var placedField = Field(instanced);
        var copiedField = Field(copied);

        await Assert.That(placedField.Count).IsEqualTo(0);
        await Assert.That(placedField.InstanceCount).IsEqualTo(1);
        var random = new Random(394);
        var worstDistance = 0f;
        var worstMaterial = 0f;
        var worstGradient = 0f;
        for (var sample = 0; sample < 4000; sample++)
        {
            var point = Next(random, new Vector3(3f, 1.8f, -2f), 4f);
            var placedDistance = placedField.Sample(point, out var placedMaterial);
            var copiedDistance = copiedField.Sample(point, out var copiedMaterial);
            worstDistance = MathF.Max(worstDistance, MathF.Abs(placedDistance - copiedDistance));
            worstMaterial = MathF.Max(worstMaterial, (placedMaterial.Albedo - copiedMaterial.Albedo).Length()
                + MathF.Abs(placedMaterial.Metallic - copiedMaterial.Metallic) + (placedMaterial.Emissive - copiedMaterial.Emissive).Length());
            worstGradient = MathF.Max(worstGradient, (placedField.Gradient(point) - copiedField.Gradient(point)).Length());
        }
        await Assert.That(worstDistance).IsLessThan(1e-4f);
        await Assert.That(worstMaterial).IsLessThan(1e-3f);
        await Assert.That(worstGradient).IsLessThan(1e-3f);
    }

    [Test]
    public async Task instances_union_hard_after_the_scene_which_neither_blends_with_nor_carves_them()
    {
        var sphere = new SdfShapeGroup();
        sphere.Shapes.Add(SdfShape.Sphere(Vector3.Zero, 1f));
        var scene = new SdfScene();
        scene.Shapes.Add(SdfShape.Sphere(new Vector3(-2.2f, 0f, 0f), 1f) with { Smoothness = 0.5f });
        scene.Shapes.Add(SdfShape.Sphere(new Vector3(0f, 0f, 0f), 0.5f) with { Operation = SdfOperation.Subtraction });
        scene.Groups.Add(sphere);
        scene.Instances.Add(new SdfInstance(0, Matrix4x4.Identity));
        var field = Field(scene);

        // Uncarved by the subtraction that comes before it.
        await Assert.That(field.Distance(Vector3.Zero)).IsEqualTo(-1f).Within(1e-6f);
        // Midway between the scene's sphere and the instance, 0.1 from each: no blend lowers it.
        await Assert.That(field.Distance(new Vector3(-1.1f, 0f, 0f))).IsEqualTo(0.1f).Within(1e-6f);
        // A second instance overlapping the first meets it at a crease.
        scene.Instances.Add(new SdfInstance(0, Matrix4x4.CreateTranslation(1.8f, 0f, 0f)));
        field.Set(scene);
        await Assert.That(field.Distance(new Vector3(0.9f, 0f, 0f))).IsEqualTo(-0.1f).Within(1e-6f);
    }

    [Test]
    public async Task an_instance_scale_scales_its_group_blends()
    {
        var pair = new SdfShapeGroup();
        pair.Shapes.Add(SdfShape.Sphere(new Vector3(-0.6f, 0f, 0f), 0.5f));
        pair.Shapes.Add(SdfShape.Sphere(new Vector3(0.6f, 0f, 0f), 0.5f) with { Smoothness = 0.4f });
        var scene = new SdfScene();
        scene.Groups.Add(pair);
        scene.Instances.Add(new SdfInstance(0, Matrix4x4.Identity));
        var unit = Field(scene).Distance(Vector3.Zero);
        scene.Instances[0] = new SdfInstance(0, Matrix4x4.CreateScale(3f));
        var tripled = Field(scene).Distance(Vector3.Zero);

        // 0.1 from each sphere, blended over 0.4: 0.1 - (0.4 - 0)² / (4 · 0.4) = 0.
        await Assert.That(unit).IsEqualTo(0f).Within(1e-6f);
        await Assert.That(tripled).IsEqualTo(3f * unit).Within(1e-5f);
    }

    [Test]
    public async Task rays_normals_and_materials_find_instances()
    {
        var group = new SdfShapeGroup();
        var green = new SdfMaterial(new Vector3(0f, 1f, 0f), 0.4f);
        group.Shapes.Add(SdfShape.Sphere(Vector3.Zero, 0.5f) with { Material = green });
        var scene = new SdfScene();
        scene.Shapes.Add(SdfShape.Box(Matrix4x4.CreateTranslation(5f, 0f, 0f), new Vector3(0.5f)));
        scene.Groups.Add(group);
        scene.Instances.Add(new SdfInstance(0, Matrix4x4.CreateScale(2f) * Matrix4x4.CreateTranslation(0f, 0f, -5f)));
        var field = Field(scene);

        await Assert.That(field.TryRaycast(Vector3.Zero, -Vector3.UnitZ, 20f, out var distance)).IsTrue();
        await Assert.That(distance).IsEqualTo(4f).Within(5e-3f);
        var hit = new Vector3(0f, 0f, -distance);
        await Assert.That((field.Gradient(hit) - Vector3.UnitZ).Length()).IsLessThan(1e-3f);
        await Assert.That((field.Normal(hit) - Vector3.UnitZ).Length()).IsLessThan(1e-2f);
        field.Sample(hit, out var material);
        await Assert.That(material.Albedo).IsEqualTo(green.Albedo);
    }

    [Test]
    public async Task groups_no_instance_places_and_empty_groups_change_nothing()
    {
        var scene = new SdfScene();
        scene.Shapes.Add(SdfShape.Sphere(Vector3.Zero, 1f) with { Smoothness = 0.2f });
        scene.Shapes.Add(SdfShape.Box(Matrix4x4.CreateTranslation(1.5f, 0f, 0f), new Vector3(0.5f)) with { Smoothness = 0.2f });
        var bare = Field(scene);
        var unplaced = new SdfShapeGroup();
        unplaced.Shapes.Add(SdfShape.Sphere(Vector3.Zero, 3f));
        scene.Groups.AddRange([unplaced, new SdfShapeGroup()]);
        scene.Instances.Add(new SdfInstance(1, Matrix4x4.CreateScale(0.5f)));
        scene.Instances.Add(new SdfInstance(1, Matrix4x4.CreateTranslation(1f, 0f, 0f)));
        var grouped = Field(scene);

        var random = new Random(7);
        for (var sample = 0; sample < 500; sample++)
        {
            var point = Next(random, Vector3.Zero, 6f);
            await Assert.That(grouped.Distance(point)).IsEqualTo(bare.Distance(point));
            await Assert.That(grouped.Gradient(point)).IsEqualTo(bare.Gradient(point));
        }
        await Assert.That(grouped.InstanceCount).IsEqualTo(2);
    }

    [Test]
    public async Task bad_groups_and_instances_are_rejected_and_empty_the_field()
    {
        SdfScene Placing(SdfShapeGroup group, SdfInstance instance)
        {
            var scene = new SdfScene();
            scene.Shapes.Add(SdfShape.Sphere(Vector3.Zero, 1f));
            scene.Groups.Add(group);
            scene.Instances.Add(instance);
            return scene;
        }
        SdfShapeGroup Of(params SdfShape[] shapes)
        {
            var group = new SdfShapeGroup();
            group.Shapes.AddRange(shapes);
            return group;
        }
        var sphere = SdfShape.Sphere(Vector3.Zero, 0.5f);
        var crowded = new SdfShapeGroup();
        for (var i = 0; i <= SdfRenderer.MaxGroupShapes; i++) crowded.Shapes.Add(SdfShape.Sphere(new Vector3(i, 0f, 0f), 0.4f));
        SdfScene[] rejected =
        [
            Placing(Of(sphere), new SdfInstance(1, Matrix4x4.Identity)),
            Placing(Of(sphere), new SdfInstance(-1, Matrix4x4.Identity)),
            Placing(Of(sphere), new SdfInstance(0, Matrix4x4.CreateScale(1f, 2f, 1f))),
            Placing(Of(sphere), new SdfInstance(0, Matrix4x4.CreateScale(0f))),
            Placing(Of(sphere), new SdfInstance(0, Matrix4x4.CreateTranslation(float.NaN, 0f, 0f))),
            Placing(Of(sphere, SdfShape.Plane()), new SdfInstance(0, Matrix4x4.Identity)),
            Placing(Of(SdfShape.Box(Matrix4x4.CreateScale(1f, 3f, 1f), Vector3.One)), new SdfInstance(0, Matrix4x4.Identity)),
            Placing(crowded, new SdfInstance(0, Matrix4x4.Identity)),
        ];
        var field = Field(Placing(Of(sphere), new SdfInstance(0, Matrix4x4.Identity)));
        foreach (var scene in rejected)
        {
            await Assert.That(() => field.Set(scene)).Throws<ArgumentException>();
            await Assert.That(field.Count).IsEqualTo(0);
            await Assert.That(field.InstanceCount).IsEqualTo(0);
            await Assert.That(field.Distance(Vector3.Zero)).IsEqualTo(SdfMath.Far);
        }

        // At the limit, and mirrored, which is still a similarity.
        crowded.Shapes.RemoveAt(crowded.Shapes.Count - 1);
        field.Set(Placing(crowded, new SdfInstance(0, Matrix4x4.CreateScale(-1f, 1f, 1f))));
        await Assert.That(field.InstanceCount).IsEqualTo(1);
        // Shapes alone place no instances.
        field.Set([sphere]);
        await Assert.That(field.InstanceCount).IsEqualTo(0);
    }

    [Test]
    public async Task grid_entries_hold_every_instance_and_group_shape_after_every_scene_shape()
    {
        await Assert.That(SdfGrid.InstanceEntry(0, 0)).IsGreaterThan((uint)SdfRenderer.MaxShapes);
        await Assert.That(SdfGrid.InstanceEntry(SdfRenderer.MaxInstances - 1, SdfRenderer.MaxGroupShapes - 1)).IsEqualTo(uint.MaxValue);
        await Assert.That(SdfGrid.InstanceEntry(1, 0)).IsGreaterThan(SdfGrid.InstanceEntry(0, SdfRenderer.MaxGroupShapes - 1));
    }
}
