using System.Runtime.InteropServices;

namespace Paradise.Rendering.Sdf.Test;

/// <summary>A field set again with part of its scene moved: what it packs again in place must be
/// what a new field packs from the whole scene, byte for byte.</summary>
public class SdfFieldMoveTests
{
    private static Vector3 Next(Random random, float extent) => new(
        (random.NextSingle() - 0.5f) * extent, (random.NextSingle() - 0.5f) * extent, (random.NextSingle() - 0.5f) * extent);

    /// <summary>Spheres, boxes and capsules over a square, most of them blended, some widely, so that
    /// blends carry margins along chains; subtractions, an intersection, a wide blended slab, and
    /// blending planes first, in the middle and last. <paramref name="planesFirst"/> leaves only the
    /// first plane blending, so that the whole pass can find margins on several threads.</summary>
    private static List<SdfShape> Scene(int count, Random random, bool planesFirst = false)
    {
        var side = MathF.Sqrt(count) * 1.1f;
        var shapes = new List<SdfShape> { SdfShape.Plane() with { Smoothness = 0.15f } };
        for (var i = 1; i < count; i++)
        {
            var at = new Vector3((random.NextSingle() - 0.5f) * side, random.NextSingle(), (random.NextSingle() - 0.5f) * side);
            var size = 0.1f + 0.4f * random.NextSingle();
            var shape = (i % 3) switch
            {
                0 => SdfShape.Sphere(at, size),
                1 => SdfShape.Box(Matrix4x4.CreateRotationY(random.NextSingle()) * Matrix4x4.CreateTranslation(at), new Vector3(size, size * 0.6f, size), 0.02f),
                _ => SdfShape.Capsule(Matrix4x4.CreateRotationZ(random.NextSingle()) * Matrix4x4.CreateTranslation(at), size * 0.4f, size),
            };
            if (i % 4 != 0) shape = shape with { Smoothness = 0.6f * random.NextSingle() * random.NextSingle() };
            if (i % 97 == 0) shape = shape with { Operation = SdfOperation.Subtraction };
            shapes.Add(shape);
        }
        shapes.Insert(count / 3, SdfShape.Box(Matrix4x4.CreateTranslation(0f, -3f, 0f), new Vector3(side * 0.3f, 1f, side * 0.3f)) with { Smoothness = 0.4f });
        shapes.Insert(count / 2, SdfShape.Plane(-1.5f) with { Smoothness = planesFirst ? 0f : 0.05f });
        shapes.Insert(2 * count / 3, SdfShape.Sphere(Vector3.Zero, side) with { Operation = SdfOperation.Intersection, Smoothness = 0.1f });
        shapes.Add(SdfShape.Plane(-2f) with { Smoothness = planesFirst ? 0f : 0.08f });
        return shapes;
    }

    /// <summary>A field that finds the whole pass's margins on threads from <paramref name="slabs"/>
    /// slabs, however few its shapes, or one shape at a time with none.</summary>
    private static SdfField Field(int slabs) => slabs > 0
        ? new SdfField { ParallelMargins = true, ParallelMarginsFrom = 0, MarginSlabs = slabs }
        : new SdfField();

    private static void AssertSame(SdfField field, SdfField fresh, string what)
    {
        if (Same(field.Shapes, fresh.Shapes)) return;
        var at = Enumerable.Range(0, fresh.Count).First(i => !Same(field.Shapes.Slice(i, 1), fresh.Shapes.Slice(i, 1)));
        Assert.Fail($"{what}: shape {at} packed {field.Shapes[at].Cull}, one at a time {fresh.Shapes[at].Cull}.");
    }

    [Test]
    [Arguments(300, 2)]
    [Arguments(300, 7)]
    [Arguments(4000, 3)]
    [Arguments(4000, 16)]
    public async Task the_whole_pass_on_threads_packs_what_one_at_a_time_packs(int count, int slabs)
    {
        for (var seed = 0; seed < 4; seed++)
        {
            // Every other scene has blending planes after its bounded shapes, which the threads leave alone.
            var shapes = Scene(count, new Random(seed * 31 + count), planesFirst: seed % 2 == 0);
            var field = Field(slabs);
            field.Set(CollectionsMarshal.AsSpan(shapes));
            var fresh = Field(0);
            fresh.Set(CollectionsMarshal.AsSpan(shapes));
            AssertSame(field, fresh, $"Seed {seed}");
        }
        await Assert.That(count).IsGreaterThan(0);
    }

    [Test]
    public async Task blends_whose_margins_chain_across_every_slab_pack_as_one_at_a_time()
    {
        // Spheres in a line along x, each blending with the next and wider than the last, so each
        // takes its margin from the one after it, across every slab boundary; and hard boxes along it.
        var shapes = new List<SdfShape> { SdfShape.Plane() with { Smoothness = 0.05f } };
        for (var i = 0; i < 2000; i++)
        {
            shapes.Add(SdfShape.Sphere(new Vector3(i * 0.3f, 0f, 0f), 0.2f) with { Smoothness = 0.01f + 0.0001f * i });
            if (i % 3 == 0) shapes.Add(SdfShape.Box(Matrix4x4.CreateTranslation(i * 0.3f, 0.25f, 0f), new Vector3(0.1f)));
        }
        foreach (var slabs in new[] { 2, 5, 32 })
        {
            var field = Field(slabs);
            field.Set(CollectionsMarshal.AsSpan(shapes));
            var fresh = Field(0);
            fresh.Set(CollectionsMarshal.AsSpan(shapes));
            AssertSame(field, fresh, $"{slabs} slabs");
        }
        await Assert.That(shapes.Count).IsGreaterThan(2000);
    }

    private static bool Same<T>(ReadOnlySpan<T> a, ReadOnlySpan<T> b) where T : unmanaged =>
        MemoryMarshal.AsBytes(a).SequenceEqual(MemoryMarshal.AsBytes(b));

    [Test]
    [Arguments(300, 0)]
    [Arguments(4000, 0)]
    [Arguments(4000, 3)]
    public async Task moving_some_shapes_packs_what_a_new_field_packs(int count, int slabs)
    {
        var random = new Random(count);
        var shapes = Scene(count, random, planesFirst: slabs > 0);
        var side = MathF.Sqrt(count) * 1.1f;
        var field = Field(slabs);
        field.Set(CollectionsMarshal.AsSpan(shapes));
        var incremental = 0;
        for (var round = 0; round < 60; round++)
        {
            var before = field.Shapes.ToArray();
            // A few shapes nudged, or one carried across the square, or one recolored; now and then
            // one whose blend changes, or too many to move one by one.
            var moving = round % 10 == 9 ? shapes.Count / 4 : 1 + random.Next(Math.Max(1, shapes.Count / 40));
            for (var m = 0; m < moving; m++)
            {
                var i = random.Next(shapes.Count);
                var shape = shapes[i];
                shapes[i] = (round % 4) switch
                {
                    0 => shape with { Transform = shape.Transform * Matrix4x4.CreateTranslation(Next(random, side)) },
                    1 => shape with { Material = new SdfMaterial(new Vector3(random.NextSingle()), 0.5f) },
                    _ => shape with { Transform = shape.Transform * Matrix4x4.CreateTranslation(Next(random, 0.6f)) },
                };
            }
            if (round % 13 == 12)
            {
                var i = random.Next(shapes.Count);
                shapes[i] = shapes[i] with { Smoothness = shapes[i].Smoothness + 0.1f };
            }

            field.Set(CollectionsMarshal.AsSpan(shapes));
            var fresh = new SdfField();
            fresh.Set(CollectionsMarshal.AsSpan(shapes));
            if (!Same(field.Shapes, fresh.Shapes))
            {
                var at = Enumerable.Range(0, fresh.Count).First(i => !Same(field.Shapes.Slice(i, 1), fresh.Shapes.Slice(i, 1)));
                Assert.Fail($"Round {round} ({(field.Incremental ? "incremental" : "whole")}): shape {at} packed {field.Shapes[at].Cull}, a new field {fresh.Shapes[at].Cull}.");
            }
            if (!field.Incremental) continue;
            incremental++;
            var listed = new HashSet<int>(field.ChangedShapes.ToArray());
            for (var i = 0; i < before.Length; i++)
            {
                if (!listed.Contains(i) && !Same(field.Shapes.Slice(i, 1), before.AsSpan(i, 1)))
                    Assert.Fail($"Round {round}: shape {i} changed but is not listed.");
            }
            for (var c = 1; c < field.ChangedShapes.Length; c++)
            {
                if (field.ChangedShapes[c] <= field.ChangedShapes[c - 1]) Assert.Fail($"Round {round}: changed shapes out of order.");
            }
        }
        await Assert.That(incremental).IsGreaterThan(30);
    }

    /// <summary>Figures of four shapes in a crowd, close enough that neighbours blend: a blended
    /// torso and head of different blend radii, and two hard limbs.</summary>
    private static List<SdfShape> Crowd(int figures, Random random)
    {
        var shapes = new List<SdfShape> { SdfShape.Plane() with { Smoothness = 0.05f } };
        var side = (int)MathF.Ceiling(MathF.Sqrt(figures));
        for (var f = 0; f < figures; f++)
        {
            var at = new Vector3(f % side * 0.7f + 0.2f * random.NextSingle(), 0f, f / side * 0.7f + 0.2f * random.NextSingle());
            shapes.Add(SdfShape.Capsule(Matrix4x4.CreateTranslation(at + new Vector3(0f, 1f, 0f)), 0.2f, 0.3f) with { Smoothness = 0.04f + 0.06f * random.NextSingle() });
            shapes.Add(SdfShape.Sphere(at + new Vector3(0f, 1.6f, 0f), 0.15f) with { Smoothness = 0.03f });
            shapes.Add(SdfShape.Capsule(Matrix4x4.CreateTranslation(at + new Vector3(-0.25f, 1f, 0f)), 0.05f, 0.3f));
            shapes.Add(SdfShape.Capsule(Matrix4x4.CreateTranslation(at + new Vector3(0.25f, 1f, 0f)), 0.05f, 0.3f));
        }
        return shapes;
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task nudging_many_shapes_a_little_packs_what_a_new_field_packs(bool wholeFigures)
    {
        // Enough shapes that a ninth of them moved packs, and finds the hard shapes' margins, on
        // threads, with the threads switched on and off between frames.
        var random = new Random(wholeFigures ? 17 : 18);
        var shapes = Crowd(9000, random);
        var field = new SdfField { ParallelMargins = true };
        field.Set(CollectionsMarshal.AsSpan(shapes));
        var incremental = 0;
        for (var round = 0; round < 12; round++)
        {
            field.ParallelMargins = round % 3 != 2;
            // A few centimeters a frame, as figures walk; now and then one far, which leaves its neighbours.
            for (var m = 0; m < shapes.Count / 9; m += wholeFigures ? 4 : 1)
            {
                var first = wholeFigures ? 1 + 4 * random.Next(9000) : 1 + random.Next(shapes.Count - 1);
                var step = round % 4 == 3 && m == 0 ? new Vector3(5f, 0f, 3f) : Next(random, 0.06f);
                for (var i = first; i < first + (wholeFigures ? 4 : 1); i++)
                    shapes[i] = shapes[i] with { Transform = shapes[i].Transform * Matrix4x4.CreateTranslation(step) };
            }
            field.Set(CollectionsMarshal.AsSpan(shapes));
            var fresh = Field(0);
            fresh.Set(CollectionsMarshal.AsSpan(shapes));
            AssertSame(field, fresh, $"Round {round} ({(field.Incremental ? "incremental" : "whole")})");
            if (field.Incremental) incremental++;
        }
        await Assert.That(incremental).IsGreaterThan(8);

        // A blend radius that changes among many moved shapes packs everything again.
        field.ParallelMargins = true;
        for (var i = 1; i < shapes.Count; i += 10) shapes[i] = shapes[i] with { Transform = shapes[i].Transform * Matrix4x4.CreateTranslation(0.01f, 0f, 0f) };
        shapes[5000] = shapes[5000] with { Smoothness = shapes[5000].Smoothness + 0.01f };
        field.Set(CollectionsMarshal.AsSpan(shapes));
        await Assert.That(field.Incremental).IsFalse();

        // Among many moved shapes, the first rejected one is reported.
        for (var i = 1; i < shapes.Count; i += 10) shapes[i] = shapes[i] with { Transform = shapes[i].Transform * Matrix4x4.CreateTranslation(0.01f, 0f, 0f) };
        shapes[30001] = shapes[30001] with { Transform = Matrix4x4.CreateScale(1f, 2f, 1f) };
        shapes[20001] = shapes[20001] with { Transform = Matrix4x4.CreateScale(1f, 3f, 1f) };
        await Assert.That(() => field.Set(CollectionsMarshal.AsSpan(shapes))).Throws<ArgumentException>().WithMessageContaining("SDF shape 20001:");
    }

    [Test]
    public async Task moving_some_instances_packs_what_a_new_field_packs()
    {
        var random = new Random(493);
        var scene = new SdfScene();
        for (var g = 0; g < 3; g++)
        {
            var group = new SdfShapeGroup();
            for (var s = 0; s < 4 + g; s++)
                group.Shapes.Add(SdfShape.Sphere(Next(random, 1f), 0.2f + 0.1f * s) with { Smoothness = 0.1f * g });
            scene.Groups.Add(group);
        }
        scene.Shapes.Add(SdfShape.Plane());
        for (var k = 0; k < 2000; k++)
            scene.Instances.Add(new SdfInstance(k % 3, Matrix4x4.CreateRotationY(random.NextSingle()) * Matrix4x4.CreateTranslation(Next(random, 60f))));
        var field = new SdfField();
        field.Set(scene);
        var incremental = 0;
        for (var round = 0; round < 30; round++)
        {
            var before = field.Instances.ToArray();
            var moving = round % 10 == 9 ? 600 : 1 + random.Next(40);
            for (var m = 0; m < moving; m++)
            {
                var k = random.Next(scene.Instances.Count);
                var instance = scene.Instances[k];
                scene.Instances[k] = round % 5 == 4
                    ? instance with { Group = (instance.Group + 1) % 3 }
                    : instance with { Transform = instance.Transform * Matrix4x4.CreateTranslation(Next(random, 2f)) };
            }
            field.Set(scene);
            var fresh = new SdfField();
            fresh.Set(scene);
            await Assert.That(Same(field.Instances, fresh.Instances)).IsTrue();
            await Assert.That(Same(field.GroupShapes, fresh.GroupShapes)).IsTrue();
            await Assert.That(Same(field.Shapes, fresh.Shapes)).IsTrue();
            if (!field.Incremental) continue;
            incremental++;
            var listed = new HashSet<int>(field.ChangedInstances.ToArray());
            for (var k = 0; k < before.Length; k++)
            {
                if (!listed.Contains(k) && !Same(field.Instances.Slice(k, 1), before.AsSpan(k, 1)))
                    Assert.Fail($"Round {round}: instance {k} changed but is not listed.");
            }
        }
        await Assert.That(incremental).IsGreaterThan(20);
    }

    [Test]
    public async Task a_rejected_scene_is_packed_whole_the_next_time()
    {
        var shapes = Scene(300, new Random(7));
        var field = new SdfField();
        field.Set(CollectionsMarshal.AsSpan(shapes));
        var good = shapes[10];
        shapes[10] = good with { Transform = Matrix4x4.CreateScale(1f, 2f, 1f) };
        await Assert.That(() => field.Set(CollectionsMarshal.AsSpan(shapes))).Throws<ArgumentException>();
        await Assert.That(field.Count).IsEqualTo(0);
        shapes[10] = good with { Transform = good.Transform * Matrix4x4.CreateTranslation(0.3f, 0f, 0f) };
        field.Set(CollectionsMarshal.AsSpan(shapes));
        await Assert.That(field.Incremental).IsFalse();
        var fresh = new SdfField();
        fresh.Set(CollectionsMarshal.AsSpan(shapes));
        await Assert.That(Same(field.Shapes, fresh.Shapes)).IsTrue();
    }
}
