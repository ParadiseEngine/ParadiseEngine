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
    /// blending planes first, in the middle and last.</summary>
    private static List<SdfShape> Scene(int count, Random random)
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
        shapes.Insert(count / 2, SdfShape.Plane(-1.5f) with { Smoothness = 0.05f });
        shapes.Insert(2 * count / 3, SdfShape.Sphere(Vector3.Zero, side) with { Operation = SdfOperation.Intersection, Smoothness = 0.1f });
        shapes.Add(SdfShape.Plane(-2f) with { Smoothness = 0.08f });
        return shapes;
    }

    private static bool Same<T>(ReadOnlySpan<T> a, ReadOnlySpan<T> b) where T : unmanaged =>
        MemoryMarshal.AsBytes(a).SequenceEqual(MemoryMarshal.AsBytes(b));

    [Test]
    [Arguments(300)]
    [Arguments(4000)]
    public async Task moving_some_shapes_packs_what_a_new_field_packs(int count)
    {
        var random = new Random(count);
        var shapes = Scene(count, random);
        var side = MathF.Sqrt(count) * 1.1f;
        var field = new SdfField();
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
