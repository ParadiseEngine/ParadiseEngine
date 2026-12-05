namespace Paradise.Rendering.Sdf.Test;

/// <summary>The bounding hierarchy rays walk to select shapes (sdfSelectCandidates), checked on
/// the CPU: the walk here is the shader's, step for step.</summary>
public class SdfHierarchyTests
{
    /// <summary>The shapes the shader's list test keeps for a ray: every one whose bounds, grown by
    /// its margin, come within pad + slope · t of the ray.</summary>
    private static List<int> ByList(SdfField field, Vector3 origin, Vector3 direction, float reach, float pad, float slope)
    {
        var narrow = slope < 1f ? MathF.Sqrt(1f - slope * slope) : 0f;
        var kept = new List<int>();
        var shapes = field.Shapes;
        for (var i = 0; i < shapes.Length; i++)
        {
            if (!Misses(shapes[i].Bounds, shapes[i].Cull, origin, direction, reach, pad, slope, narrow)) kept.Add(i);
        }
        return kept;
    }

    /// <summary>The same through the hierarchy, as the shader walks it.</summary>
    private static List<int> ByHierarchy(SdfField field, Vector3 origin, Vector3 direction, float reach, float pad, float slope,
        out int visits)
    {
        var narrow = slope < 1f ? MathF.Sqrt(1f - slope * slope) : 0f;
        var nodes = field.Hierarchy;
        var shapes = field.Shapes;
        var kept = new List<int>();
        var node = shapes.Length > 0 ? 0 : -1;
        visits = 0;
        for (; visits < 2 * shapes.Length && node >= 0; visits++)
        {
            var sphere = nodes[node].Sphere;
            var link = nodes[node].Link;
            if (link.Shape < 0)
            {
                var (along, away) = Approach(sphere, origin, direction, reach);
                node = away * narrow - slope * along - pad >= sphere.W * (1f + slope) ? link.Next : node + 1;
                continue;
            }
            node = link.Next;
            if (!Misses(sphere, shapes[link.Shape].Cull, origin, direction, reach, pad, slope, narrow)) kept.Add(link.Shape);
        }
        kept.Sort();
        return kept;
    }

    private static (float Along, float Away) Approach(Vector4 sphere, Vector3 origin, Vector3 direction, float reach)
    {
        var toCenter = new Vector3(sphere.X, sphere.Y, sphere.Z) - origin;
        var along = Math.Clamp(Vector3.Dot(toCenter, direction), 0f, reach);
        return (along, (toCenter - direction * along).Length());
    }

    private static bool Misses(Vector4 bounds, Vector4 cull, Vector3 origin, Vector3 direction, float reach, float pad, float slope, float narrow)
    {
        var (along, away) = Approach(bounds, origin, direction, reach);
        return cull.Y < 0.5f && away * narrow - bounds.W >= cull.X + pad + slope * along;
    }

    /// <summary>Shapes of every kind and operation, some blended, with planes and an intersection,
    /// scattered over a square the size of the benchmark's thousand-shape field.</summary>
    private static SdfField Scattered(int count, int seed)
    {
        var random = new Random(seed);
        var shapes = new List<SdfShape> { SdfShape.Plane() };
        var side = MathF.Sqrt(count) * 1.3f;
        for (var i = 1; i < count; i++)
        {
            var at = new Vector3(((float)random.NextDouble() - 0.5f) * side, (float)random.NextDouble() * 2f, ((float)random.NextDouble() - 0.5f) * side);
            var turn = Matrix4x4.CreateRotationY((float)random.NextDouble() * MathF.Tau) * Matrix4x4.CreateTranslation(at);
            var size = 0.1f + 0.5f * (float)random.NextDouble();
            var shape = (i % 6) switch
            {
                0 => SdfShape.Sphere(at, size),
                1 => SdfShape.Box(turn, new Vector3(size, size * 0.5f, size * 2f)),
                2 => SdfShape.Capsule(turn, size * 0.3f, size * 3f),
                3 => SdfShape.Cylinder(turn, size, size * 0.5f),
                4 => SdfShape.Torus(turn, size, size * 0.2f),
                _ => SdfShape.RoundCone(turn, size, size * 0.4f, size * 2f),
            };
            if (i % 5 == 0) shape = shape with { Smoothness = 0.3f * (float)random.NextDouble() };
            if (i % 17 == 0) shape = shape with { Operation = SdfOperation.Subtraction };
            shapes.Add(shape);
        }
        // A wall plane and a clipping intersection, which every ray keeps.
        shapes.Add(new SdfShape { Kind = SdfShapeKind.Plane, Transform = Matrix4x4.CreateRotationZ(MathF.PI / 2f) * Matrix4x4.CreateTranslation(side, 0f, 0f) });
        shapes.Add(SdfShape.Sphere(Vector3.Zero, side * 2f) with { Operation = SdfOperation.Intersection });
        var field = new SdfField();
        field.Set(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(shapes));
        field.BuildHierarchy();
        return field;
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(300)]
    [Arguments(2000)]
    public async Task the_walk_selects_exactly_the_shapes_the_list_does(int count)
    {
        var field = Scattered(count, count);
        await Assert.That(field.HierarchyCount).IsLessThanOrEqualTo(2 * field.Count - 1);
        var random = new Random(469);
        var side = MathF.Sqrt(count) * 1.3f;
        long visits = 0;
        var narrowRays = 0;
        const int Rays = 2000;
        for (var ray = 0; ray < Rays; ray++)
        {
            var origin = new Vector3(((float)random.NextDouble() - 0.5f) * side * 1.5f, 0.2f + 4f * (float)random.NextDouble(), ((float)random.NextDouble() - 0.5f) * side * 1.5f);
            var direction = Vector3.Normalize(new Vector3((float)random.NextDouble() - 0.5f, (float)random.NextDouble() - 0.7f, (float)random.NextDouble() - 0.5f));
            // Eye rays, shadow cones, probe lookups that reach nowhere, and cones too wide to narrow.
            var reach = ray % 7 == 0 ? 0f : side * (float)random.NextDouble();
            var pad = ray % 3 == 0 ? 0.3f * (float)random.NextDouble() : 1e-3f;
            var slope = (ray % 4) switch { 0 => 0f, 1 => 1f / 16f, 2 => 0.5f * (float)random.NextDouble(), _ => 1.2f };

            var expected = ByList(field, origin, direction, reach, pad, slope);
            var walked = ByHierarchy(field, origin, direction, reach, pad, slope, out var visited);
            // The cost that matters: eye rays and shadow cones, the rays every pixel casts.
            if (slope <= 1f / 16f && reach > 0f)
            {
                visits += visited;
                narrowRays++;
            }
            if (!walked.SequenceEqual(expected))
                Assert.Fail($"Ray {ray}: the list keeps [{string.Join(",", expected)}], the walk [{string.Join(",", walked)}].");
        }
        await Assert.That(visits).IsGreaterThan(0L);
        // Past a few hundred shapes the walk is what makes the hierarchy worth having.
        if (count >= 2000) await Assert.That(visits / narrowRays).IsLessThan(field.Count / 4);
    }

    [Test]
    [Arguments(40, false)]
    [Arguments(1500, false)]
    [Arguments(600, true)]
    // Past SdfField's parallel packing: the reaches found in rounds on every thread.
    [Arguments(3000, false)]
    [Arguments(2500, true)]
    public async Task margins_found_through_the_grid_are_those_the_whole_list_gives(int count, bool withGiant)
    {
        var random = new Random(count);
        var side = MathF.Sqrt(count) * 1.2f;
        var shapes = new List<SdfShape> { SdfShape.Plane() with { Smoothness = 0.15f } };
        for (var i = 1; i < count; i++)
        {
            var at = new Vector3(((float)random.NextDouble() - 0.5f) * side, (float)random.NextDouble(), ((float)random.NextDouble() - 0.5f) * side);
            var shape = SdfShape.Sphere(at, 0.1f + 0.4f * (float)random.NextDouble());
            // Blends of every size, so chains form and some reach far.
            if (i % 3 != 0) shape = shape with { Smoothness = 0.6f * (float)random.NextDouble() * (float)random.NextDouble() };
            shapes.Add(shape);
        }
        if (withGiant) shapes.Insert(count / 2, SdfShape.Box(Matrix4x4.CreateTranslation(0f, -3f, 0f), new Vector3(side, 1f, side)) with { Smoothness = 0.4f });
        shapes.Add(SdfShape.Plane(-2f) with { Smoothness = 0.05f });
        var field = new SdfField();
        field.Set(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(shapes));

        // The rule as the whole list states it: the largest blend radius among a shape's own and
        // those of later blending shapes within 2.5 of it plus both their bounds.
        var packed = field.Shapes.ToArray();
        var reach = new float[packed.Length];
        for (var i = packed.Length - 1; i >= 0; i--)
        {
            var center = new Vector3(packed[i].Bounds.X, packed[i].Bounds.Y, packed[i].Bounds.Z);
            reach[i] = packed[i].Params.Z;
            for (var later = i + 1; later < packed.Length; later++)
            {
                var carried = packed[later].Params.Z > 0f ? reach[later] : 0f;
                if (carried <= reach[i]) continue;
                var within = 2.5f * carried + packed[i].Bounds.W + packed[later].Bounds.W;
                var to = new Vector3(packed[later].Bounds.X, packed[later].Bounds.Y, packed[later].Bounds.Z) - center;
                if (to.LengthSquared() <= within * within) reach[i] = carried;
            }
            if (packed[i].Cull.X != 2.5f * reach[i])
                Assert.Fail($"Shape {i}: margin {packed[i].Cull.X}, the whole list gives {2.5f * reach[i]}.");
        }
        await Assert.That(reach.Count(value => value > 0f)).IsGreaterThan(packed.Length / 2);
    }

    [Test]
    public async Task a_field_without_bounded_shapes_has_only_leaves_before_the_tree()
    {
        var field = new SdfField();
        field.Set([SdfShape.Plane(), SdfShape.Plane(2f) with { Operation = SdfOperation.Subtraction }]);
        field.BuildHierarchy();
        await Assert.That(field.HierarchyCount).IsEqualTo(2);
        await Assert.That(field.Hierarchy[0].Link.Shape).IsEqualTo(0);
        await Assert.That(field.Hierarchy[0].Link.Next).IsEqualTo(1);
        await Assert.That(field.Hierarchy[1].Link.Shape).IsEqualTo(1);
        await Assert.That(field.Hierarchy[1].Link.Next).IsEqualTo(-1);

        field.Set([]);
        field.BuildHierarchy();
        await Assert.That(field.HierarchyCount).IsEqualTo(0);
    }
}
