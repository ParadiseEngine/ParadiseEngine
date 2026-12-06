namespace Paradise.Rendering.Sdf.Test;

/// <summary>The grid of shape lists the samples of a large scene fold (SdfGrid, sdfGridCell),
/// checked on the CPU against the whole field.</summary>
public class SdfGridTests
{
    /// <summary>Shapes of every kind and operation, a quarter blended, standing on a ground plane
    /// that blends a little, with a wall plane and a clipping intersection: enough of them that the
    /// renderer folds them through the grid.</summary>
    private static SdfField Scattered(int count, int seed, out float side)
    {
        var field = new SdfField();
        field.Set(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(ScatteredShapes(count, seed, out side)));
        return field;
    }

    private static List<SdfShape> ScatteredShapes(int count, int seed, out float side)
    {
        var random = new Random(seed);
        side = MathF.Sqrt(count) * 1.3f;
        var shapes = new List<SdfShape> { SdfShape.Plane() with { Smoothness = 0.1f } };
        for (var i = 1; i < count; i++)
        {
            var at = new Vector3(((float)random.NextDouble() - 0.5f) * side, (float)random.NextDouble() * 1.5f, ((float)random.NextDouble() - 0.5f) * side);
            var turn = Matrix4x4.CreateRotationY((float)random.NextDouble() * MathF.Tau) * Matrix4x4.CreateTranslation(at);
            var size = 0.1f + 0.4f * (float)random.NextDouble();
            var shape = (i % 5) switch
            {
                0 => SdfShape.Sphere(at, size),
                1 => SdfShape.Box(turn, new Vector3(size, size * 0.5f, size * 1.5f)),
                2 => SdfShape.Capsule(turn, size * 0.3f, size * 2f),
                3 => SdfShape.Torus(turn, size, size * 0.25f),
                _ => SdfShape.Cylinder(turn, size, size * 0.6f),
            };
            if (i % 4 == 0) shape = shape with { Smoothness = 0.25f * (float)random.NextDouble() };
            if (i % 13 == 0) shape = shape with { Operation = SdfOperation.Subtraction };
            shapes.Add(shape);
        }
        shapes.Add(new SdfShape { Kind = SdfShapeKind.Plane, Transform = Matrix4x4.CreateRotationZ(MathF.PI / 2f) * Matrix4x4.CreateTranslation(side, 0f, 0f) });
        shapes.Add(SdfShape.Sphere(Vector3.Zero, side) with { Operation = SdfOperation.Intersection });
        return shapes;
    }

    /// <summary>The shader's cell lookup: the list a sample at <paramref name="point"/> folds, and
    /// how far it is from every shape the list leaves out.</summary>
    private static (int Start, int Count, float Clear) Cell(ReadOnlySpan<uint> data, Vector3 point)
    {
        var dims = (X: (int)data[0], Y: (int)data[1], Z: (int)data[2]);
        var origin = new Vector3(BitConverter.UInt32BitsToSingle(data[4]), BitConverter.UInt32BitsToSingle(data[5]), BitConverter.UInt32BitsToSingle(data[6]));
        var cell = BitConverter.UInt32BitsToSingle(data[7]);
        var at = (point - origin) / cell;
        if (dims.X == 0 || at.X < 0f || at.Y < 0f || at.Z < 0f || at.X >= dims.X || at.Y >= dims.Y || at.Z >= dims.Z)
        {
            var size = new Vector3(dims.X, dims.Y, dims.Z) * cell;
            var outside = Vector3.Max(Vector3.Max(origin - point, point - (origin + size)), Vector3.Zero);
            return ((int)data[10], (int)data[3], dims.X == 0 ? SdfMath.Far : BitConverter.UInt32BitsToSingle(data[8]) + outside.Length());
        }
        var record = SdfGrid.HeaderUints + SdfGrid.CellUints * ((int)at.X + dims.X * ((int)at.Y + dims.Y * (int)at.Z));
        return ((int)data[record], (int)data[record + 1], BitConverter.UInt32BitsToSingle(data[record + 3]));
    }

    /// <summary>The field of the listed shapes alone, folded in list order.</summary>
    private static float Fold(SdfField field, ReadOnlySpan<uint> data, int start, int count, Vector3 point)
    {
        var distance = SdfMath.Far;
        var shapes = field.Shapes;
        for (var n = 0; n < count; n++)
        {
            ref readonly var shape = ref shapes[(int)data[start + n]];
            var local = Vector3.Transform(point, shape.WorldToLocal);
            var value = SdfMath.Primitive((SdfShapeKind)shape.Params.X, local, shape.Size) * shape.Params.W;
            distance = SdfMath.Combine((SdfOperation)shape.Params.Y, distance, value, shape.Params.Z, out _);
        }
        return distance;
    }

    [Test]
    [Arguments(1500, 1, false)]
    [Arguments(5000, 2, false)]
    [Arguments(1500, 1, true)]
    [Arguments(5000, 2, true)]
    public async Task a_cell_s_list_is_the_whole_field_within_its_clearance_and_never_more_than_it(int count, int seed, bool pruned)
    {
        var field = Scattered(count, seed, out var side);
        var grid = new SdfGrid();
        grid.Build(field.Shapes);
        if (pruned) grid.Prune(field.Packed, field.PackedInstances, field.PackedGroupShapes);
        // An array, since the checks below await.
        var data = grid.Data.ToArray();
        await Assert.That(grid.Dims.X * grid.Dims.Y * grid.Dims.Z).IsGreaterThan(1000);

        var random = new Random(seed + 7);
        int near = 0, inEmpty = 0, outside = 0;
        for (var sample = 0; sample < 20000; sample++)
        {
            // Mostly among the shapes, some above and beyond them, some outside the grid.
            var point = new Vector3(((float)random.NextDouble() - 0.5f) * side * 1.4f, -0.5f + (float)random.NextDouble() * (sample % 10 == 0 ? 20f : 3f),
                ((float)random.NextDouble() - 0.5f) * side * 1.4f);
            var (start, length, clear) = Cell(data, point);
            await Assert.That(clear).IsGreaterThan(0f);
            for (var n = 1; n < length; n++)
                if (data[start + n - 1] >= data[start + n]) Assert.Fail($"The list at {point} is out of fold order.");

            var whole = field.Distance(point);
            var listed = Fold(field, data, start, length, point);
            var answer = MathF.Min(listed, clear);
            // A sample may answer less than the field, never more: a step never passes a shape.
            if (answer > whole + 1e-3f)
                Assert.Fail($"At {point} the cell answers {answer} (list {listed}, clear {clear}) but the field is {whole}.");
            // Nearer than the clearance, the list is the field. Deep inside a solid a far
            // subtraction can still raise it, as the renderer's own selection allows: nothing reads there.
            if (listed < clear - 1e-3f && listed > -0.05f)
            {
                near++;
                if (MathF.Abs(listed - whole) > 1e-3f)
                    Assert.Fail($"At {point} the list gives {listed} within its clearance {clear}, the field {whole}.");
            }
            if (length == (int)data[3] && start == (int)data[10]) inEmpty++;
            if (clear > grid.Guard + 1e-4f) outside++;
        }
        // Every case was exercised.
        await Assert.That(near).IsGreaterThan(1000);
        await Assert.That(inEmpty).IsGreaterThan(100);
        await Assert.That(outside).IsGreaterThan(100);
    }

    [Test]
    public async Task the_grid_fits_one_storage_binding_however_many_shapes_every_list_keeps()
    {
        // A dense field fills about every cell of the grid, and every listed cell repeats what every
        // ray keeps: sixty clipping intersections would have taken the lists past 128 MiB, the
        // binding size WebGPU allows by default.
        var random = new Random(5);
        var shapes = new List<SdfShape> { SdfShape.Plane() };
        var side = 60f;
        for (var i = 0; i < 40000; i++)
            shapes.Add(SdfShape.Sphere(new Vector3(((float)random.NextDouble() - 0.5f) * side, (float)random.NextDouble() * 3f, ((float)random.NextDouble() - 0.5f) * side), 0.1f + 0.2f * (float)random.NextDouble()));
        for (var i = 0; i < 60; i++)
            shapes.Add(SdfShape.Sphere(Vector3.Zero, side + i) with { Operation = SdfOperation.Intersection });
        var field = new SdfField();
        field.Set(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(shapes));
        var grid = new SdfGrid();
        grid.Build(field.Shapes);
        await Assert.That((long)grid.Length).IsLessThanOrEqualTo(SdfGrid.MaxUints);
        await Assert.That(grid.Dims.X * grid.Dims.Y * grid.Dims.Z).IsGreaterThan(1000);

        // Widened, the cells still answer as the field does.
        var data = grid.Data.ToArray();
        var near = 0;
        for (var sample = 0; sample < 300; sample++)
        {
            var point = new Vector3(((float)random.NextDouble() - 0.5f) * side, (float)random.NextDouble() * 4f, ((float)random.NextDouble() - 0.5f) * side);
            var (start, length, clear) = Cell(data, point);
            var whole = field.Distance(point);
            var listed = Fold(field, data, start, length, point);
            if (MathF.Min(listed, clear) > whole + 1e-3f) Assert.Fail($"At {point} the cell answers more than the field.");
            if (listed < clear - 1e-3f && listed > -0.05f)
            {
                near++;
                if (MathF.Abs(listed - whole) > 1e-3f) Assert.Fail($"At {point} the list gives {listed}, the field {whole}.");
            }
        }
        await Assert.That(near).IsGreaterThan(30);
    }

    /// <summary>The scattered field, and three groups of blending, carving and clipping shapes placed
    /// among its shapes, scaled and turned, close enough to each other and to the field that runs
    /// overlap, dominate and fall behind.</summary>
    internal static SdfScene Mixed(out float side)
    {
        var scene = new SdfScene();
        scene.Shapes.AddRange(ScatteredShapes(1500, 3, out side));
        var random = new Random(493);
        var blob = new SdfShapeGroup();
        blob.Shapes.Add(SdfShape.Sphere(new Vector3(0f, 0.5f, 0f), 0.35f) with { Smoothness = 0.2f });
        blob.Shapes.Add(SdfShape.Box(Matrix4x4.CreateTranslation(0.3f, 0.4f, 0f), new Vector3(0.2f), 0.02f) with { Smoothness = 0.2f });
        blob.Shapes.Add(SdfShape.Sphere(new Vector3(0.1f, 0.7f, 0.2f), 0.12f) with { Operation = SdfOperation.Subtraction, Smoothness = 0.05f });
        var post = new SdfShapeGroup();
        post.Shapes.Add(SdfShape.Capsule(Matrix4x4.CreateTranslation(0f, 0.6f, 0f), 0.1f, 0.5f));
        post.Shapes.Add(SdfShape.Torus(Matrix4x4.CreateTranslation(0f, 0.9f, 0f), 0.2f, 0.05f) with { Smoothness = 0.1f });
        var clipped = new SdfShapeGroup();
        clipped.Shapes.Add(SdfShape.Box(Matrix4x4.CreateTranslation(0f, 0.5f, 0f), new Vector3(0.4f), 0f));
        clipped.Shapes.Add(SdfShape.Sphere(new Vector3(0f, 0.5f, 0f), 0.5f) with { Operation = SdfOperation.Intersection, Smoothness = 0.05f });
        scene.Groups.AddRange([blob, post, clipped]);
        for (var i = 0; i < 300; i++)
        {
            var at = new Vector3(((float)random.NextDouble() - 0.5f) * side, 0f, ((float)random.NextDouble() - 0.5f) * side);
            scene.Instances.Add(new SdfInstance(i % 3, Matrix4x4.CreateScale(0.6f + 0.8f * (float)random.NextDouble())
                * Matrix4x4.CreateRotationY((float)random.NextDouble() * MathF.Tau) * Matrix4x4.CreateTranslation(at)));
        }
        return scene;
    }

    /// <summary>The field's instance shapes placed as SdfSceneData places them for the grid.</summary>
    internal static (Vector4[] Spheres, uint[] Entries) Place(SdfField field)
    {
        var spheres = new List<Vector4>();
        var entries = new List<uint>();
        for (var k = 0; k < field.InstanceCount; k++)
        {
            var packed = field.PackedInstances[k];
            for (var s = 0; s < (int)packed.Group.Y; s++)
            {
                ref readonly var shape = ref field.PackedGroupShapes[(int)packed.Group.X + s];
                spheres.Add(field.GroupHasIntersection(field.PlacedInstances[k].Group) ? packed.Bounds
                    : new Vector4(Vector3.Transform(new Vector3(shape.Bounds.X, shape.Bounds.Y, shape.Bounds.Z), field.PlacedInstances[k].Transform),
                        (shape.Bounds.W + shape.Cull.X) * packed.Group.Z * 1.001f + 1e-4f));
                entries.Add(SdfGrid.InstanceEntry(k, s));
            }
        }
        return (spheres.ToArray(), entries.ToArray());
    }

    /// <summary>The fold of a list that may hold instance runs, as sdfField.slang folds it: the scene's
    /// entries in order, then each run in its instance's space, unioned hard.</summary>
    internal static float FoldRuns(SdfField field, uint[] data, int start, int count, Vector3 point)
    {
        var distance = SdfMath.Far;
        var shapes = field.Packed;
        var n = 0;
        for (; n < count && data[start + n] < SdfGrid.InstanceBit; n++)
        {
            ref readonly var shape = ref shapes[(int)data[start + n]];
            var value = SdfMath.Primitive((SdfShapeKind)shape.Params.X, Vector3.Transform(point, shape.WorldToLocal), shape.Size) * shape.Params.W;
            distance = SdfMath.Combine((SdfOperation)shape.Params.Y, distance, value, shape.Params.Z, out _);
        }
        while (n < count)
        {
            var instance = (int)((data[start + n] - SdfGrid.InstanceBit) >> SdfGrid.InstanceShapeBits);
            ref readonly var placed = ref field.PackedInstances[instance];
            var local = Vector3.Transform(point, placed.WorldToLocal);
            var run = SdfMath.Far;
            for (; n < count && (int)((data[start + n] - SdfGrid.InstanceBit) >> SdfGrid.InstanceShapeBits) == instance; n++)
            {
                ref readonly var shape = ref field.PackedGroupShapes[(int)placed.Group.X + (int)(data[start + n] & ((1u << SdfGrid.InstanceShapeBits) - 1u))];
                var value = SdfMath.Primitive((SdfShapeKind)shape.Params.X, Vector3.Transform(local, shape.WorldToLocal), shape.Size) * shape.Params.W;
                run = SdfMath.Combine((SdfOperation)shape.Params.Y, run, value, shape.Params.Z, out _);
            }
            distance = MathF.Min(distance, run * placed.Group.Z);
        }
        return distance;
    }

    [Test]
    public async Task a_pruned_list_folds_as_the_whole_list_everywhere_in_its_cell()
    {
        // The scattered field, and three groups of blending, carving and clipping shapes placed
        // among its shapes, scaled and turned, close enough to each other and to the field that runs
        // overlap, dominate and fall behind.
        var scene = Mixed(out _);
        var random = new Random(493);
        var field = new SdfField();
        field.Set(scene);
        var (spheres, entries) = Place(field);
        var grid = new SdfGrid();
        grid.Build(field.Packed, field.Count, spheres, entries);
        var whole = grid.Data.ToArray();
        grid.Prune(field.Packed, field.PackedInstances, field.PackedGroupShapes);
        var pruned = grid.Data.ToArray();
        var dims = grid.Dims;

        long before = 0, after = 0;
        var checkedPoints = 0;
        var worst = 0f;
        for (var c = 0; c < dims.X * dims.Y * dims.Z; c++)
        {
            var record = SdfGrid.HeaderUints + SdfGrid.CellUints * c;
            var (start, length, kept) = ((int)whole[record], (int)whole[record + 1], (int)pruned[record + 1]);
            if ((uint)start == whole[10]) continue;
            before += length;
            after += kept;
            if (c % 7 != 0) continue;
            var corner = grid.Origin + new Vector3(c % dims.X, c / dims.X % dims.Y, c / (dims.X * dims.Y)) * grid.Cell;
            for (var sample = 0; sample < 4; sample++)
            {
                // Anywhere in the cell, its corners included.
                var point = corner + new Vector3((float)random.NextDouble(), (float)random.NextDouble(), (float)random.NextDouble()) * grid.Cell;
                var a = FoldRuns(field, whole, start, length, point);
                var b = FoldRuns(field, pruned, start, kept, point);
                worst = MathF.Max(worst, MathF.Abs(a - b));
                if (MathF.Abs(a - b) > 1e-4f) Assert.Fail($"Cell {c} at {point}: the whole list folds to {a}, the pruned one to {b}.");
                checkedPoints++;
            }
        }
        await Assert.That(checkedPoints).IsGreaterThan(10000);
        // It does shorten them.
        await Assert.That(after).IsLessThan(before * 9 / 10);
    }

    private static SdfGrid.GpuPlan Plan(SdfField field, SdfGrid grid, bool changed) => grid.PlanGpu(field.Packed, field.Count, field.PlacedInstances,
        field.PackedInstances, field.InstanceCount, field.PackedGroupShapes, changed, field.ChangedShapes, field.ChangedInstances);

    /// <summary>A plan of the scene as a new renderer makes it: not following another.</summary>
    private static (SdfGrid Grid, SdfGrid.GpuPlan Plan) NewPlan(SdfScene scene)
    {
        var field = new SdfField();
        field.Set(scene);
        var grid = new SdfGrid();
        return (grid, Plan(field, grid, false));
    }

    /// <summary>The bounds of the items' grown spheres, the scene's and the instances' shapes, as a plan finds them.</summary>
    private static (Vector3 Min, Vector3 Max) ItemBounds(SdfScene scene)
    {
        var field = new SdfField();
        field.Set(scene);
        var grid = new SdfGrid();
        var plan = Plan(field, grid, false);
        var (min, max) = (new Vector3(float.PositiveInfinity), new Vector3(float.NegativeInfinity));
        void Add(Vector4 sphere)
        {
            var center = new Vector3(sphere.X, sphere.Y, sphere.Z);
            (min, max) = (Vector3.Min(min, center - new Vector3(sphere.W)), Vector3.Max(max, center + new Vector3(sphere.W)));
        }
        for (var i = 0; i < plan.SceneItems; i++) Add(grid.Item(i).Sphere);
        foreach (var sphere in Place(field).Spheres) Add(sphere);
        return (min, max);
    }

    /// <summary>Whether the grid's cells, less their guard, hold the bounds.</summary>
    private static bool Holds(SdfGrid grid, (Vector3 Min, Vector3 Max) bounds)
    {
        var low = grid.Origin + new Vector3(grid.Guard - 1e-3f);
        var high = grid.Origin + new Vector3(grid.Dims.X, grid.Dims.Y, grid.Dims.Z) * grid.Cell - new Vector3(grid.Guard - 1e-3f);
        return bounds.Min.X >= low.X && bounds.Min.Y >= low.Y && bounds.Min.Z >= low.Z && bounds.Max.X <= high.X && bounds.Max.Y <= high.Y && bounds.Max.Z <= high.Z;
    }

    [Test]
    public async Task a_plan_after_a_change_in_part_is_the_plan_of_the_whole_scene_on_its_grid()
    {
        var scene = Mixed(out var side);
        var field = new SdfField();
        var grid = new SdfGrid();
        field.Set(scene);
        Plan(field, grid, false);
        var random = new Random(9);
        var followed = 0;
        for (var round = 0; round < 24; round++)
        {
            // A few shapes and instances nudged, or one carried to the field's edge, which moves its
            // bounds; now and then an instance scaled, which changes the radii's sum.
            for (var m = 0; m < 6; m++)
            {
                var i = 1 + random.Next(scene.Shapes.Count - 1);
                var step = round % 5 == 4 ? side : 0.3f;
                scene.Shapes[i] = scene.Shapes[i] with { Transform = scene.Shapes[i].Transform * Matrix4x4.CreateTranslation(step * (random.NextSingle() - 0.5f), 0f, step * (random.NextSingle() - 0.5f)) };
                var k = random.Next(scene.Instances.Count);
                var move = round % 7 == 6 && m == 0 ? Matrix4x4.CreateScale(1.1f) : Matrix4x4.CreateTranslation(0.2f, 0f, -0.1f);
                scene.Instances[k] = scene.Instances[k] with { Transform = scene.Instances[k].Transform * move };
            }
            field.Set(scene);
            var plan = Plan(field, grid, field.Incremental);
            if (grid.Followed) followed++;

            // A plan that does not follow the last is a new renderer's; one that does may keep the
            // last grid, which still holds every item.
            var (exact, exactPlan) = NewPlan(scene);
            if (!grid.Followed)
            {
                await Assert.That(plan).IsEqualTo(exactPlan);
                await Assert.That(grid.Data[..SdfGrid.HeaderUints].SequenceEqual(exact.Data[..SdfGrid.HeaderUints])).IsTrue();
            }
            await Assert.That(Holds(grid, ItemBounds(scene))).IsTrue();

            // On that grid, it is the plan of the whole scene.
            var freshField = new SdfField();
            freshField.Set(scene);
            var fresh = new SdfGrid();
            fresh.PlanOnGridOf(grid);
            var expected = Plan(freshField, fresh, false);
            await Assert.That(plan).IsEqualTo(expected);
            // The header and the kept list, which the CPU writes; the GPU writes the records between.
            await Assert.That(grid.Data[..SdfGrid.HeaderUints].SequenceEqual(fresh.Data[..SdfGrid.HeaderUints])).IsTrue();
            await Assert.That(grid.Data[plan.KeptStart..].SequenceEqual(fresh.Data[plan.KeptStart..])).IsTrue();
            var (items, freshItems) = (new SdfGridItemGpu[plan.SceneItems], new SdfGridItemGpu[plan.SceneItems]);
            grid.CopyItems(items);
            fresh.CopyItems(freshItems);
            await Assert.That(System.Runtime.InteropServices.MemoryMarshal.AsBytes(items.AsSpan())
                .SequenceEqual(System.Runtime.InteropServices.MemoryMarshal.AsBytes(freshItems.AsSpan()))).IsTrue();
        }
        await Assert.That(followed).IsGreaterThan(18);
    }

    [Test]
    public async Task a_moving_scene_keeps_its_grid_until_an_item_leaves_the_padded_box()
    {
        var scene = Mixed(out var side);
        // A walker past the field's edge, alone in setting its bounds there.
        scene.Instances.Add(new SdfInstance(1, Matrix4x4.CreateTranslation(side * 0.5f + 2f, 0f, 0f)));
        var walker = scene.Instances.Count - 1;
        var field = new SdfField();
        var grid = new SdfGrid();
        field.Set(scene);
        Plan(field, grid, false);
        byte[] Header() => System.Runtime.InteropServices.MemoryMarshal.AsBytes(grid.Data[..SdfGrid.HeaderUints]).ToArray();

        // Moved within its bounds, it keeps the exact grid a new renderer plans: a still scene's.
        var random = new Random(5);
        for (var m = 0; m < 6; m++)
        {
            var k = random.Next(walker);
            if (scene.Instances[k].Transform.Translation.Length() > side * 0.3f) continue;
            scene.Instances[k] = scene.Instances[k] with { Transform = scene.Instances[k].Transform * Matrix4x4.CreateTranslation(0.3f, 0f, 0.2f) };
        }
        field.Set(scene);
        Plan(field, grid, field.Incremental);
        await Assert.That(grid.Followed).IsTrue();
        await Assert.That(Header().SequenceEqual(System.Runtime.InteropServices.MemoryMarshal.AsBytes(NewPlan(scene).Grid.Data[..SdfGrid.HeaderUints]).ToArray())).IsTrue();

        // Walking out, it fits a box padded around the items the first time the walker leaves the
        // last one, and keeps it while the walker stays inside.
        int fitted = 0, kept = 0;
        for (var step = 0; step < 12; step++)
        {
            scene.Instances[walker] = scene.Instances[walker] with { Transform = scene.Instances[walker].Transform * Matrix4x4.CreateTranslation(0.25f, 0f, 0f) };
            var before = Header();
            field.Set(scene);
            Plan(field, grid, field.Incremental);
            await Assert.That(grid.Followed).IsTrue();
            var bounds = ItemBounds(scene);
            await Assert.That(Holds(grid, bounds)).IsTrue();
            if (Header().SequenceEqual(before))
            {
                kept++;
                continue;
            }
            fitted++;
            var pad = (bounds.Max - bounds.Min) * 0.02f + new Vector3(1e-3f);
            var low = grid.Origin + new Vector3(grid.Guard);
            await Assert.That(Vector3.Distance(low, bounds.Min - pad)).IsLessThan(1e-3f);
            // The walker's shapes keep their radii: the cells are as wide as a new plan's.
            await Assert.That(grid.Cell).IsEqualTo(NewPlan(scene).Grid.Cell);
        }
        await Assert.That(fitted).IsGreaterThanOrEqualTo(2);
        await Assert.That(fitted).IsLessThanOrEqualTo(4);
        await Assert.That(kept).IsGreaterThanOrEqualTo(8);

        // Back where it stood, the box is looser than one padded around the items: fitted again.
        scene.Instances[walker] = scene.Instances[walker] with { Transform = scene.Instances[walker].Transform * Matrix4x4.CreateTranslation(-3f, 0f, 0f) };
        var wide = Header();
        field.Set(scene);
        Plan(field, grid, field.Incremental);
        await Assert.That(Header().SequenceEqual(wide)).IsFalse();
        var back = ItemBounds(scene);
        await Assert.That(Holds(grid, back)).IsTrue();
        var backPad = (back.Max.X - back.Min.X) * 0.02f + 1e-3f;
        await Assert.That(grid.Origin.X + grid.Dims.X * grid.Cell - grid.Guard).IsLessThanOrEqualTo(back.Max.X + backPad + grid.Cell);
    }

    [Test]
    public async Task blend_margins_that_change_as_shapes_move_keep_the_grid_s_cells()
    {
        var scene = Mixed(out var side);
        var field = new SdfField();
        var grid = new SdfGrid();
        field.Set(scene);
        Plan(field, grid, false);
        var header = grid.Data[..SdfGrid.HeaderUints].ToArray();

        // A wide blend carried beside a hard shape before it in the list, inside the field: the
        // hard shape takes a margin from it, and its grown sphere, so the radii's sum, changes.
        bool Inner(int i) => scene.Shapes[i].Operation == SdfOperation.Union && scene.Shapes[i].Transform.Translation.Length() < side * 0.3f;
        var hard = Enumerable.Range(1, scene.Shapes.Count - 3).First(i => Inner(i) && scene.Shapes[i].Smoothness == 0f && field.Packed[i].Cull.X == 0f);
        var blend = Enumerable.Range(hard + 1, scene.Shapes.Count - 3 - hard).First(i => Inner(i) && scene.Shapes[i].Smoothness > 0.1f);
        var beside = scene.Shapes[hard].Transform.Translation + new Vector3(0.6f, 0f, 0f) - scene.Shapes[blend].Transform.Translation;
        scene.Shapes[blend] = scene.Shapes[blend] with { Transform = scene.Shapes[blend].Transform * Matrix4x4.CreateTranslation(beside) };
        field.Set(scene);
        await Assert.That(field.Incremental).IsTrue();
        await Assert.That(field.ChangedShapes.Contains(hard)).IsTrue();

        Plan(field, grid, true);
        await Assert.That(grid.Followed && grid.KeptGroups).IsTrue();
        await Assert.That(grid.MovedItems.Length).IsGreaterThanOrEqualTo(2);
        await Assert.That(grid.Data[..SdfGrid.HeaderUints].SequenceEqual(header)).IsTrue();
        // A new plan sizes its cells from the new sum.
        await Assert.That(NewPlan(scene).Grid.Cell).IsNotEqualTo(grid.Cell);
    }

    [Test]
    public async Task a_field_with_nothing_bounded_lists_only_what_every_ray_keeps()
    {
        var field = new SdfField();
        field.Set([SdfShape.Plane(), SdfShape.Plane(2f) with { Operation = SdfOperation.Subtraction }]);
        var grid = new SdfGrid();
        grid.Build(field.Shapes);
        var (start, length, clear) = Cell(grid.Data, new Vector3(3f, 1f, -2f));
        await Assert.That(length).IsEqualTo(2);
        await Assert.That(clear).IsEqualTo(SdfMath.Far);
        await Assert.That(Fold(field, grid.Data, start, length, new Vector3(3f, 1f, -2f))).IsEqualTo(field.Distance(new Vector3(3f, 1f, -2f)));
    }
}
