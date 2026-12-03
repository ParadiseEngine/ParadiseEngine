namespace Paradise.Rendering.Sdf.Test;

public class SdfMathTests
{
    private const float Tolerance = 1e-5f;

    [Test]
    public async Task primitives_return_exact_distances_at_known_points()
    {
        await Assert.That(SdfMath.Sphere(new Vector3(3f, 0f, 0f), 1f)).IsEqualTo(2f).Within(Tolerance);
        await Assert.That(SdfMath.Sphere(Vector3.Zero, 1f)).IsEqualTo(-1f).Within(Tolerance);

        var half = new Vector3(1f, 2f, 3f);
        await Assert.That(SdfMath.Box(new Vector3(3f, 0f, 0f), half, 0f)).IsEqualTo(2f).Within(Tolerance);
        await Assert.That(SdfMath.Box(new Vector3(4f, 6f, 3f), half, 0f)).IsEqualTo(5f).Within(Tolerance);
        await Assert.That(SdfMath.Box(Vector3.Zero, half, 0f)).IsEqualTo(-1f).Within(Tolerance);
        // Rounding is taken out of the extents: faces stay put while corners recede.
        await Assert.That(SdfMath.Box(new Vector3(3f, 0f, 0f), half, 0.5f)).IsEqualTo(2f).Within(Tolerance);
        await Assert.That(SdfMath.Box(new Vector3(4f, 6f, 3f), half, 0.5f)).IsGreaterThan(5f);

        await Assert.That(SdfMath.Capsule(new Vector3(2f, 0f, 0f), 0.5f, 1f)).IsEqualTo(1.5f).Within(Tolerance);
        await Assert.That(SdfMath.Capsule(new Vector3(0f, 3f, 0f), 0.5f, 1f)).IsEqualTo(1.5f).Within(Tolerance);

        await Assert.That(SdfMath.Cylinder(new Vector3(3f, 0f, 0f), 1f, 2f, 0f)).IsEqualTo(2f).Within(Tolerance);
        await Assert.That(SdfMath.Cylinder(new Vector3(0f, 5f, 0f), 1f, 2f, 0f)).IsEqualTo(3f).Within(Tolerance);
        await Assert.That(SdfMath.Cylinder(new Vector3(4f, 6f, 0f), 1f, 2f, 0f)).IsEqualTo(5f).Within(Tolerance);

        await Assert.That(SdfMath.Torus(new Vector3(2f, 0f, 0f), 2f, 0.5f)).IsEqualTo(-0.5f).Within(Tolerance);
        await Assert.That(SdfMath.Torus(Vector3.Zero, 2f, 0.5f)).IsEqualTo(1.5f).Within(Tolerance);
        await Assert.That(SdfMath.Torus(new Vector3(0f, 3f, 2f), 2f, 0.5f)).IsEqualTo(2.5f).Within(Tolerance);

        await Assert.That(SdfMath.Plane(new Vector3(7f, 2f, -4f))).IsEqualTo(2f).Within(Tolerance);
        await Assert.That(SdfMath.Plane(new Vector3(7f, -2f, -4f))).IsEqualTo(-2f).Within(Tolerance);
    }

    // The kinds added in #475, with parameters that exercise every region of their formulas.
    private static readonly (SdfShapeKind Kind, Vector4 Size)[] s_newKinds =
    [
        (SdfShapeKind.RoundCone, new Vector4(0.5f, 0.2f, 0.6f, 0f)),
        (SdfShapeKind.RoundCone, new Vector4(0.1f, 0.45f, 0.3f, 0f)),
        (SdfShapeKind.RevolvedRectangle, new Vector4(1.2f, 0.3f, 0.2f, 0.05f)),
        (SdfShapeKind.RevolvedRectangle, new Vector4(0.2f, 0.5f, 0.15f, 0.1f)),
    ];

    [Test]
    public async Task round_cones_and_revolved_rectangles_return_exact_distances()
    {
        // Below the bottom sphere, above the top one, and beside the tangent cone.
        await Assert.That(SdfMath.RoundCone(new Vector3(0f, -3f, 0f), 0.5f, 0.25f, 1f)).IsEqualTo(1.5f).Within(Tolerance);
        await Assert.That(SdfMath.RoundCone(new Vector3(0f, 3f, 0f), 0.5f, 0.25f, 1f)).IsEqualTo(1.75f).Within(Tolerance);
        // A washer: inside its section, on the axis facing its inner wall, above it.
        await Assert.That(SdfMath.RevolvedRectangle(new Vector3(2f, 0f, 0f), 2f, 0.5f, 0.25f, 0f)).IsEqualTo(-0.25f).Within(Tolerance);
        await Assert.That(SdfMath.RevolvedRectangle(Vector3.Zero, 2f, 0.5f, 0.25f, 0f)).IsEqualTo(1.5f).Within(Tolerance);
        await Assert.That(SdfMath.RevolvedRectangle(new Vector3(0f, 1f, -2f), 2f, 0.5f, 0.25f, 0f)).IsEqualTo(0.75f).Within(Tolerance);

        // Where they reduce to kinds that exist, they equal them everywhere: equal radii make a
        // capsule, no offset a cylinder, and a corner as wide as the section a torus.
        var random = new Random(475);
        for (var i = 0; i < 2000; i++)
        {
            var p = new Vector3(random.NextSingle() * 6f - 3f, random.NextSingle() * 6f - 3f, random.NextSingle() * 6f - 3f);
            await Assert.That(SdfMath.RoundCone(p, 0.4f, 0.4f, 0.7f)).IsEqualTo(SdfMath.Capsule(p, 0.4f, 0.7f)).Within(Tolerance);
            await Assert.That(SdfMath.RevolvedRectangle(p, 0f, 0.6f, 0.8f, 0.1f)).IsEqualTo(SdfMath.Cylinder(p, 0.6f, 0.8f, 0.1f)).Within(Tolerance);
            await Assert.That(SdfMath.RevolvedRectangle(p, 1.5f, 0.3f, 0.3f, 0.3f)).IsEqualTo(SdfMath.Torus(p, 1.5f, 0.3f)).Within(Tolerance);
        }
    }

    /// <summary>The marcher steps by the value it is given, so a primitive may never report more
    /// than the true distance: it changes no faster than distance does, and the ball it reports
    /// around a point outside holds no point inside.</summary>
    [Test]
    public async Task round_cones_and_revolved_rectangles_never_overestimate()
    {
        var random = new Random(4750);
        Vector3 Point() => new(random.NextSingle() * 4f - 2f, random.NextSingle() * 4f - 2f, random.NextSingle() * 4f - 2f);
        foreach (var (kind, size) in s_newKinds)
        {
            var steepest = 0f;
            for (var i = 0; i < 20000; i++)
            {
                var p = Point();
                var q = p + (Point() * 0.1f);
                var apart = Vector3.Distance(p, q);
                if (apart < 1e-3f) continue;
                steepest = MathF.Max(steepest, MathF.Abs(SdfMath.Primitive(kind, p, size) - SdfMath.Primitive(kind, q, size)) / apart);
            }
            await Assert.That(steepest).IsLessThanOrEqualTo(1.0001f);

            var deepest = 0f;
            for (var i = 0; i < 400; i++)
            {
                var p = Point();
                var reported = SdfMath.Primitive(kind, p, size);
                if (reported < 0.02f) continue;
                for (var j = 0; j < 100; j++)
                {
                    var offset = new Vector3(random.NextSingle() * 2f - 1f, random.NextSingle() * 2f - 1f, random.NextSingle() * 2f - 1f);
                    if (offset.LengthSquared() > 1f) continue;
                    deepest = MathF.Min(deepest, SdfMath.Primitive(kind, p + offset * reported * 0.999f, size));
                }
            }
            await Assert.That(deepest).IsGreaterThanOrEqualTo(-1e-5f);
        }
    }

    [Test]
    public async Task round_cone_and_revolved_rectangle_gradients_match_their_distances()
    {
        var random = new Random(4751);
        foreach (var (kind, size) in s_newKinds)
        {
            var compared = 0;
            var worst = 0f;
            for (var i = 0; i < 4000; i++)
            {
                var p = new Vector3(random.NextSingle() * 4f - 2f, random.NextSingle() * 4f - 2f, random.NextSingle() * 4f - 2f);
                Vector3 Taps(float e) => Vector3.Normalize(new Vector3(
                    SdfMath.Primitive(kind, p + new Vector3(e, 0f, 0f), size) - SdfMath.Primitive(kind, p - new Vector3(e, 0f, 0f), size),
                    SdfMath.Primitive(kind, p + new Vector3(0f, e, 0f), size) - SdfMath.Primitive(kind, p - new Vector3(0f, e, 0f), size),
                    SdfMath.Primitive(kind, p + new Vector3(0f, 0f, e), size) - SdfMath.Primitive(kind, p - new Vector3(0f, 0f, e), size)));
                var fine = Taps(1e-4f);
                // Skip creases, where the taps disagree with themselves.
                if (Vector3.Dot(fine, Taps(1e-3f)) < MathF.Cos(0.25f * MathF.PI / 180f)) continue;
                compared++;
                var dot = Math.Clamp(Vector3.Dot(fine, SdfMath.PrimitiveGradient(kind, p, size)), -1f, 1f);
                worst = MathF.Max(worst, MathF.Acos(dot) * 180f / MathF.PI);
            }
            await Assert.That(compared).IsGreaterThan(3000);
            await Assert.That(worst).IsLessThan(0.5f);
        }
    }

    [Test]
    public async Task hard_operations_are_min_and_max()
    {
        await Assert.That(SdfMath.Combine(SdfOperation.Union, 2f, 1f, 0f, out var weight)).IsEqualTo(1f);
        await Assert.That(weight).IsEqualTo(1f);
        await Assert.That(SdfMath.Combine(SdfOperation.Union, 1f, 2f, 0f, out weight)).IsEqualTo(1f);
        await Assert.That(weight).IsEqualTo(0f);

        // Inside both: carving leaves the outside of the cutter.
        await Assert.That(SdfMath.Combine(SdfOperation.Subtraction, -1f, -0.25f, 0f, out weight)).IsEqualTo(0.25f);
        await Assert.That(weight).IsEqualTo(0f);

        await Assert.That(SdfMath.Combine(SdfOperation.Intersection, -1f, 0.5f, 0f, out weight)).IsEqualTo(0.5f);
        await Assert.That(weight).IsEqualTo(1f);
    }

    [Test]
    public async Task smooth_operations_equal_the_hard_ones_outside_the_blend_radius()
    {
        const float k = 0.5f;
        foreach (var (a, b) in new[] { (1f, 2f), (2f, 1f), (-3f, 0.25f), (0.25f, -3f) })
        {
            await Assert.That(SdfMath.Combine(SdfOperation.Union, a, b, k, out var weight))
                .IsEqualTo(MathF.Min(a, b));
            await Assert.That(weight).IsEqualTo(b < a ? 1f : 0f);
            await Assert.That(SdfMath.Combine(SdfOperation.Intersection, a, b, k, out weight))
                .IsEqualTo(MathF.Max(a, b));
            await Assert.That(weight).IsEqualTo(b > a ? 1f : 0f);
        }
        await Assert.That(SdfMath.Combine(SdfOperation.Subtraction, 1f, 2f, k, out _)).IsEqualTo(1f);
        await Assert.That(SdfMath.Combine(SdfOperation.Subtraction, -2f, -1f, k, out _)).IsEqualTo(1f);
    }

    [Test]
    public async Task smooth_union_rounds_the_seam_and_splits_the_material_evenly()
    {
        var blended = SdfMath.Combine(SdfOperation.Union, 1f, 1f, 0.4f, out var weight);
        // Equal distances sit at the middle of the blend: k/4 below the minimum.
        await Assert.That(blended).IsEqualTo(0.9f).Within(1e-6f);
        await Assert.That(weight).IsEqualTo(0.5f);
        await Assert.That(SdfMath.Combine(SdfOperation.Intersection, 1f, 1f, 0.4f, out _)).IsEqualTo(1.1f).Within(1e-6f);
    }

    [Test]
    public async Task the_first_shape_keeps_its_distance_next_to_the_far_sentinel()
    {
        // Blending against the sentinel would return 0 here wherever the blend is evaluated as
        // a + (b - a) * h, since b vanishes beside 1e9; Metal's compiler rearranges it that way.
        await Assert.That(SdfMath.Combine(SdfOperation.Union, SdfMath.Far, 2.5f, 0.3f, out var weight)).IsEqualTo(2.5f);
        await Assert.That(weight).IsEqualTo(1f);
        // Carving or clipping nothing leaves nothing, and takes none of the shape's material.
        await Assert.That(SdfMath.Combine(SdfOperation.Intersection, SdfMath.Far, 2.5f, 0.3f, out weight)).IsEqualTo(SdfMath.Far);
        await Assert.That(weight).IsEqualTo(0f);
        await Assert.That(SdfMath.Combine(SdfOperation.Subtraction, SdfMath.Far, 2.5f, 0.3f, out weight)).IsEqualTo(SdfMath.Far);
        await Assert.That(weight).IsEqualTo(0f);
    }

    [Test]
    public async Task screen_center_ray_leaves_the_near_plane_along_the_view_direction()
    {
        var eye = new Vector3(1f, 2f, 5f);
        var target = new Vector3(0f, 0.5f, 0f);
        var viewProjection = Matrix4x4.CreateLookAt(eye, target, Vector3.UnitY)
            * Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.5f, 20f);

        var found = SdfMath.TryScreenPointToRay(new Vector2(32f, 32f), new Vector2(64f, 64f), viewProjection,
            out var origin, out var direction, out var length);

        var forward = Vector3.Normalize(target - eye);
        await Assert.That(found).IsTrue();
        await Assert.That(Vector3.Distance(direction, forward)).IsLessThan(1e-4f);
        await Assert.That(Vector3.Distance(origin, eye + forward * 0.5f)).IsLessThan(1e-3f);
        await Assert.That(length).IsEqualTo(19.5f).Within(1e-2f);
        await Assert.That(SdfMath.TryScreenPointToRay(Vector2.Zero, Vector2.Zero, viewProjection, out _, out _, out _)).IsFalse();
    }
}
