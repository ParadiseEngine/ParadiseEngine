namespace Paradise.Rendering.Sdf.Test;

public class SdfFieldTests
{
    private static SdfField Field(params SdfShape[] shapes)
    {
        var field = new SdfField();
        field.Set(shapes);
        return field;
    }

    [Test]
    public async Task an_empty_field_is_far_everywhere()
    {
        var field = new SdfField();
        await Assert.That(field.Count).IsEqualTo(0);
        await Assert.That(field.Distance(new Vector3(1f, 2f, 3f))).IsEqualTo(SdfMath.Far);
        await Assert.That(field.TryRaycast(Vector3.Zero, Vector3.UnitZ, 100f, out _)).IsFalse();
    }

    [Test]
    public async Task rotation_translation_and_uniform_scale_keep_true_distances()
    {
        // A unit cube turned 45° about Y, doubled and moved: its corner reaches 2√2 along X.
        var transform = Matrix4x4.CreateScale(2f) * Matrix4x4.CreateRotationY(MathF.PI / 4f)
            * Matrix4x4.CreateTranslation(10f, 0f, 0f);
        var field = Field(SdfShape.Box(transform, Vector3.One));

        var corner = 2f * MathF.Sqrt(2f);
        await Assert.That(field.Distance(new Vector3(10f + corner + 1.5f, 0f, 0f))).IsEqualTo(1.5f).Within(1e-4f);
        await Assert.That(field.Distance(new Vector3(10f, 5f, 0f))).IsEqualTo(3f).Within(1e-4f);
        await Assert.That(field.Distance(new Vector3(10f, 0f, 0f))).IsEqualTo(-2f).Within(1e-4f);
    }

    [Test]
    public async Task shapes_fold_in_order_so_a_subtraction_carves_only_what_precedes_it()
    {
        var cutter = SdfShape.Sphere(Vector3.Zero, 0.5f) with { Operation = SdfOperation.Subtraction };
        var carved = Field(SdfShape.Sphere(Vector3.Zero, 1f), cutter);
        var refilled = Field(cutter, SdfShape.Sphere(Vector3.Zero, 1f));

        await Assert.That(carved.Distance(Vector3.Zero)).IsEqualTo(0.5f).Within(1e-6f);
        await Assert.That(refilled.Distance(Vector3.Zero)).IsEqualTo(-1f).Within(1e-6f);
    }

    [Test]
    public async Task skipping_distant_unions_never_changes_the_distance()
    {
        var random = new Random(20261114);
        var shapes = new SdfShape[24];
        for (var i = 0; i < shapes.Length; i++)
        {
            var transform = Matrix4x4.CreateScale(0.5f + random.NextSingle())
                * Matrix4x4.CreateFromYawPitchRoll(random.NextSingle() * 6f, random.NextSingle() * 6f, random.NextSingle() * 6f)
                * Matrix4x4.CreateTranslation(Next(random, 8f));
            shapes[i] = new SdfShape
            {
                Kind = (SdfShapeKind)(i % 5),
                Transform = transform,
                Size = new Vector4(0.3f + random.NextSingle(), 0.2f + random.NextSingle() * 0.5f, 0.4f + random.NextSingle(), 0.05f),
                Operation = i % 7 == 6 ? SdfOperation.Subtraction : SdfOperation.Union,
                Smoothness = i % 3 == 0 ? 0f : random.NextSingle() * 0.6f,
            };
        }
        var field = Field(shapes);

        var worst = 0f;
        for (var sample = 0; sample < 4000; sample++)
        {
            var point = Next(random, 12f);
            worst = MathF.Max(worst, MathF.Abs(field.Distance(point) - Unskipped(field, point)));
        }
        await Assert.That(worst).IsEqualTo(0f);
    }

    [Test]
    public async Task material_blends_across_a_smooth_union_and_survives_a_subtraction()
    {
        var red = new SdfMaterial(new Vector3(1f, 0f, 0f), 0.2f, 0f, new Vector3(2f, 0f, 0f));
        var blue = new SdfMaterial(new Vector3(0f, 0f, 1f), 0.8f, 1f);
        var field = Field(
            SdfShape.Sphere(new Vector3(-1f, 0f, 0f), 1f) with { Material = red },
            SdfShape.Sphere(new Vector3(1f, 0f, 0f), 1f) with { Material = blue, Smoothness = 0.5f },
            SdfShape.Sphere(new Vector3(-1f, 1f, 0f), 0.5f) with { Operation = SdfOperation.Subtraction, Material = blue });

        field.Sample(new Vector3(0f, 0.2f, 0f), out var seam);
        await Assert.That(seam.Albedo.X).IsEqualTo(0.5f).Within(1e-5f);
        await Assert.That(seam.Albedo.Z).IsEqualTo(0.5f).Within(1e-5f);
        await Assert.That(seam.Roughness).IsEqualTo(0.5f).Within(1e-5f);
        await Assert.That(seam.Metallic).IsEqualTo(0.5f).Within(1e-5f);
        await Assert.That(seam.Emissive.X).IsEqualTo(1f).Within(1e-5f);

        // The carved wall shows the base material, not the cutter's.
        var distance = field.Sample(new Vector3(-1f, 0.5f, 0f), out var carved);
        await Assert.That(distance).IsEqualTo(0f).Within(1e-5f);
        await Assert.That(carved.Albedo).IsEqualTo(red.Albedo);
    }

    [Test]
    public async Task raycast_and_normal_find_the_surface()
    {
        var field = Field(SdfShape.Sphere(new Vector3(0f, 0f, -5f), 1f));

        var hit = field.TryRaycast(Vector3.Zero, -Vector3.UnitZ, 100f, out var distance);
        await Assert.That(hit).IsTrue();
        await Assert.That(distance).IsEqualTo(4f).Within(0.006f);
        var normal = field.Normal(new Vector3(0f, 0f, -4f));
        await Assert.That(Vector3.Distance(normal, Vector3.UnitZ)).IsLessThan(1e-3f);

        await Assert.That(field.TryRaycast(Vector3.Zero, Vector3.UnitZ, 100f, out _)).IsFalse();
        await Assert.That(field.TryRaycast(Vector3.Zero, -Vector3.UnitZ, 3f, out _)).IsFalse();
        // Grazing rays creep; a budget too small to arrive is a miss, not a false hit.
        await Assert.That(field.TryRaycast(new Vector3(0.999f, 0f, 0f), -Vector3.UnitZ, 100f, out _, maxSteps: 2)).IsFalse();
    }

    [Test]
    public async Task sizes_are_sanitized_into_what_the_shader_evaluates()
    {
        var field = Field(
            SdfShape.Box(Matrix4x4.Identity, new Vector3(1f, 2f, 3f), cornerRadius: 9f),
            SdfShape.Sphere(Vector3.Zero, -4f),
            SdfShape.Plane(2f) with { Size = new Vector4(5f) },
            SdfShape.RevolvedRectangle(Matrix4x4.Identity, 1f, 0.3f, 0.2f, cornerRadius: 9f),
            SdfShape.RoundCone(Matrix4x4.Identity, 0.4f, 0.1f, 0.5f) with { Size = new Vector4(0.4f, 0.1f, 0.5f, 7f) });

        await Assert.That(field.Shapes[0].Size.W).IsEqualTo(1f);
        await Assert.That(field.Shapes[1].Size.X).IsEqualTo(0f);
        await Assert.That(field.Shapes[2].Size).IsEqualTo(Vector4.Zero);
        // A corner fits the section; a round cone has no fourth parameter.
        await Assert.That(field.Shapes[3].Size).IsEqualTo(new Vector4(1f, 0.3f, 0.2f, 0.2f));
        await Assert.That(field.Shapes[4].Size).IsEqualTo(new Vector4(0.4f, 0.1f, 0.5f, 0f));
        await Assert.That(field.Shapes[0].Params).IsEqualTo(new Vector4(1f, 0f, 0f, 1f));
    }

    [Test]
    public async Task ray_margins_carry_the_largest_blend_from_each_shape_onward()
    {
        var field = Field(
            SdfShape.Sphere(Vector3.Zero, 1f),
            SdfShape.Box(Matrix4x4.Identity, Vector3.One) with { Smoothness = 0.2f },
            SdfShape.Sphere(Vector3.Zero, 3f) with { Operation = SdfOperation.Intersection, Smoothness = 0.1f },
            SdfShape.Capsule(Matrix4x4.Identity, 0.5f, 1f),
            SdfShape.Plane());

        // A blend reaches back to everything before it: the hard first sphere is still within the
        // box's blend, while nothing after the intersection blends more than the intersection does.
        await Assert.That(field.Shapes[0].Cull.X).IsEqualTo(0.5f).Within(1e-6f);
        await Assert.That(field.Shapes[1].Cull.X).IsEqualTo(0.5f).Within(1e-6f);
        await Assert.That(field.Shapes[2].Cull.X).IsEqualTo(0.25f).Within(1e-6f);
        await Assert.That(field.Shapes[3].Cull.X).IsEqualTo(0f);
        await Assert.That(field.Shapes[4].Cull.X).IsEqualTo(0f);
        // Only the intersection must reach every ray: it removes whatever lies outside it.
        await Assert.That(field.Shapes[2].Cull.Y).IsEqualTo(1f);
        await Assert.That(field.Shapes[0].Cull.Y + field.Shapes[1].Cull.Y + field.Shapes[3].Cull.Y + field.Shapes[4].Cull.Y).IsEqualTo(0f);
    }

    [Test]
    public async Task a_field_set_again_packs_as_a_new_one_does()
    {
        // A field of widely blending shapes, then ground planes that blend only with each other: the
        // second has nothing bounded to bin, and must not take margins from the first's shapes.
        var blobs = Enumerable.Range(0, 200).Select(i => SdfShape.Sphere(new Vector3(i % 20, 0.5f, i / 20), 0.4f) with { Smoothness = 1.5f }).ToArray();
        var grounds = new[] { SdfShape.Plane() with { Smoothness = 0.1f }, SdfShape.Plane(0.5f) with { Smoothness = 0.2f } };
        var reused = new SdfField();
        reused.Set(blobs);
        reused.Set(grounds);
        var fresh = Field(grounds);
        await Assert.That(reused.Count).IsEqualTo(2);
        for (var i = 0; i < 2; i++) await Assert.That(reused.Shapes[i].Cull).IsEqualTo(fresh.Shapes[i].Cull);
        await Assert.That(reused.Shapes[0].Cull.X).IsEqualTo(SdfField.RayMarginPerBlend * 0.2f).Within(1e-6f);

        // And a blending plane before bounded blends still reaches the widest of them.
        var mixed = Field(SdfShape.Plane() with { Smoothness = 0.1f }, blobs[0] with { Smoothness = 0.3f }, blobs[150] with { Smoothness = 0.7f }, blobs[3] with { Smoothness = 0f });
        await Assert.That(mixed.Shapes[0].Cull.X).IsEqualTo(SdfField.RayMarginPerBlend * 0.7f).Within(1e-6f);
    }

    [Test]
    public async Task the_folded_gradient_matches_the_tapped_normal_on_every_primitive_and_operation()
    {
        // Every kind, turned and scaled, under every operation, blended and then hard. Where the
        // taps agree with themselves at two spacings the surface is smooth there, and the closed
        // form must agree with them; on edges and creases they disagree with each other.
        var blended = TestFrame.ParityScene().Shapes;
        var hard = blended.Select(shape => shape with { Smoothness = 0f }).ToList();
        var random = new Random(476);
        var compared = 0;
        var worst = 0f;
        foreach (var shapes in new[] { blended, hard })
        {
            var field = Field([.. shapes]);
            for (var ray = 0; ray < 4000; ray++)
            {
                var origin = Vector3.Normalize(Next(random, 2f) + new Vector3(0f, 1.2f, 0f)) * 6f;
                var target = new Vector3((random.NextSingle() - 0.5f) * 4f, random.NextSingle() * 1.6f, (random.NextSingle() - 0.5f) * 4f);
                var direction = Vector3.Normalize(target - origin);
                if (!field.TryRaycast(origin, direction, 20f, out var distance, 512, 1e-6f)) continue;
                var point = origin + direction * distance;
                var fine = field.Normal(point, 1e-4f);
                if (Vector3.Dot(fine, field.Normal(point, 1e-3f)) < MathF.Cos(0.5f * MathF.PI / 180f)) continue;
                compared++;
                worst = MathF.Max(worst, MathF.Acos(Math.Clamp(Vector3.Dot(fine, field.Gradient(point)), -1f, 1f)) * 180f / MathF.PI);
            }
        }

        await Assert.That(compared).IsGreaterThan(3000);
        await Assert.That(worst).IsLessThan(1f);
    }

    [Test]
    public async Task ray_margins_follow_only_the_blends_that_can_reach_a_shape()
    {
        var field = Field(
            SdfShape.Sphere(Vector3.Zero, 0.5f),
            SdfShape.Sphere(new Vector3(2f, 0f, 0f), 0.5f) with { Smoothness = 0.4f },
            SdfShape.Sphere(new Vector3(4.5f, 0f, 0f), 0.5f) with { Smoothness = 1f },
            SdfShape.Sphere(new Vector3(20f, 0f, 0f), 0.5f),
            SdfShape.Plane() with { Smoothness = 0.3f });

        // The first sphere is within the second's margin, and the second within the third's, so
        // the third's blend reaches the first through the second. The fourth is out of everything's
        // reach but the plane's, which is unbounded.
        await Assert.That(field.Shapes[0].Cull.X).IsEqualTo(2.5f).Within(1e-6f);
        await Assert.That(field.Shapes[1].Cull.X).IsEqualTo(2.5f).Within(1e-6f);
        await Assert.That(field.Shapes[2].Cull.X).IsEqualTo(2.5f).Within(1e-6f);
        await Assert.That(field.Shapes[3].Cull.X).IsEqualTo(0.75f).Within(1e-6f);
        await Assert.That(field.Shapes[4].Cull.X).IsEqualTo(0.75f).Within(1e-6f);

        // Without the plane, and with the bridge moved away, the first sphere keeps no margin.
        field.Set([
            SdfShape.Sphere(Vector3.Zero, 0.5f),
            SdfShape.Sphere(new Vector3(0f, 0f, 9f), 0.5f) with { Smoothness = 0.4f },
            SdfShape.Sphere(new Vector3(4.5f, 0f, 0f), 0.5f) with { Smoothness = 1f },
        ]);
        await Assert.That(field.Shapes[0].Cull.X).IsEqualTo(0f);
        await Assert.That(field.Shapes[1].Cull.X).IsEqualTo(1f).Within(1e-6f);

        // A hard shape is reached by the blend beside it but carries it no further, and neither
        // does a hard plane.
        field.Set([
            SdfShape.Sphere(Vector3.Zero, 0.5f),
            SdfShape.Plane(-5f),
            SdfShape.Sphere(new Vector3(2f, 0f, 0f), 0.5f),
            SdfShape.Sphere(new Vector3(4.5f, 0f, 0f), 0.5f) with { Smoothness = 1f },
        ]);
        await Assert.That(field.Shapes[0].Cull.X).IsEqualTo(0f);
        await Assert.That(field.Shapes[1].Cull.X).IsEqualTo(2.5f).Within(1e-6f);
        await Assert.That(field.Shapes[2].Cull.X).IsEqualTo(2.5f).Within(1e-6f);
    }

    [Test]
    public async Task shapes_a_ray_stays_a_margin_from_do_not_move_what_it_hits()
    {
        // The renderer leaves a shape out of a ray that stays farther than Cull.X from its bounds.
        // Blends make that inexact in principle: a chain of them can carry a far shape's pull to a
        // surface. Clusters of heavily blended spheres are the worst case, traced here in double
        // precision so that marching noise cannot hide or fake a difference.
        var result = MarginStress(new Random(7), random =>
        {
            var blend = new[] { 0.2f, 0.6f, 1f }[random.Next(3)];
            var shapes = new SdfShape[random.Next(3, 10)];
            for (var i = 0; i < shapes.Length; i++)
            {
                shapes[i] = SdfShape.Sphere(Next(random, 3.2f), 0.25f + 0.45f * random.NextSingle()) with
                {
                    Smoothness = random.NextSingle() < 0.8f ? blend : 0f,
                };
            }
            return shapes;
        });

        // The test must be leaving shapes out, or it shows nothing.
        await Assert.That(result.LeftOut).IsGreaterThan(result.Rays);
        await Assert.That(result.Changed).IsEqualTo(0);
        // Under the renderer's default hit threshold at any distance.
        await Assert.That(result.Worst).IsLessThan(1e-3);
    }

    [Test]
    public async Task hard_shapes_out_of_reach_of_a_later_wide_blend_do_not_move_what_it_hits()
    {
        // Hard and lightly blended shapes, then widely blended ones some way off, and sometimes a
        // chain of spheres, most of them blended, reaching from one group toward the other: the
        // margins follow only the blends that reach a shape, and leaving out what they do not
        // reach changes no hit.
        var result = MarginStress(new Random(469), random =>
        {
            var shapes = new List<SdfShape>();
            for (var i = random.Next(3, 7); i > 0; i--)
            {
                shapes.Add(SdfShape.Sphere(Next(random, 3.2f), 0.25f + 0.45f * random.NextSingle()) with
                {
                    Smoothness = random.NextSingle() < 0.3f ? 0.15f : 0f,
                });
            }
            var away = Vector3.Normalize(Next(random, 2f) + new Vector3(0.01f, 0f, 0f)) * (4.5f + 3f * random.NextSingle());
            var links = random.Next(3);
            for (var i = 1; i <= links; i++)
            {
                shapes.Add(SdfShape.Sphere(away * (i / (links + 1f)) + Next(random, 0.6f), 0.3f + 0.3f * random.NextSingle()) with
                {
                    Smoothness = random.NextSingle() < 0.7f ? 0.6f : 0f,
                });
            }
            for (var i = random.Next(1, 3); i > 0; i--)
                shapes.Add(SdfShape.Sphere(away + Next(random, 1.5f), 0.4f + 0.4f * random.NextSingle()) with { Smoothness = 1f });
            return [.. shapes];
        });

        await Assert.That(result.LeftOut).IsGreaterThan(result.Rays);
        await Assert.That(result.Changed).IsEqualTo(0);
        await Assert.That(result.Worst).IsLessThan(1e-3);
    }

    private readonly record struct MarginResult(int Rays, int LeftOut, int Changed, double Worst);

    /// <summary>Traces 40 rays through each of 200 scenes, once with every shape and once without
    /// those each ray stays a margin from, and compares the first surfaces.</summary>
    private static MarginResult MarginStress(Random random, Func<Random, SdfShape[]> scene)
    {
        var rays = 0;
        var leftOut = 0;
        var changed = 0;
        var worst = 0.0;
        for (var s = 0; s < 200; s++)
        {
            var shapes = scene(random);
            var field = Field(shapes);
            var all = new bool[shapes.Length];
            Array.Fill(all, true);
            var selected = new bool[shapes.Length];
            for (var ray = 0; ray < 40; ray++)
            {
                var origin = new Vector3((random.NextSingle() - 0.5f) * 12f, (random.NextSingle() - 0.5f) * 12f, -8f);
                var direction = Vector3.Normalize(Next(random, 4.4f) - origin);
                for (var i = 0; i < shapes.Length; i++)
                {
                    var bounds = field.Shapes[i].Bounds;
                    var toCenter = new Vector3(bounds.X, bounds.Y, bounds.Z) - origin;
                    var along = Math.Clamp(Vector3.Dot(toCenter, direction), 0f, 40f);
                    selected[i] = (toCenter - direction * along).Length() - bounds.W < field.Shapes[i].Cull.X;
                    if (!selected[i]) leftOut++;
                }
                var full = FirstSurface(field, origin, direction, all);
                var culled = FirstSurface(field, origin, direction, selected);
                rays++;
                if (double.IsNaN(full) != double.IsNaN(culled)) changed++;
                else if (!double.IsNaN(full)) worst = Math.Max(worst, Math.Abs(full - culled));
            }
        }
        return new MarginResult(rays, leftOut, changed, worst);
    }

    /// <summary>Distance along a ray to the first surface of the chosen spheres' fold, or NaN.</summary>
    private static double FirstSurface(SdfField field, Vector3 origin, Vector3 direction, bool[] include)
    {
        var t = 0.0;
        for (var step = 0; step < 4000 && t < 40.0; step++)
        {
            var distance = 1e9;
            for (var i = 0; i < include.Length; i++)
            {
                if (!include[i]) continue;
                var shape = field.Shapes[i];
                var x = origin.X + direction.X * t - shape.Bounds.X;
                var y = origin.Y + direction.Y * t - shape.Bounds.Y;
                var z = origin.Z + direction.Z * t - shape.Bounds.Z;
                var sphere = Math.Sqrt(x * x + y * y + z * z) - (double)shape.Size.X;
                double k = shape.Params.Z;
                if (k <= 0.0)
                {
                    distance = Math.Min(distance, sphere);
                    continue;
                }
                var h = Math.Clamp(0.5 + 0.5 * (distance - sphere) / k, 0.0, 1.0);
                distance = distance * (1.0 - h) + sphere * h - k * h * (1.0 - h);
            }
            if (distance < 1e-7) return t;
            t += distance;
        }
        return double.NaN;
    }

    [Test]
    public async Task transforms_that_break_the_distance_are_rejected_and_empty_the_field()
    {
        var field = Field(SdfShape.Sphere(Vector3.Zero, 1f));
        var shear = Matrix4x4.Identity;
        shear.M21 = 0.5f;
        var invalid = new[]
        {
            Matrix4x4.CreateScale(1f, 2f, 1f),
            shear,
            Matrix4x4.CreateScale(0f),
            Matrix4x4.CreateTranslation(float.NaN, 0f, 0f),
            Matrix4x4.CreatePerspectiveFieldOfView(1f, 1f, 0.1f, 10f),
        };
        foreach (var transform in invalid)
        {
            var shapes = new[] { SdfShape.Sphere(Vector3.Zero, 1f), SdfShape.Box(transform, Vector3.One) };
            await Assert.That(() => field.Set(shapes)).Throws<ArgumentException>();
            await Assert.That(field.Count).IsEqualTo(0);
        }
        await Assert.That(() => field.Set([SdfShape.Sphere(Vector3.Zero, float.PositiveInfinity)])).Throws<ArgumentException>();
        // One sphere of a round cone inside the other leaves no tangent cone to join them.
        await Assert.That(() => field.Set([SdfShape.RoundCone(Matrix4x4.Identity, 1f, 0.2f, 0.3f)])).Throws<ArgumentException>();

        // A mirrored shape is still a similarity: distances hold.
        field.Set([SdfShape.Box(Matrix4x4.CreateScale(-1f, 1f, 1f), Vector3.One)]);
        await Assert.That(field.Count).IsEqualTo(1);
    }

    private static Vector3 Next(Random random, float extent) => new(
        (random.NextSingle() - 0.5f) * extent, (random.NextSingle() - 0.5f) * extent, (random.NextSingle() - 0.5f) * extent);

    /// <summary>The fold with every shape evaluated: what the bounds test must not change.</summary>
    private static float Unskipped(SdfField field, Vector3 point)
    {
        var distance = SdfMath.Far;
        foreach (ref readonly var shape in field.Shapes)
        {
            var local = Vector3.Transform(point, shape.WorldToLocal);
            var primitive = SdfMath.Primitive((SdfShapeKind)shape.Params.X, local, shape.Size) * shape.Params.W;
            distance = SdfMath.Combine((SdfOperation)shape.Params.Y, distance, primitive, shape.Params.Z, out _);
        }
        return distance;
    }
}
