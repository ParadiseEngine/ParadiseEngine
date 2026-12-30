using System.Runtime.InteropServices;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Sdf.Test;

/// <summary>Renders through a real WebGPU device and compares pixels with the CPU field and
/// with hand-computed shading; skipped where no adapter exists.</summary>
/// <remarks>Not in parallel: a software adapter traces every pixel on CPU threads, and frames
/// competing for them outlast the backend's readback wait.</remarks>
[NotInParallel]
public class SdfRendererGpuTests
{
    private const uint Size = 96;
    private const int Center = (int)Size / 2;

    /// <summary>Looks down at 45° so the ground through the view center is the world origin and
    /// world X maps linearly onto the image: pixel x = (X / 3 · ½ + ½) · Size.</summary>
    private static SdfCamera GroundCamera() => TestFrame.Orthographic(new Vector3(0f, 6f, 6f), Vector3.Zero, 6f);

    private static int GroundPixel(float worldX) => (int)((worldX / 3f * 0.5f + 0.5f) * Size);

    private static SdfMaterial Matte(float albedo) => new(new Vector3(albedo), 1f);

    /// <summary>The displayed color the CPU field predicts through a screen point of an
    /// emission-only scene.</summary>
    private static (int R, int G, int B) Expected(SdfField field, SdfScene scene, Vector2 screen, out bool hit)
    {
        hit = TestFrame.TryCpuHit(field, scene, Size, screen, out var point);
        if (!hit) return TestFrame.Encode(TestFrame.SkyBlue);
        field.Sample(point, out var material);
        return TestFrame.Encode(material.Emissive);
    }

    /// <summary>How a rendered emission-only frame compares with the CPU field, pixel by pixel.</summary>
    /// <param name="Hits">Pixels the CPU field says show a surface.</param>
    /// <param name="Interior">Pixels whose CPU answer holds across their interior: no silhouette
    /// or hard seam passes through them.</param>
    /// <param name="Mismatches">Pixels the GPU drew differently.</param>
    /// <param name="InteriorMismatches">Mismatches no rounding difference between float pipelines excuses.</param>
    private readonly record struct Agreement(int Total, int Hits, int Interior, int Mismatches, int InteriorMismatches);

    /// <summary>What the CPU field predicts of one pixel.</summary>
    /// <param name="Stable">The color holds across the pixel's interior (<see cref="TestFrame.Interior"/>).</param>
    private readonly record struct CpuPixel((int R, int G, int B) Color, bool Hit, bool Stable);

    /// <summary>The CPU field's prediction of every pixel of an emission-only scene.</summary>
    /// <remarks>Five rays a pixel, each folding every shape at every step: seconds for a grid scene, so a test that
    /// compares several frames of one scene makes its image once.</remarks>
    private static CpuPixel[] CpuImage(SdfScene scene)
    {
        var field = new SdfField();
        field.Set(scene);
        var image = new CpuPixel[Size * Size];
        Parallel.For(0, (int)Size, y =>
        {
            for (var x = 0; x < Size; x++)
            {
                var center = TestFrame.PixelCenter(x, y);
                var expected = Expected(field, scene, center, out var hit);
                var stable = true;
                foreach (var offset in TestFrame.Interior)
                    stable &= TestFrame.Near(Expected(field, scene, center + offset, out _), expected, 6);
                image[y * (int)Size + x] = new CpuPixel(expected, hit, stable);
            }
        });
        return image;
    }

    private static Agreement CompareWithCpuField(byte[] pixels, SdfScene scene) => CompareWithCpuField(pixels, CpuImage(scene));

    private static Agreement CompareWithCpuField(byte[] pixels, CpuPixel[] image)
    {
        var hits = 0;
        var interior = 0;
        var mismatches = 0;
        var interiorMismatches = 0;
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var (expected, hit, stable) = image[y * (int)Size + x];
                if (hit) hits++;
                if (stable) interior++;
                if (TestFrame.Near(TestFrame.Pixel(pixels, Size, x, y), expected, 12)) continue;
                mismatches++;
                if (stable) interiorMismatches++;
            }
        }
        return new Agreement((int)(Size * Size), hits, interior, mismatches, interiorMismatches);
    }

    /// <summary>Switches under which every pixel marches its own shadows, as the grid's programs
    /// always do: for comparing scenes the grid serves with those it does not, which the shadow
    /// mask (SdfShadowMaskFeature) would otherwise shade from half-resolution texels.</summary>
    private static FeatureSwitches OwnShadows() => new(FeatureOverrides.Parse("-" + SdfFeatures.ShadowMask.Id));

    [Test]
    public async Task traced_pixels_match_the_cpu_field_in_coverage_and_material()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        var scene = TestFrame.ParityScene();

        var agreement = CompareWithCpuField(TestFrame.Render(backend, renderer, scene), scene);

        // Both classes must be well populated, or agreement would say nothing.
        await Assert.That(agreement.Hits).IsGreaterThan(agreement.Total / 4);
        await Assert.That(agreement.Total - agreement.Hits).IsGreaterThan(agreement.Total / 20);
        await Assert.That(agreement.Interior).IsGreaterThan(agreement.Total * 3 / 4);
        // Away from silhouettes and hard seams the two pipelines may not disagree at all; on
        // them, a pixel may land either way.
        await Assert.That(agreement.InteriorMismatches).IsEqualTo(0);
        await Assert.That(agreement.Mismatches).IsLessThan(agreement.Total / 100);
        await Assert.That(renderer.Pipeline.Find<SdfSceneFeature>()!.ShapeCount).IsEqualTo(scene.Shapes.Count);
    }

    [Test]
    public async Task through_the_grid_traced_pixels_still_match_the_cpu_field()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        var scene = TestFrame.WithFarShapes(TestFrame.ParityScene());

        var agreement = CompareWithCpuField(TestFrame.Render(backend, renderer, scene), scene);

        await Assert.That(renderer.Pipeline.Find<SdfSceneFeature>()!.UsedGrid).IsTrue();
        await Assert.That(agreement.Hits).IsGreaterThan(agreement.Total / 4);
        await Assert.That(agreement.InteriorMismatches).IsEqualTo(0);
        await Assert.That(agreement.Mismatches).IsLessThan(agreement.Total / 100);
    }

    [Test]
    public async Task the_cone_prepass_runs_for_grid_scenes_and_its_switch_turns_it_off()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        var switches = new FeatureSwitches();
        using var renderer = TestFrame.Renderer(backend, switches, Size, Size);
        var feature = renderer.Pipeline.Find<SdfSceneFeature>()!;
        var cone = renderer.Pipeline.Find<SdfConeFeature>()!;

        // A scene its rays' selections serve: the beams have nothing to fold.
        TestFrame.Render(backend, renderer, TestFrame.ParityScene());
        await Assert.That(renderer.LastPassNames.Contains("Sdf.Cone")).IsFalse();
        await Assert.That(cone.Ran).IsFalse();
        await Assert.That(feature.UsedCone).IsFalse();

        var scene = TestFrame.WithFarShapes(TestFrame.ParityScene());
        // The first frame builds the grid; the beams fold it after, before the scene pass.
        var on = TestFrame.Render(backend, renderer, scene).ToArray();
        await Assert.That(renderer.LastPassNames.SequenceEqual(["Sdf.GridBuild", "Sdf.Cone", "Sdf.Scene", "Sdf.Composite"])).IsTrue();
        on = TestFrame.Render(backend, renderer, scene).ToArray();
        await Assert.That(renderer.LastPassNames.SequenceEqual(["Sdf.Cone", "Sdf.Scene", "Sdf.Composite"])).IsTrue();
        await Assert.That(cone.Ran).IsTrue();
        await Assert.That(feature.UsedCone).IsTrue();
        var image = CpuImage(scene);
        var started = CompareWithCpuField(on, image);

        // Off, the frame runs the grid programs it always did, from the eye.
        switches.Set(SdfFeatures.Cone.Id, false);
        var off = TestFrame.Render(backend, renderer, scene).ToArray();
        await Assert.That(renderer.LastPassNames.SequenceEqual(["Sdf.Scene", "Sdf.Composite"])).IsTrue();
        await Assert.That(cone.Ran).IsFalse();
        await Assert.That(feature.UsedGrid).IsTrue();
        await Assert.That(feature.UsedCone).IsFalse();
        var marched = CompareWithCpuField(off, image);

        // Either way the field's own pixels, and the same frame again once it is back on.
        await Assert.That(started.InteriorMismatches).IsEqualTo(0);
        await Assert.That(marched.InteriorMismatches).IsEqualTo(0);
        await Assert.That(started.Mismatches).IsLessThan(started.Total / 100);
        switches.Set(SdfFeatures.Cone.Id, true);
        await Assert.That(TestFrame.Render(backend, renderer, scene).AsSpan().SequenceEqual(on)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task through_the_cone_prepass_shapes_thinner_than_a_tile_are_still_hit(bool orthographic)
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        // Down a street: poles and wires two or three pixels wide, far and near, each in its own
        // color, against the ground and the sky. A beam a tile wide passes beside them; if one
        // stepped past them, its tile's rays would start beyond them.
        var scene = TestFrame.LinearScene(orthographic
            ? TestFrame.Orthographic(new Vector3(0f, 1.2f, 6f), new Vector3(0f, 0.9f, -10f), 6f)
            : TestFrame.Perspective(new Vector3(0f, 1.2f, 6f), new Vector3(0f, 0.9f, -10f)));
        scene.Shapes.Add(SdfShape.Plane() with { Material = TestFrame.Emissive(0.2f, 0.2f, 0.2f) });
        var poles = new List<SdfMaterial>();
        for (var i = 0; i < 6; i++)
        {
            var z = 4f - 4f * i;
            // About one and a half pixels across, at the pole's distance.
            var radius = orthographic ? 0.09f : 0.018f * (6f - z);
            var material = TestFrame.Emissive(0.2f + 0.15f * i, 0.9f - 0.12f * i, 0.4f);
            poles.Add(material);
            scene.Shapes.Add(SdfShape.Capsule(Matrix4x4.CreateTranslation((i % 2 == 0 ? -1f : 1f) * (0.4f + 0.3f * i), 1f, z), radius, 1f) with
            {
                Material = material,
            });
            // A wire across the street, in the sky above the horizon.
            scene.Shapes.Add(SdfShape.Capsule(Matrix4x4.CreateRotationZ(MathF.PI / 2f) * Matrix4x4.CreateTranslation(0f, 2.2f + 0.1f * i, z - 2f), radius, 3f) with
            {
                Material = material,
            });
        }
        TestFrame.WithFarShapes(scene);

        var pixels = TestFrame.Render(backend, renderer, scene);
        await Assert.That(renderer.Pipeline.Find<SdfSceneFeature>()!.UsedCone).IsTrue();
        // The same scene marched from the eye.
        var switches = new FeatureSwitches();
        switches.Set(SdfFeatures.Cone.Id, false);
        using var marching = TestFrame.Renderer(backend, switches, Size, Size);
        var marched = TestFrame.Render(backend, marching, scene);
        await Assert.That(marching.Pipeline.Find<SdfSceneFeature>()!.UsedCone).IsFalse();

        // Started from the beams, the rays draw what they draw from the eye, but for the odd
        // silhouette pixel whose hit lands elsewhere in its threshold.
        var differing = 0;
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
                if (!TestFrame.Near(TestFrame.Pixel(pixels, Size, x, y), TestFrame.Pixel(marched, Size, x, y), 12)) differing++;
        await Assert.That(differing).IsLessThan((int)(Size * Size) / 200);
        // And they disagree with the CPU field nowhere the march from the eye does not. (At this
        // orthographic camera's far grazing ground both do, alike.)
        var image = CpuImage(scene);
        var started = CompareWithCpuField(pixels, image);
        var fromEye = CompareWithCpuField(marched, image);
        await Assert.That(started.InteriorMismatches).IsLessThanOrEqualTo(fromEye.InteriorMismatches);
        if (!orthographic) await Assert.That(started.InteriorMismatches).IsEqualTo(0);
        // Every pole and wire shows.
        foreach (var material in poles)
        {
            var color = TestFrame.Encode(material.Emissive);
            var shown = 0;
            for (var y = 0; y < Size; y++)
                for (var x = 0; x < Size; x++)
                    if (TestFrame.Near(TestFrame.Pixel(pixels, Size, x, y), color, 12)) shown++;
            await Assert.That(shown).IsGreaterThan(4);
        }
    }

    [Test]
    public async Task traced_instances_match_the_cpu_field_in_coverage_and_material()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        var scene = TestFrame.InstancedParityScene();

        var agreement = CompareWithCpuField(TestFrame.Render(backend, renderer, scene), scene);

        // Few scene shapes, yet the instanced grid programs.
        var feature = renderer.Pipeline.Find<SdfSceneFeature>()!;
        await Assert.That(feature.UsedGrid).IsTrue();
        await Assert.That(feature.InstanceCount).IsEqualTo(scene.Instances.Count);
        await Assert.That(agreement.Hits).IsGreaterThan(agreement.Total / 4);
        await Assert.That(agreement.Interior).IsGreaterThan(agreement.Total * 3 / 4);
        await Assert.That(agreement.InteriorMismatches).IsEqualTo(0);
        await Assert.That(agreement.Mismatches).IsLessThan(agreement.Total / 100);
    }

    [Test]
    [Arguments(false, false, false)]
    [Arguments(true, false, false)]
    [Arguments(true, true, false)]
    [Arguments(false, false, true)]
    public async Task the_grid_programs_light_a_scene_as_the_others_do(bool probes, bool reflections, bool crowded)
    {
        // The same lit scene twice, once with shapes far out of every ray's reach that put it on
        // the grid: every grid program (scene, ambient, probe trace) against its twin.
        byte[] Draw(bool far)
        {
            using var backend = TestFrame.Backend(Size)!;
            using var renderer = TestFrame.Renderer(backend, OwnShadows(), Size, Size);
            var scene = new SdfScene { Camera = TestFrame.Perspective(new Vector3(3f, 2.5f, 4.5f), new Vector3(0f, 0.5f, 0f)) };
            scene.Shapes.Add(SdfShape.Plane() with { Material = Matte(0.7f) });
            scene.Shapes.Add(SdfShape.Box(Matrix4x4.CreateTranslation(-0.8f, 0.6f, -0.5f), new Vector3(0.6f, 0.6f, 0.2f), 0.05f) with
            {
                Material = new SdfMaterial(new Vector3(0.9f, 0.2f, 0.1f), 0.6f),
            });
            scene.Shapes.Add(SdfShape.Sphere(new Vector3(0.6f, 0.5f, 0.3f), 0.5f) with
            {
                Smoothness = 0.2f,
                Material = new SdfMaterial(new Vector3(0.8f), 0.1f, 1f),
            });
            scene.Shapes.Add(SdfShape.Torus(Matrix4x4.CreateTranslation(0.2f, 0.15f, 1.4f), 0.4f, 0.12f) with
            {
                Material = new SdfMaterial(new Vector3(0.2f, 0.5f, 0.9f), 0.4f),
            });
            if (crowded)
            {
                // Columns of small blending spheres, as a crowd's figures are: narrow cells up to
                // head height, through which a low sun's shadow rays run for metres. Read from the
                // cells' clearance, those shadows came out in dark blocks.
                var random = new Random(472);
                for (var column = 0; column < 90; column++)
                {
                    var at = new Vector3((float)random.NextDouble() * 6f - 3f, 0f, (float)random.NextDouble() * 6f - 3.5f);
                    for (var level = 0; level < 7; level++)
                        scene.Shapes.Add(SdfShape.Sphere(at + new Vector3(0f, 0.07f + 0.13f * level, 0f), 0.06f) with
                        {
                            Smoothness = 0.05f,
                            Material = Matte(0.4f),
                        });
                }
            }
            scene.Lights.Add(new SdfLight { Direction = crowded ? new Vector3(0.85f, 0.42f, 0.3f) : new Vector3(0.5f, 0.9f, 0.35f), Intensity = 2f });
            scene.Lights.Add(new SdfLight { Type = SdfLightType.Point, Position = new Vector3(-0.5f, 1.5f, 1f), Intensity = 3f, Range = 5f });
            scene.Gi = new SdfGi { Enabled = probes, BoundsMin = new Vector3(-3f, -0.5f, -3f), BoundsMax = new Vector3(3f, 2.5f, 3f), ProbeSpacing = 1f };
            scene.Reflections = new SdfReflections { Enabled = reflections };
            if (far) TestFrame.WithFarShapes(scene);
            byte[] pixels = [];
            // Long enough for the probes to settle.
            for (var frame = 0; frame < (probes ? 60 : 1); frame++) pixels = TestFrame.Render(backend, renderer, scene);
            if (renderer.Pipeline.Find<SdfSceneFeature>()!.UsedGrid != far) throw new InvalidOperationException("The frame ran the wrong programs.");
            return pixels;
        }

        if (TestFrame.Backend(Size) is not { } probe) return;
        probe.Dispose();
        var listed = Draw(far: false);
        var gridded = Draw(far: true);

        var differing = 0;
        var darker = 0;
        var largest = 0;
        for (var y = 0; y < Size; y++)
        for (var x = 0; x < Size; x++)
        {
            var (a, b) = (TestFrame.Pixel(listed, Size, x, y), TestFrame.Pixel(gridded, Size, x, y));
            var difference = Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));
            largest = Math.Max(largest, difference);
            if (difference > 4) differing++;
            if (difference > 4 && b.R + b.G + b.B < a.R + a.G + a.B) darker++;
        }
        // The grid's steps end at cell clearances, so a hit can land a little elsewhere within
        // the threshold and a penumbra read a little darker; nothing more. Among the columns a
        // shadow ray passes no shape it never comes within a cell's guard of, so a penumbra's far
        // edge can come out lighter there, but never darker. (Read from the cells' clearance,
        // the crowded scene's shadows came out darker over 538 of these 9,216 pixels.)
        await Assert.That(darker).IsLessThan((int)(Size * Size) / 100);
        await Assert.That(differing).IsLessThan((int)(Size * Size) / (crowded ? 25 : 100));
        if (!crowded) await Assert.That(largest).IsLessThan(48);
    }

    [Test]
    public async Task the_gpu_built_grid_folds_as_the_cpu_built_one_everywhere_in_every_cell()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        // Scene shapes of every kind and operation, a blending ground, a wall plane and a clipping
        // intersection, and instances of blending, carving and clipping groups among them.
        var scene = SdfGridTests.Mixed(out var side);
        scene.Camera = TestFrame.Perspective(new Vector3(0f, 8f, side * 0.6f), Vector3.Zero, far: 200f);
        scene.Lights.Add(new SdfLight { Direction = new Vector3(0.5f, 0.9f, 0.35f), Intensity = 2f });
        TestFrame.Render(backend, renderer, scene);
        var data = renderer.SceneData;
        await Assert.That(data.GpuGrid).IsTrue();
        var gpu = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(backend.ReadbackBuffer(data.GridBuffer, 0, data.GridBytes)).ToArray();

        // The CPU's whole lists for the same scene, on the grid the GPU's was planned on: the GPU
        // places the instances' shapes, and the plan sums their radii by instance.
        var field = new SdfField();
        field.Set(scene);
        var (spheres, entries) = SdfGridTests.Place(field);
        var reference = new SdfGrid();
        reference.BuildOnGridOf(data.Grid, field.Packed, field.Count, spheres, entries);
        var cpu = reference.Data.ToArray();
        await Assert.That(gpu.AsSpan(0, SdfGrid.HeaderUints).SequenceEqual(cpu.AsSpan(0, SdfGrid.HeaderUints))).IsTrue();

        var dims = reference.Dims;
        var keptStart = cpu[10];
        var random = new Random(494);
        int listed = 0, empty = 0, points = 0, farCells = 0;
        for (var c = 0; c < dims.X * dims.Y * dims.Z; c++)
        {
            var record = SdfGrid.HeaderUints + SdfGrid.CellUints * c;
            if (cpu[record] == keptStart)
            {
                // An empty cell: the kept list, and the clearance the CPU counts.
                empty++;
                await Assert.That(gpu[record]).IsEqualTo(keptStart);
                await Assert.That(gpu[record + 1]).IsEqualTo(cpu[record + 1]);
                await Assert.That(BitConverter.UInt32BitsToSingle(gpu[record + 3])).IsEqualTo(BitConverter.UInt32BitsToSingle(cpu[record + 3])).Within(1e-5f);
                continue;
            }
            listed++;
            // Bit 0 says the cell's shapes blend; bit 1 that it is far from them, its clearance slot
            // then holding how far.
            var far = (gpu[record + 2] & 2u) != 0;
            await Assert.That(gpu[record + 2] & 1u).IsEqualTo(cpu[record + 2]);
            if (far) farCells++;
            else await Assert.That(gpu[record + 3]).IsEqualTo(cpu[record + 3]);
            if (c % 3 != 0) continue;
            var corner = reference.Origin + new Vector3(c % dims.X, c / dims.X % dims.Y, c / (dims.X * dims.Y)) * reference.Cell;
            for (var sample = 0; sample < 3; sample++)
            {
                // The GPU's list is pruned, so it may be shorter; anywhere in the cell it folds the same.
                var point = corner + new Vector3((float)random.NextDouble(), (float)random.NextDouble(), (float)random.NextDouble()) * reference.Cell;
                var whole = SdfGridTests.FoldRuns(field, cpu, (int)cpu[record], (int)cpu[record + 1], point);
                if (far)
                {
                    // Far from its shapes: no more than their fold anywhere in it, and well clear.
                    var bound = BitConverter.UInt32BitsToSingle(gpu[record + 3]);
                    if (bound > whole + 1e-4f || !(bound > 0f))
                        Assert.Fail($"Cell {c} at {point}: its far bound {bound} passes the list's fold {whole}.");
                    points++;
                    continue;
                }
                var built = SdfGridTests.FoldRuns(field, gpu, (int)gpu[record], (int)gpu[record + 1], point);
                if (MathF.Abs(whole - built) > 1e-4f)
                    Assert.Fail($"Cell {c} at {point}: the CPU's list folds to {whole}, the GPU's to {built}.");
                points++;
            }
        }
        await Assert.That(listed).IsGreaterThan(1000);
        await Assert.That(empty).IsGreaterThan(100);
        await Assert.That(points).IsGreaterThan(3000);
        await Assert.That(farCells).IsGreaterThan(listed / 20);
    }

    [Test]
    public async Task a_scene_moved_in_part_uploads_and_builds_what_a_new_renderer_does_on_its_grid()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        var scene = SdfGridTests.Mixed(out var side);
        scene.Camera = TestFrame.Perspective(new Vector3(0f, 8f, side * 0.6f), Vector3.Zero, far: 200f);
        scene.Lights.Add(new SdfLight { Direction = new Vector3(0.5f, 0.9f, 0.35f), Intensity = 2f });
        using var moving = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        TestFrame.Render(backend, moving, scene);

        // A few frames, each moving a few shapes and instances: blends whose margins reach their
        // neighbors, and some carried far across the field; the margins found on threads in every
        // other frame, which draws the same.
        var random = new Random(9);
        byte[] drawn = [];
        for (var frame = 0; frame < 4; frame++)
        {
            moving.Switches.Set(SdfFeatures.ParallelMargins.Id, frame % 2 == 0);
            for (var m = 0; m < 12; m++)
            {
                var i = 1 + random.Next(scene.Shapes.Count - 1);
                var step = m % 4 == 0 ? side * 0.3f : 0.4f;
                scene.Shapes[i] = scene.Shapes[i] with { Transform = scene.Shapes[i].Transform * Matrix4x4.CreateTranslation(step * (random.NextSingle() - 0.5f), 0f, step * (random.NextSingle() - 0.5f)) };
            }
            for (var m = 0; m < 3; m++)
            {
                var k = random.Next(scene.Instances.Count);
                scene.Instances[k] = scene.Instances[k] with { Transform = scene.Instances[k].Transform * Matrix4x4.CreateTranslation(0.5f, 0.1f, -0.3f) };
            }
            drawn = TestFrame.Render(backend, moving, scene);
            await Assert.That(moving.SceneData.PackedInPart).IsTrue();
            await Assert.That(moving.SceneData.ParallelMargins).IsEqualTo(frame % 2 == 0);
        }

        // A moving scene keeps its grid's box and cells while it can, so a new renderer builds on them.
        using var fresh = TestFrame.Renderer(backend, new FeatureSwitches(FeatureOverrides.Parse("+rendering.sdfParallelMargins")), Size, Size);
        await Assert.That(fresh.SceneData.ParallelMargins).IsTrue();
        fresh.SceneData.Grid.PlanOnGridOf(moving.SceneData.Grid);
        var redrawn = TestFrame.Render(backend, fresh, scene);
        await Assert.That(fresh.SceneData.PackedInPart).IsFalse();
        var (a, b) = (moving.SceneData, fresh.SceneData);
        var shapeBytes = (ulong)(a.ShapeCount * System.Runtime.CompilerServices.Unsafe.SizeOf<SdfShapeGpu>());
        var instanceBytes = (ulong)(a.InstanceCount * System.Runtime.CompilerServices.Unsafe.SizeOf<SdfInstanceGpu>());
        await Assert.That(backend.ReadbackBuffer(a.ShapeBuffer, 0, shapeBytes).SequenceEqual(backend.ReadbackBuffer(b.ShapeBuffer, 0, shapeBytes))).IsTrue();
        await Assert.That(backend.ReadbackBuffer(a.InstanceBuffer, 0, instanceBytes).SequenceEqual(backend.ReadbackBuffer(b.InstanceBuffer, 0, instanceBytes))).IsTrue();

        AssertSameGrid(backend, a, b);
        await Assert.That(drawn.SequenceEqual(redrawn)).IsTrue();
    }

    private static uint[] GridData(IReadbackRenderer backend, SdfSceneData data) =>
        System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(backend.ReadbackBuffer(data.GridBuffer, 0, data.GridBytes)).ToArray();

    /// <summary>The same grid: header and records, and every listed cell's list, entry for entry. A
    /// patched cell's list may lie elsewhere in the buffer, so a listed cell's start is not compared.</summary>
    private static void AssertSameGrid(IReadbackRenderer backend, SdfSceneData a, SdfSceneData b)
    {
        var (gridA, gridB) = (GridData(backend, a), GridData(backend, b));
        if (!gridA.AsSpan(0, SdfGrid.HeaderUints).SequenceEqual(gridB.AsSpan(0, SdfGrid.HeaderUints))) Assert.Fail("The headers differ.");
        var cells = (int)(gridB[0] * gridB[1] * gridB[2]);
        var keptStart = gridB[10];
        for (var c = 0; c < cells; c++)
        {
            var record = SdfGrid.HeaderUints + SdfGrid.CellUints * c;
            var listed = gridB[record] != keptStart;
            if (listed != (gridA[record] != keptStart) || !gridA.AsSpan(record + 1, 3).SequenceEqual(gridB.AsSpan(record + 1, 3)))
                Assert.Fail($"Cell {c}: the records differ.");
            var (startA, startB, length) = ((int)gridA[record], (int)gridB[record], (int)gridB[record + 1]);
            if (!gridA.AsSpan(startA, length).SequenceEqual(gridB.AsSpan(startB, length))) Assert.Fail($"Cell {c}: the lists differ.");
        }
    }

    /// <summary>The grid <paramref name="moving"/> patched is the grid a new renderer builds on the same
    /// cells: every record and pruned list, every cell's count and whole list, and the image.</summary>
    private static void AssertBuiltOnItsGrid(IReadbackRenderer backend, SdfRenderer moving, SdfScene scene, byte[] drawn)
    {
        using var fresh = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        fresh.SceneData.GpuBuild.AlwaysKeepsLists = true;
        fresh.SceneData.Grid.PlanOnGridOf(moving.SceneData.Grid);
        var redrawn = TestFrame.Render(backend, fresh, scene);
        AssertSameGrid(backend, moving.SceneData, fresh.SceneData);
        if (!drawn.SequenceEqual(redrawn)) Assert.Fail("The images differ.");

        // The whole lists the patches keep, which the next patches start from, are those a build
        // keeps: each cell's count of items, and its list.
        var build = moving.SceneData.GpuBuild;
        if (!build.KeepsLists) Assert.Fail("The patched grid keeps no whole lists.");
        uint[] Uints(BufferHandle buffer, ulong bytes) => System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(backend.ReadbackBuffer(buffer, 0, bytes)).ToArray();
        var (gridA, gridB) = (GridData(backend, moving.SceneData), GridData(backend, fresh.SceneData));
        var cellCount = (int)(gridB[0] * gridB[1] * gridB[2]);
        var (countsA, countsB) = (Uints(build.CountBuffer, (ulong)cellCount * sizeof(uint)), Uints(fresh.SceneData.GpuBuild.CountBuffer, (ulong)cellCount * sizeof(uint)));
        var (listsA, listsB) = (Uints(build.ListBuffer, build.ListBytes), Uints(fresh.SceneData.GpuBuild.ListBuffer, fresh.SceneData.GpuBuild.ListBytes));
        var kept = (int)gridB[3];
        var listed = 0;
        for (var c = 0; c < cellCount; c++)
        {
            if (countsA[c] != countsB[c]) Assert.Fail($"Cell {c}: {countsA[c]} items, a build counts {countsB[c]}.");
            if (countsB[c] == 0) continue;
            listed++;
            var record = SdfGrid.HeaderUints + SdfGrid.CellUints * c;
            var length = (int)countsB[c] + kept;
            if (!listsA.AsSpan((int)gridA[record], length).SequenceEqual(listsB.AsSpan((int)gridB[record], length))) Assert.Fail($"Cell {c}: the whole lists differ.");
        }
        if (listed <= 1000) Assert.Fail($"Only {listed} cells listed.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task a_grid_patched_where_items_moved_is_the_grid_a_new_renderer_builds_on_its_cells(bool smallArena)
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        var scene = SdfGridTests.Mixed(out var side);
        scene.Camera = TestFrame.Perspective(new Vector3(0f, 8f, side * 0.6f), Vector3.Zero, far: 200f);
        scene.Lights.Add(new SdfLight { Direction = new Vector3(0.5f, 0.9f, 0.35f), Intensity = 2f });
        using var moving = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        var build = moving.SceneData.GpuBuild;
        // An arena too small for any list: every patch that needs it runs out and builds the grid.
        if (smallArena) build.ArenaOverride = 8;
        TestFrame.Render(backend, moving, scene);

        // Each frame nudges a few hard shapes inside the field and carries a few instances across
        // cells, so that cells empty and fill; the grid's cells stay as they were, so it patches.
        var random = new Random(493);
        var hard = Enumerable.Range(1, scene.Shapes.Count - 3)
            .Where(i => scene.Shapes[i].Smoothness == 0f && scene.Shapes[i].Operation == SdfOperation.Union && scene.Shapes[i].Transform.Translation.Length() < side * 0.3f)
            .ToArray();
        var inner = Enumerable.Range(0, scene.Instances.Count).Where(k => scene.Instances[k].Transform.Translation.Length() < side * 0.3f).ToArray();
        int patched = 0, overflowed = 0;
        byte[] drawn = [];
        for (var frame = 0; frame < 8; frame++)
        {
            for (var m = 0; m < 6; m++)
            {
                var i = hard[random.Next(hard.Length)];
                scene.Shapes[i] = scene.Shapes[i] with { Transform = scene.Shapes[i].Transform * Matrix4x4.CreateTranslation(0.02f * (random.NextSingle() - 0.5f), 0f, 0.02f * (random.NextSingle() - 0.5f)) };
            }
            for (var m = 0; m < 4; m++)
            {
                var k = inner[random.Next(inner.Length)];
                scene.Instances[k] = scene.Instances[k] with { Transform = scene.Instances[k].Transform * Matrix4x4.CreateTranslation(0.6f, 0f, 0.3f) };
            }
            drawn = TestFrame.Render(backend, moving, scene);
            if (!build.Patched) continue;
            patched++;
            var cells = moving.SceneData.Grid.Dims.X * moving.SceneData.Grid.Dims.Y * moving.SceneData.Grid.Dims.Z;
            if (BitConverter.ToUInt32(backend.ReadbackBuffer(build.CountBuffer, (ulong)(4 * cells + 3) * sizeof(uint), sizeof(uint))) != 0) overflowed++;
        }
        await Assert.That(patched).IsGreaterThanOrEqualTo(4);
        if (smallArena) await Assert.That(overflowed).IsGreaterThan(0);
        else await Assert.That(overflowed).IsEqualTo(0);
        AssertBuiltOnItsGrid(backend, moving, scene, drawn);
    }

    /// <summary>The grid is built once for a still scene, so a dropped frame that recorded the build leaves it to the next:
    /// the first frame of a scene, one that patches a grid, and one after a patch that never ran.</summary>
    [Test]
    public async Task a_dropped_frame_leaves_its_grid_build_to_the_next()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        var scene = SdfGridTests.Mixed(out var side);
        scene.Camera = TestFrame.Perspective(new Vector3(0f, 8f, side * 0.6f), Vector3.Zero, far: 200f);
        scene.Lights.Add(new SdfLight { Direction = new Vector3(0.5f, 0.9f, 0.35f), Intensity = 2f });
        var dropping = new Pbr.Test.Baseline.RecordingRenderer(backend);
        using var renderer = TestFrame.Renderer(dropping, new FeatureSwitches(), Size, Size);
        var build = renderer.SceneData.GpuBuild;
        build.AlwaysKeepsLists = true;
        var walker = Enumerable.Range(0, scene.Instances.Count).First(k => scene.Instances[k].Transform.Translation.Length() < side * 0.3f);
        void Drop()
        {
            dropping.SubmissionsToDrop = 1;
            renderer.RenderFrame(scene);
        }
        void Move() => scene.Instances[walker] = scene.Instances[walker] with
        {
            Transform = scene.Instances[walker].Transform * Matrix4x4.CreateTranslation(0.6f, 0f, 0.3f),
        };

        Drop();
        await Assert.That(renderer.LastFrameSubmitted).IsFalse();
        await Assert.That(build.Pending).IsTrue();
        var drawn = TestFrame.Render(backend, renderer, scene);
        await Assert.That(renderer.LastFrameSubmitted).IsTrue();
        await Assert.That(build.Pending).IsFalse();
        AssertBuiltOnItsGrid(backend, renderer, scene, drawn);

        Move();
        TestFrame.Render(backend, renderer, scene);
        Move();
        Drop();
        await Assert.That(build.LastUpdate).IsEqualTo(SdfGridUpdate.Patched);
        AssertBuiltOnItsGrid(backend, renderer, scene, TestFrame.Render(backend, renderer, scene));

        Move();
        Drop();
        Move();
        AssertBuiltOnItsGrid(backend, renderer, scene, TestFrame.Render(backend, renderer, scene));
    }

    [Test]
    public async Task a_walk_builds_the_grid_where_it_leaves_the_box_and_patches_margins_that_change()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        var scene = SdfGridTests.Mixed(out var side);
        scene.Camera = TestFrame.Perspective(new Vector3(0f, 8f, side * 0.6f), Vector3.Zero, far: 200f);
        scene.Lights.Add(new SdfLight { Direction = new Vector3(0.5f, 0.9f, 0.35f), Intensity = 2f });
        // A walker past the field's edge, alone in setting its bounds there.
        scene.Instances.Add(new SdfInstance(1, Matrix4x4.CreateTranslation(side * 0.5f + 2f, 0f, 0f)));
        var walker = scene.Instances.Count - 1;
        using var moving = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        var build = moving.SceneData.GpuBuild;
        TestFrame.Render(backend, moving, scene);
        await Assert.That(build.LastUpdate).IsEqualTo(SdfGridUpdate.Repacked);

        // Still, the scene plans no grid.
        var planned = Enum.GetValues<SdfGridUpdate>().Sum(build.Updates);
        TestFrame.Render(backend, moving, scene);
        await Assert.That(Enum.GetValues<SdfGridUpdate>().Sum(build.Updates)).IsEqualTo(planned);

        // Each frame the walker walks out, and a wide blend inside the field steps beside a hard
        // shape before it in the list and away again, which changes the hard shape's margin and the
        // radii's sum. The twin field tells which frames did.
        bool Inner(int i) => scene.Shapes[i].Operation == SdfOperation.Union && scene.Shapes[i].Transform.Translation.Length() < side * 0.3f;
        var twin = new SdfField();
        twin.Set(scene);
        var hard = Enumerable.Range(1, scene.Shapes.Count - 3).First(i => Inner(i) && scene.Shapes[i].Smoothness == 0f && twin.Packed[i].Cull.X == 0f);
        var blend = Enumerable.Range(hard + 1, scene.Shapes.Count - 3 - hard).First(i => Inner(i) && scene.Shapes[i].Smoothness > 0.1f);
        var (away, beside) = (scene.Shapes[blend].Transform, scene.Shapes[blend].Transform * Matrix4x4.CreateTranslation(
            scene.Shapes[hard].Transform.Translation + new Vector3(0.6f, 0f, 0f) - scene.Shapes[blend].Transform.Translation));
        int boxes = 0, patched = 0, margins = 0;
        byte[] drawn = [];
        for (var frame = 0; frame < 12; frame++)
        {
            scene.Instances[walker] = scene.Instances[walker] with { Transform = scene.Instances[walker].Transform * Matrix4x4.CreateTranslation(0.25f, 0f, 0f) };
            scene.Shapes[blend] = scene.Shapes[blend] with { Transform = frame % 2 == 0 ? beside : away };
            twin.Set(scene);
            if (twin.Incremental && twin.ChangedShapes.Contains(hard)) margins++;
            var origin = moving.SceneData.Grid.Origin;
            drawn = TestFrame.Render(backend, moving, scene);
            await Assert.That(moving.SceneData.PackedInPart).IsTrue();
            switch (build.LastUpdate)
            {
                case SdfGridUpdate.Patched:
                    patched++;
                    break;
                // The first frame that moves builds the whole lists patches start from; the walker
                // has left the still scene's exact box, so it pads a new one.
                case SdfGridUpdate.NoLists when frame == 0:
                case SdfGridUpdate.Cells:
                    // Left the box: a new one, padded around the items.
                    boxes++;
                    await Assert.That(moving.SceneData.Grid.Origin).IsNotEqualTo(origin);
                    break;
                default:
                    Assert.Fail($"Frame {frame}: the grid did {build.LastUpdate}.");
                    break;
            }
        }
        await Assert.That(margins).IsGreaterThanOrEqualTo(6);
        await Assert.That(boxes).IsGreaterThanOrEqualTo(2);
        await Assert.That(boxes).IsLessThanOrEqualTo(4);
        await Assert.That(patched).IsEqualTo(12 - boxes);
        AssertBuiltOnItsGrid(backend, moving, scene, drawn);
    }

    [Test]
    public async Task a_still_scene_draws_with_its_pruned_lists_what_it_drew_with_the_whole_ones()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        // The CPU's grid, which prunes a still scene on a worker; the GPU's prunes as it builds.
        renderer.SceneData.GpuGrid = false;
        // The frame path: the lists prune on a worker, upload once, and a change starts over. That the
        // pruning is exact is checked on the CPU (SdfGridTests), at points no 96-pixel frame samples.
        // Columns of blending spheres over the ground, with a carved and a clipped shape, on the
        // grid: lists the pruning shortens.
        var scene = new SdfScene { Camera = TestFrame.Perspective(new Vector3(3f, 2.5f, 4.5f), new Vector3(0f, 0.5f, 0f)) };
        scene.Shapes.Add(SdfShape.Plane() with { Material = Matte(0.7f), Smoothness = 0.05f });
        var random = new Random(493);
        for (var column = 0; column < 90; column++)
        {
            var at = new Vector3((float)random.NextDouble() * 6f - 3f, 0f, (float)random.NextDouble() * 6f - 3.5f);
            for (var level = 0; level < 7; level++)
                scene.Shapes.Add(SdfShape.Sphere(at + new Vector3(0f, 0.07f + 0.13f * level, 0f), 0.06f) with
                {
                    Smoothness = 0.05f,
                    Material = new SdfMaterial(new Vector3(0.3f + 0.1f * (level % 3), 0.5f, 0.6f), 0.5f),
                });
        }
        scene.Shapes.Add(SdfShape.Sphere(new Vector3(0f, 0.4f, 0f), 0.5f) with { Operation = SdfOperation.Subtraction, Smoothness = 0.1f });
        scene.Shapes.Add(SdfShape.Sphere(Vector3.Zero, 6f) with { Operation = SdfOperation.Intersection });
        scene.Lights.Add(new SdfLight { Direction = new Vector3(0.85f, 0.42f, 0.3f), Intensity = 2f });
        TestFrame.WithFarShapes(scene);

        var whole = TestFrame.Render(backend, renderer, scene);
        await Assert.That(renderer.SceneData.Grid.Pruned).IsFalse();
        // The lists prune on a worker; the frame after it finishes uploads them and draws from them.
        var pruned = whole;
        for (var frame = 0; frame < 400 && !renderer.SceneData.PrunedListsUploaded; frame++)
        {
            pruned = TestFrame.Render(backend, renderer, scene);
            Thread.Sleep(5);
        }
        await Assert.That(renderer.SceneData.PrunedListsUploaded).IsTrue();
        // The frame drew from the pruned lists: the buffer it read holds them.
        var data = renderer.SceneData.Grid.Data.ToArray();
        var uploaded = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(
            backend.ReadbackBuffer(renderer.SceneData.GridBuffer, 0, (ulong)data.Length * sizeof(uint))).ToArray();
        await Assert.That(uploaded.AsSpan().SequenceEqual(data)).IsTrue();
        var largest = 0;
        for (var i = 0; i < whole.Length; i++) largest = Math.Max(largest, Math.Abs(whole[i] - pruned[i]));
        await Assert.That(largest).IsLessThanOrEqualTo(2);

        // A change rebuilds the whole lists, and the next still frames prune them again.
        scene.Shapes[1] = scene.Shapes[1] with { Transform = Matrix4x4.CreateTranslation(0.1f, 0f, 0f) * scene.Shapes[1].Transform };
        TestFrame.Render(backend, renderer, scene);
        await Assert.That(renderer.SceneData.Grid.Pruned).IsFalse();
    }

    [Test]
    public async Task a_scene_that_outgrows_the_shape_buffer_is_traced_whole_and_the_next_one_still_matches()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        var camera = TestFrame.Orthographic(new Vector3(0f, 0f, 6f), Vector3.Zero, 6f);

        // 306 boxes facing the camera, each its own color: one the buffer dropped would leave its
        // square showing the sky, and one read from the wrong place would show another's color.
        var crowded = TestFrame.LinearScene(camera);
        const int Columns = 18, Rows = 17;
        for (var row = 0; row < Rows; row++)
        for (var column = 0; column < Columns; column++)
        {
            var index = row * Columns + column;
            var center = new Vector3((column - (Columns - 1) * 0.5f) * 0.33f, (row - (Rows - 1) * 0.5f) * 0.33f, 0f);
            crowded.Shapes.Add(SdfShape.Box(Matrix4x4.CreateTranslation(center), new Vector3(0.14f)) with
            {
                Material = TestFrame.Emissive((index % 7) / 6f, (index / 7 % 7) / 6f, (index / 49) / 6f),
            });
        }
        await Assert.That(crowded.Shapes.Count).IsGreaterThan(256);

        var agreement = CompareWithCpuField(TestFrame.Render(backend, renderer, crowded), crowded);
        await Assert.That(agreement.Hits).IsGreaterThan(agreement.Total / 3);
        await Assert.That(agreement.InteriorMismatches).IsEqualTo(0);
        await Assert.That(renderer.Pipeline.Find<SdfSceneFeature>()!.ShapeCount).IsEqualTo(crowded.Shapes.Count);

        // The grown buffer serves a small scene as well.
        var small = TestFrame.ParityScene();
        agreement = CompareWithCpuField(TestFrame.Render(backend, renderer, small), small);
        await Assert.That(agreement.InteriorMismatches).IsEqualTo(0);
        await Assert.That(agreement.Mismatches).IsLessThan(agreement.Total / 100);
    }

    [Test]
    public async Task rays_land_on_planes_they_never_marched_toward()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        // Low over a hard ground that runs to the far plane, where the march used to creep. The
        // renderer leaves a plane out of a ray until the ray reaches it, so everything that can
        // interrupt that is here: a crater carved below the ground, a wall plane, shapes standing
        // on it, and one that blends into it.
        var scene = TestFrame.LinearScene(TestFrame.Perspective(new Vector3(0f, 1.2f, 6f), new Vector3(0f, 0.3f, 0f), near: 0.5f));
        scene.Shapes.Add(SdfShape.Plane() with { Material = TestFrame.Emissive(0.2f, 0.2f, 0.2f) });
        scene.Shapes.Add(SdfShape.Sphere(new Vector3(-1.2f, 0f, 1.5f), 0.8f) with { Operation = SdfOperation.Subtraction });
        scene.Shapes.Add(SdfShape.Box(Matrix4x4.CreateTranslation(1.2f, 0.5f, 0.5f), new Vector3(0.5f)) with
        {
            Material = TestFrame.Emissive(0.1f, 0.8f, 0.1f),
        });
        scene.Shapes.Add(SdfShape.Sphere(new Vector3(0f, 0.6f, -1f), 0.6f) with { Material = TestFrame.Emissive(0.9f, 0.1f, 0.1f) });
        scene.Shapes.Add(new SdfShape
        {
            Kind = SdfShapeKind.Plane,
            Transform = Matrix4x4.CreateRotationZ(-MathF.PI / 2f) * Matrix4x4.CreateTranslation(-3f, 0f, 0f),
            Material = TestFrame.Emissive(0.1f, 0.2f, 0.8f),
        });
        scene.Shapes.Add(SdfShape.Capsule(Matrix4x4.CreateTranslation(2.2f, 0.5f, -1.5f), 0.3f, 0.4f) with
        {
            Smoothness = 0.2f,
            Material = TestFrame.Emissive(0.9f, 0.8f, 0.1f),
        });

        var agreement = CompareWithCpuField(TestFrame.Render(backend, renderer, scene), scene);

        await Assert.That(agreement.Hits).IsGreaterThan(agreement.Total / 3);
        await Assert.That(agreement.Total - agreement.Hits).IsGreaterThan(agreement.Total / 20);
        await Assert.That(agreement.Interior).IsGreaterThan(agreement.Total * 3 / 4);
        await Assert.That(agreement.InteriorMismatches).IsEqualTo(0);
        await Assert.That(agreement.Mismatches).IsLessThan(agreement.Total / 100);
    }

    [Test]
    public async Task long_thin_shapes_are_selected_by_their_extent_and_still_match_the_cpu_field()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        // Rods, slats, discs and a ring, turned and scaled, crossing each other: most rays pass
        // inside their bounding spheres and far from the shapes, so each ray selects by the
        // shapes' own extent, and a ray it left out of a shape it needed would draw the wrong one.
        var scene = TestFrame.LinearScene(TestFrame.Perspective(new Vector3(0.5f, 3f, 4.5f), new Vector3(0f, 0.4f, 0f), MathF.PI / 3f, 0.5f));
        scene.Shapes.Add(SdfShape.Plane() with { Material = TestFrame.Emissive(0.2f, 0.2f, 0.2f) });
        var random = new Random(469);
        for (var i = 0; i < 18; i++)
        {
            var place = Matrix4x4.CreateScale(0.6f + 0.8f * random.NextSingle())
                * Matrix4x4.CreateRotationX(random.NextSingle() * MathF.Tau)
                * Matrix4x4.CreateRotationY(random.NextSingle() * MathF.Tau)
                * Matrix4x4.CreateTranslation((random.NextSingle() - 0.5f) * 3.5f, 0.2f + random.NextSingle(), (random.NextSingle() - 0.5f) * 3.5f);
            var material = TestFrame.Emissive(0.2f + 0.7f * (i % 2), 0.2f + 0.7f * (i / 2 % 2), 0.2f + 0.7f * (i / 4 % 2));
            var shape = (i % 4) switch
            {
                0 => SdfShape.Capsule(place, 0.05f, 1.2f),
                1 => SdfShape.Box(place, new Vector3(0.06f, 1.1f, 0.15f), 0.02f),
                2 => SdfShape.Cylinder(place, 0.6f, 0.04f, 0.01f),
                _ => SdfShape.Torus(place, 0.7f, 0.05f),
            };
            scene.Shapes.Add(shape with { Material = material, Smoothness = i % 3 == 0 ? 0.1f : 0f });
        }

        var agreement = CompareWithCpuField(TestFrame.Render(backend, renderer, scene), scene);

        await Assert.That(agreement.Hits).IsGreaterThan(agreement.Total / 2);
        await Assert.That(agreement.Interior).IsGreaterThan(agreement.Total / 2);
        await Assert.That(agreement.InteriorMismatches).IsEqualTo(0);
        await Assert.That(agreement.Mismatches).IsLessThan(agreement.Total / 50);
    }

    [Test]
    public async Task rays_that_start_within_the_hit_threshold_of_a_plane_hit_it_as_picking_does()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        // Parallel rays rising at 0.1 from a coarse threshold of 5 cm, starting from 6 cm below
        // the ground to 14 cm above it (the eye, 1 cm lower, plus the near plane's rise). Rising faster than the threshold grows, a ray hits the
        // ground only if it starts within 5 cm of it, so a band of rows begins inside the
        // threshold and climbs away. Picking hits there, and so must the renderer.
        var rising = Vector3.Normalize(new Vector3(0f, 0.1f, -1f));
        var eye = new Vector3(0f, 0.03f, 5f);
        var scene = TestFrame.LinearScene(new SdfCamera
        {
            View = Matrix4x4.CreateLookAt(eye, eye + rising, Vector3.UnitY),
            Projection = Matrix4x4.CreateOrthographic(0.2f, 0.2f, 0.1f, 30f),
        });
        scene.Tracing = scene.Tracing with { SurfaceEpsilon = 0.05f };
        scene.Shapes.Add(SdfShape.Plane() with { Material = TestFrame.Emissive(0.9f, 0.1f, 0.1f) });

        var agreement = CompareWithCpuField(TestFrame.Render(backend, renderer, scene), scene);

        // Rows up to 5 cm above the ground hit, 55% of the frame; the rest are sky.
        await Assert.That(agreement.Hits).IsGreaterThan(agreement.Total / 2);
        await Assert.That(agreement.Total - agreement.Hits).IsGreaterThan(agreement.Total / 3);
        await Assert.That(agreement.InteriorMismatches).IsEqualTo(0);
        // The one row the boundary passes through may round either way.
        await Assert.That(agreement.Mismatches).IsLessThanOrEqualTo((int)Size);
    }

    [Test]
    public async Task rays_near_more_shapes_than_they_can_select_fold_the_whole_list()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        // Forty spheres strung along the view axis: every ray through the middle of the frame
        // passes all of them, more than a ray's selection holds, while rays at the edge pass few.
        var scene = TestFrame.LinearScene(TestFrame.Perspective(new Vector3(0f, 0f, 5f), Vector3.Zero));
        for (var i = 0; i < 40; i++)
        {
            var center = new Vector3(0.25f * MathF.Cos(i * 0.9f), 0.25f * MathF.Sin(i * 0.9f), 2f - i * 0.15f);
            scene.Shapes.Add(SdfShape.Sphere(center, 0.3f) with
            {
                Smoothness = i % 3 == 0 ? 0.1f : 0f,
                Material = TestFrame.Emissive(0.2f + 0.7f * (i % 2), 0.2f + 0.7f * (i / 2 % 2), 0.2f + 0.7f * (i / 4 % 2)),
            });
        }

        var agreement = CompareWithCpuField(TestFrame.Render(backend, renderer, scene), scene);

        await Assert.That(agreement.Hits).IsGreaterThan(agreement.Total / 50);
        await Assert.That(agreement.InteriorMismatches).IsEqualTo(0);
        await Assert.That(agreement.Mismatches).IsLessThan(agreement.Total / 100);
    }

    [Test]
    public async Task shapes_no_ray_comes_near_leave_the_frame_untouched()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, OwnShadows(), Size, Size);
        var scene = TestFrame.LinearScene(GroundCamera());
        scene.Sky = new SdfSky { Zenith = Vector3.One, Horizon = Vector3.One, Ground = Vector3.One, AmbientIntensity = 0.3f };
        scene.Shapes.Add(SdfShape.Plane() with { Material = Matte(0.5f) });
        scene.Shapes.Add(SdfShape.Sphere(new Vector3(-0.8f, 0.7f, 0f), 0.6f) with { Smoothness = 0.3f, Material = Matte(0.7f) });
        scene.Shapes.Add(SdfShape.Box(Matrix4x4.CreateTranslation(1f, 0.5f, 0.3f), new Vector3(0.5f)) with { Material = Matte(0.3f) });
        scene.Lights.Add(new SdfLight { Direction = new Vector3(0.4f, 0.8f, 0.3f) });
        scene.Lights.Add(new SdfLight { Type = SdfLightType.Point, Position = new Vector3(0f, 2f, 1.5f), Intensity = 3f, Range = 8f });

        var alone = TestFrame.Render(backend, renderer, scene).ToArray();
        // Far down the side the sun's shadow rays lead away from: no eye, shadow or occlusion ray reaches them.
        for (var i = 0; i < 200; i++) scene.Shapes.Add(SdfShape.Sphere(new Vector3(-300f - 2f * i, 0.5f, 0f), 0.4f));
        var crowded = TestFrame.Render(backend, renderer, scene);

        await Assert.That(crowded.AsSpan().SequenceEqual(alone)).IsTrue();
        await Assert.That(renderer.Pipeline.Find<SdfSceneFeature>()!.ShapeCount).IsEqualTo(203);
    }

    [Test]
    public async Task a_lit_sphere_follows_the_engine_light_units()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        var scene = TestFrame.LinearScene(TestFrame.Perspective(new Vector3(0f, 0f, 5f), Vector3.Zero));
        scene.Shapes.Add(SdfShape.Sphere(Vector3.Zero, 1f) with { Material = Matte(0.5f) });
        var light = new SdfLight { Direction = Vector3.UnitZ, CastsShadows = false };
        scene.Lights.Add(light);

        var full = TestFrame.Render(backend, renderer, scene).ToArray();
        light.Intensity = 0.5f;
        var half = TestFrame.Render(backend, renderer, scene).ToArray();
        light.Intensity = 1f;
        scene.Shapes[0] = scene.Shapes[0] with { Material = new SdfMaterial(Vector3.One, 1f, 1f) };
        var metal = TestFrame.Render(backend, renderer, scene).ToArray();

        // Facing the light head on, the fully rough GGX lobe is D·Vis·F·π = (1/π)·¼·F·π. A matte
        // surface shows its albedo, Lambert without 1/π, plus that lobe at F = 0.04; a white metal
        // shows the lobe alone at F = 1, which a missing π would cut to a third.
        const float MatteHead = 0.5f + 0.01f;
        const float MetalHead = 0.25f;
        var center = TestFrame.Pixel(full, Size, Center, Center);
        await Assert.That(TestFrame.Near(center, TestFrame.Encode(new Vector3(MatteHead)), 3)).IsTrue();
        await Assert.That(TestFrame.Near(TestFrame.Pixel(half, Size, Center, Center), TestFrame.Encode(new Vector3(MatteHead * 0.5f)), 3)).IsTrue();
        await Assert.That(TestFrame.Near(TestFrame.Pixel(metal, Size, Center, Center), TestFrame.Encode(new Vector3(MetalHead)), 3)).IsTrue();
        // The silhouette is 17 pixels out; just inside it the surface turns away from the light.
        var limb = TestFrame.Pixel(full, Size, Center + 15, Center);
        await Assert.That(center.R - limb.R).IsGreaterThan(40);
        await Assert.That(TestFrame.Pixel(full, Size, 2, 2)).IsEqualTo(TestFrame.Encode(TestFrame.SkyBlue));
        await Assert.That(renderer.Pipeline.Find<SdfSceneFeature>()!.LightCount).IsEqualTo(1);
    }

    [Test]
    public async Task scenes_with_more_lights_than_the_buffer_first_holds_light_with_every_one()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        var scene = TestFrame.LinearScene(TestFrame.Perspective(new Vector3(0f, 0f, 5f), Vector3.Zero));
        scene.Shapes.Add(SdfShape.Sphere(Vector3.Zero, 1f) with { Material = Matte(0.5f) });
        const int Count = 24;
        for (var i = 0; i < Count; i++)
            scene.Lights.Add(new SdfLight { Direction = Vector3.UnitZ, CastsShadows = false, Intensity = 0f });

        // Only the last light shines: a buffer that kept the first eight would leave the sphere dark.
        scene.Lights[^1].Intensity = 1f;
        var last = TestFrame.Render(backend, renderer, scene).ToArray();
        // Every light shines a share: they add up to one light at full strength.
        foreach (var light in scene.Lights) light.Intensity = 1f / Count;
        var shared = TestFrame.Render(backend, renderer, scene).ToArray();

        // As a_lit_sphere_follows_the_engine_light_units works out: albedo plus the rough lobe at F = 0.04.
        var head = TestFrame.Encode(new Vector3(0.5f + 0.01f));
        await Assert.That(TestFrame.Near(TestFrame.Pixel(last, Size, Center, Center), head, 3)).IsTrue();
        await Assert.That(TestFrame.Near(TestFrame.Pixel(shared, Size, Center, Center), head, 3)).IsTrue();
        await Assert.That(renderer.Pipeline.Find<SdfSceneFeature>()!.LightCount).IsEqualTo(Count);
    }

    [Test]
    public async Task marched_shadows_darken_occluded_ground_and_follow_both_switches()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        var scene = TestFrame.LinearScene(GroundCamera());
        scene.Shapes.Add(SdfShape.Plane() with { Material = Matte(0.5f) });
        scene.Shapes.Add(SdfShape.Sphere(new Vector3(0f, 1.5f, 0f), 0.5f));
        var light = new SdfLight { Direction = Vector3.UnitY };
        scene.Lights.Add(light);
        var open = GroundPixel(2f);

        var shadowed = TestFrame.Render(backend, renderer, scene);
        var lit = TestFrame.Pixel(shadowed, Size, open, Center);
        await Assert.That(TestFrame.Pixel(shadowed, Size, Center, Center)).IsEqualTo((0, 0, 0));
        await Assert.That(lit.R).IsGreaterThan(170);

        scene.Tracing = scene.Tracing with { Shadows = false };
        var unshadowed = TestFrame.Render(backend, renderer, scene);
        await Assert.That(TestFrame.Near(TestFrame.Pixel(unshadowed, Size, Center, Center), lit, 2)).IsTrue();

        scene.Tracing = scene.Tracing with { Shadows = true };
        light.CastsShadows = false;
        var exempt = TestFrame.Render(backend, renderer, scene);
        await Assert.That(TestFrame.Near(TestFrame.Pixel(exempt, Size, Center, Center), lit, 2)).IsTrue();
    }

    [Test]
    public async Task the_shadow_mask_shades_as_each_pixel_s_own_shadows_at_the_resolution_asked_and_runs_only_where_it_holds_them_all()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        var switches = new FeatureSwitches();
        using var renderer = TestFrame.Renderer(backend, switches, Size, Size);
        var mask = renderer.Pipeline.Find<SdfShadowMaskFeature>()!;
        var feature = renderer.Pipeline.Find<SdfSceneFeature>()!;
        var scene = MaskScene();

        var masked = TestFrame.Render(backend, renderer, scene);
        await Assert.That(mask.Ran).IsTrue();
        await Assert.That(feature.UsedShadowMask).IsTrue();
        await Assert.That(mask.Size).IsEqualTo(((Size + 1) / 2, (Size + 1) / 2));
        await Assert.That(renderer.LastPassNames.SequenceEqual(["Sdf.EyeDepth", "Sdf.ShadowMask", "Sdf.Scene", "Sdf.Composite"])).IsTrue();
        switches.Set(SdfFeatures.ShadowMask.Id, false);
        var own = TestFrame.Render(backend, renderer, scene);
        await Assert.That(mask.Ran).IsFalse();
        await Assert.That(feature.UsedShadowMask).IsFalse();
        // The mask's shadows are those of the texels around a pixel: softer by a texel, no more. At
        // 96 pixels a texel spans a capsule's width, so edges move more than in a full-size frame.
        AssertNear(own, masked, 25, 2.5);

        // Full resolution: every pixel its own, the image of the feature switched off.
        switches.Set(SdfFeatures.ShadowMask.Id, true);
        scene.Tracing = scene.Tracing with { ShadowResolution = SdfShadowResolution.Full };
        var full = TestFrame.Render(backend, renderer, scene);
        await Assert.That(mask.Ran).IsFalse();
        await Assert.That(full.AsSpan().SequenceEqual(own)).IsTrue();

        // A quarter: a texel for every 4x4 pixels, its edges a pixel or two further out.
        scene.Tracing = scene.Tracing with { ShadowResolution = SdfShadowResolution.Quarter };
        var quarter = TestFrame.Render(backend, renderer, scene);
        await Assert.That(mask.Ran).IsTrue();
        await Assert.That(mask.Size).IsEqualTo(((Size + 3) / 4, (Size + 3) / 4));
        AssertNear(own, quarter, 12, 4.5);
        scene.Tracing = scene.Tracing with { ShadowResolution = SdfShadowResolution.Half };

        // A scene the grid serves runs it too, through the grid's programs.
        var shapes = scene.Shapes.ToList();
        TestFrame.WithFarShapes(scene);
        switches.Set(SdfFeatures.ShadowMask.Id, false);
        var gridOwn = TestFrame.Render(backend, renderer, scene);
        switches.Set(SdfFeatures.ShadowMask.Id, true);
        var gridMasked = TestFrame.Render(backend, renderer, scene);
        await Assert.That(mask.Ran).IsTrue();
        await Assert.That(feature.UsedGrid).IsTrue();
        await Assert.That(feature.UsedShadowMask).IsTrue();
        AssertNear(gridOwn, gridMasked, 25, 2.5);

        // Off for a scene with more shadowed lights than it holds, and for one of fewer shapes than
        // pay for it that the grid does not serve.
        for (var i = 0; i < SdfShadowMaskFeature.MaskedLights; i++)
            scene.Lights.Add(new SdfLight { Type = SdfLightType.Point, Position = new Vector3(i, 1f, -1f), Intensity = 1f, Range = 2f });
        TestFrame.Render(backend, renderer, scene);
        await Assert.That(mask.Ran).IsFalse();
        scene.Lights.RemoveRange(2, SdfShadowMaskFeature.MaskedLights);
        scene.Shapes.Clear();
        scene.Shapes.AddRange(shapes.Take(SdfShadowMaskFeature.MinShapes - 1));
        TestFrame.Render(backend, renderer, scene);
        await Assert.That(mask.Ran).IsFalse();
        scene.Shapes.Add(shapes[SdfShadowMaskFeature.MinShapes - 1]);
        TestFrame.Render(backend, renderer, scene);
        await Assert.That(mask.Ran).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task a_grid_scene_s_fallback_pass_shades_the_pixels_it_lists_as_the_scene_pass_would_have_in_place(bool probes)
    {
        if (TestFrame.Backend(Size) is not { } probe) return;
        probe.Dispose();

        // A fresh renderer each time, so probes settle over the same frames.
        (byte[] Pixels, IReadOnlyList<string> Passes) Draw(ulong? capacity, bool skip = false)
        {
            using var backend = TestFrame.Backend(Size)!;
            using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
            var feature = renderer.Pipeline.Find<SdfSceneFeature>()!;
            feature.FallbackCapacityForTests = capacity;
            feature.SkipsFallbackForTests = skip;
            var scene = MaskScene();
            TestFrame.WithFarShapes(scene);
            scene.Gi = new SdfGi { Enabled = probes, BoundsMin = new Vector3(-3f, -0.5f, -3f), BoundsMax = new Vector3(3f, 2.5f, 3f), ProbeSpacing = 1f };
            byte[] pixels = [];
            // Long enough for the probes to settle.
            for (var frame = 0; frame < (probes ? 60 : 1); frame++) pixels = TestFrame.Render(backend, renderer, scene);
            if (!feature.UsedGrid || !feature.UsedShadowMask || feature.UsedProbes != probes)
                throw new InvalidOperationException("The frame ran the wrong programs.");
            return (pixels, renderer.LastPassNames.ToArray());
        }

        var listed = Draw(null);
        // After the scene pass, its resolve, and then what reads what they wrote: with probes, the ambient pass.
        var passes = listed.Passes.ToList();
        await Assert.That(passes.IndexOf("Sdf.SceneFallback")).IsEqualTo(passes.IndexOf("Sdf.Scene") + 1);
        await Assert.That(passes.IndexOf("Sdf.SceneFallbackResolve")).IsEqualTo(passes.IndexOf("Sdf.SceneFallback") + 1);
        if (probes) await Assert.That(passes.IndexOf("Sdf.Ambient")).IsEqualTo(passes.IndexOf("Sdf.SceneFallbackResolve") + 1);

        // A list of one pixel: every other pixel marches what the mask lacks where it is, as the
        // scene pass did before the list, and the image is the same to the byte.
        var inPlace = Draw(1);
        await Assert.That(inPlace.Pixels.AsSpan().SequenceEqual(listed.Pixels)).IsTrue();

        // And the list is not empty: without the fallback pass's shading, the pixels it lists take
        // what their slots held before, nothing in a renderer's first frames.
        var skipped = Draw(null, skip: true);
        await Assert.That(skipped.Pixels.AsSpan().SequenceEqual(listed.Pixels)).IsFalse();
    }

    /// <summary>Copies the shadow mask's surface points into a buffer, after the mask pass.</summary>
    private sealed class MaskPointsReadback : IRenderFeature
    {
        private readonly IRenderer _renderer;
        private readonly ComputePipelineHandle _pipeline;
        private readonly BindGroupLayoutDesc _layout;
        private readonly (uint Width, uint Height) _size;

        public MaskPointsReadback(IRenderer renderer, (uint Width, uint Height) size)
        {
            _renderer = renderer;
            _size = size;
            var program = ShaderProgramLoader.Load(typeof(SdfRendererGpuTests).Assembly, "Shaders.maskPointsFixture");
            _layout = program.Layout.Groups[0];
            _pipeline = renderer.CreateComputePipeline(program);
            Points = renderer.CreateBuffer(new BufferDesc("Test.MaskPoints", Bytes, BufferUsage.Storage | BufferUsage.CopySrc));
        }

        public BufferHandle Points { get; }
        public ulong Bytes => 16ul * _size.Width * _size.Height;
        public FeatureDefinition Definition { get; } = new("test.sdfMaskPoints", true, "Copies the shadow mask's surface points.");
        public FrameRequirements Requires => FrameRequirements.None;

        public void Resize(uint width, uint height)
        {
        }

        public void Setup(in FrameContext frame)
        {
            if (!frame.Blackboard.TryGet(SdfResults.MaskPoints, out var points)) return;
            frame.Graph.AddComputePass("Test.MaskPoints", RenderPassEvent.BeforeShadows, offset: 4)
                .BindGroup(0, "TestMaskPoints", _layout,
                [
                    GraphBinding.Texture(0, points),
                    GraphBinding.TrackedBuffer(1, frame.Graph.ImportBuffer(Points), 0, Bytes, write: true),
                ])
                .NeverCull()
                .Record(this, Record);
        }

        private static void Record(MaskPointsReadback self, ref PassRecording pass, int _)
        {
            pass.Encoder.SetComputePipeline(self._pipeline);
            pass.SetBindGroup(0);
            pass.Encoder.Dispatch(new DispatchCommand((self._size.Width + 7) / 8, (self._size.Height + 7) / 8, 1));
        }

        public void Dispose()
        {
            _renderer.DestroyComputePipeline(_pipeline);
            _renderer.DestroyBuffer(Points);
        }
    }

    [Test]
    [Arguments(SdfShadowResolution.Half)]
    [Arguments(SdfShadowResolution.Quarter)]
    public async Task each_mask_texel_marches_at_the_surface_of_the_pixel_it_stands_for_in_a_frame_no_multiple_of_its_scale(SdfShadowResolution resolution)
    {
        // 99 pixels a side: the mask covers a pixel or three past the frame, so its texels are not
        // on the frame's pixel grid. Ground and nothing else in view, the shapes that make the mask
        // pay buried beneath it, so every texel's pixel hits the ground.
        const uint size = 99;
        using var backend = TestFrame.Backend(size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), size, size);
        var mask = renderer.Pipeline.Find<SdfShadowMaskFeature>()!;
        var scene = TestFrame.LinearScene(GroundCamera());
        scene.Tracing = scene.Tracing with { ShadowResolution = resolution };
        scene.Shapes.Add(SdfShape.Plane() with { Material = Matte(0.6f) });
        for (var i = 0; i < SdfShadowMaskFeature.MinShapes; i++)
            scene.Shapes.Add(SdfShape.Sphere(new Vector3(i * 0.3f - 1f, -1f, 0f), 0.1f));
        scene.Lights.Add(new SdfLight { Direction = new Vector3(0.3f, 1f, 0.2f) });
        var scale = SdfShadowMaskFeature.Scale(resolution);
        var texels = (uint)(((int)size + scale - 1) / scale);
        // The pipeline disposes it with the renderer.
        var readback = new MaskPointsReadback(backend, (texels, texels));
        renderer.Pipeline.Add(readback, SdfFeatureOrder.ShadowMask + 1);

        TestFrame.Render(backend, renderer, scene);
        await Assert.That(mask.Ran).IsTrue();
        await Assert.That(mask.Size).IsEqualTo((texels, texels));
        var points = MemoryMarshal.Cast<byte, Vector4>(backend.ReadbackBuffer(readback.Points, 0, readback.Bytes).AsSpan()).ToArray();

        // Each texel's point, from the camera, is where the CPU field hits through the middle of the
        // pixel sdfMaskSamplePixel picks, within what half floats hold at this distance.
        var field = new SdfField();
        field.Set(CollectionsMarshal.AsSpan(scene.Shapes));
        Matrix4x4.Invert(scene.Camera.View, out var cameraToWorld);
        var worst = 0f;
        for (var y = 0; y < texels; y++)
        for (var x = 0; x < texels; x++)
        {
            var pixel = (X: Math.Min(x * scale + Math.Max(scale / 2 - 1, 0), (int)size - 1), Y: Math.Min(y * scale + Math.Max(scale / 2 - 1, 0), (int)size - 1));
            await Assert.That(TestFrame.TryCpuHit(field, scene, size, TestFrame.PixelCenter(pixel.X, pixel.Y), out var hit)).IsTrue();
            var texel = points[y * (int)texels + x];
            await Assert.That(texel.W).IsEqualTo(1f);
            worst = MathF.Max(worst, Vector3.Distance(new Vector3(texel.X, texel.Y, texel.Z) + cameraToWorld.Translation, hit));
        }
        // A pixel is 6/99 units across the ground; a texel off its pixel's ray by one is 0.06 out.
        await Assert.That(worst).IsLessThan(0.02f);
    }

    /// <summary>Ground, a sphere, a box, a blended pair and three capsules lying down, under a
    /// shadowed sun and a shadowed lamp, with occlusion: penumbrae, contact shadows and creases.</summary>
    private static SdfScene MaskScene()
    {
        var scene = TestFrame.LinearScene(GroundCamera());
        scene.Sky = scene.Sky with { AmbientIntensity = 0.3f };
        scene.Shapes.Add(SdfShape.Plane() with { Material = Matte(0.6f) });
        scene.Shapes.Add(SdfShape.Sphere(new Vector3(0f, 1.2f, 0f), 0.5f) with { Material = Matte(0.8f) });
        scene.Shapes.Add(SdfShape.Box(Matrix4x4.CreateRotationY(0.5f) * Matrix4x4.CreateTranslation(-1.6f, 0.4f, 0.5f), new Vector3(0.4f)) with { Material = Matte(0.7f) });
        scene.Shapes.Add(SdfShape.Sphere(new Vector3(1.5f, 0.3f, -0.4f), 0.3f) with { Material = Matte(0.7f) });
        scene.Shapes.Add(SdfShape.Sphere(new Vector3(1.8f, 0.5f, -0.4f), 0.25f) with { Material = Matte(0.7f), Smoothness = 0.2f });
        for (var i = 0; i < 3; i++)
            scene.Shapes.Add(SdfShape.Capsule(Matrix4x4.CreateRotationZ(1.2f) * Matrix4x4.CreateTranslation(-0.5f + 0.5f * i, 0.15f, 1.4f), 0.1f, 0.3f) with { Material = Matte(0.5f) });
        scene.Lights.Add(new SdfLight { Direction = new Vector3(0.3f, 1f, 0.2f), Intensity = 0.8f });
        scene.Lights.Add(new SdfLight { Type = SdfLightType.Point, Position = new Vector3(1f, 2f, 1f), Intensity = 4f, Range = 6f });
        return scene;
    }

    /// <summary>Fails unless fewer than one pixel in <paramref name="share"/> of <paramref name="masked"/>
    /// differs from <paramref name="own"/> by more than 16 levels, and the mean difference is under
    /// <paramref name="mean"/> levels.</summary>
    private static void AssertNear(byte[] own, byte[] masked, int share, double mean, uint size = Size)
    {
        var (differing, total) = (0, 0L);
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var (a, b) = (TestFrame.Pixel(own, size, x, y), TestFrame.Pixel(masked, size, x, y));
            var difference = Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));
            total += difference;
            if (difference > 16) differing++;
        }
        if (differing >= (int)(size * size) / share || total >= mean * size * size)
            Assert.Fail($"{differing} pixels differ by more than 16 levels, {(double)total / (size * size):0.00} on average.");
    }

    [Test]
    public async Task a_low_sun_throws_a_shadow_far_from_its_caster()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        // World X maps onto the image as in GroundCamera, over 7 units either side.
        var scene = TestFrame.LinearScene(TestFrame.Orthographic(new Vector3(0f, 10f, 10f), Vector3.Zero, 14f));
        scene.Shapes.Add(SdfShape.Plane() with { Material = Matte(0.5f) });
        scene.Shapes.Add(SdfShape.Sphere(new Vector3(0f, 1f, 0f), 0.5f));
        // 12.5° above the horizon: the ray from the ground at X = -4.5 passes through the sphere's
        // center 4.6 units on, so the shadow ray has to select a shape nowhere near where it starts.
        // The shadow is an ellipse 2.3 units either side of there, starting 2.2 units from the sphere.
        scene.Lights.Add(new SdfLight { Direction = new Vector3(4.5f, 1f, 0f) });
        static int Pixel(float worldX) => (int)((worldX / 7f * 0.5f + 0.5f) * Size);

        var pixels = TestFrame.Render(backend, renderer, scene);

        await Assert.That(TestFrame.Pixel(pixels, Size, Pixel(-4.5f), Center)).IsEqualTo((0, 0, 0));
        // Lambert at that elevation is albedo x sin 12.5°, about 0.11 linear.
        await Assert.That(TestFrame.Pixel(pixels, Size, Pixel(4.5f), Center).R).IsGreaterThan(60);
        await Assert.That(TestFrame.Pixel(pixels, Size, Pixel(-1.2f), Center).R).IsGreaterThan(60);
    }

    [Test]
    public async Task faces_lit_straight_along_their_normal_are_not_shadowed_by_themselves()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        // A shadow ray leaving a flat face along its normal reads a field that grows exactly as
        // fast as it travels, so consecutive samples' spheres touch only behind the ray's origin.
        var scene = TestFrame.LinearScene(TestFrame.Orthographic(new Vector3(0f, 6f, 0.01f), Vector3.Zero, 6f));
        scene.Shapes.Add(SdfShape.Box(Matrix4x4.CreateTranslation(-0.9f, 0.5f, 0f), new Vector3(0.6f, 0.5f, 0.6f)) with { Material = Matte(0.5f) });
        scene.Shapes.Add(SdfShape.Cylinder(Matrix4x4.CreateTranslation(0.9f, 0.4f, 0f), 0.6f, 0.4f) with { Material = Matte(0.5f) });
        scene.Lights.Add(new SdfLight { Direction = Vector3.UnitY });
        var shadowed = TestFrame.Render(backend, renderer, scene);
        scene.Tracing = scene.Tracing with { Shadows = false };
        var unshadowed = TestFrame.Render(backend, renderer, scene);

        foreach (var worldX in new[] { -1.3f, -0.9f, -0.5f, 0.6f, 0.9f, 1.2f })
        {
            var x = (int)((worldX / 3f * 0.5f + 0.5f) * Size);
            for (var y = Center - 4; y <= Center + 4; y += 2)
            {
                var lit = TestFrame.Pixel(unshadowed, Size, x, y);
                await Assert.That(lit.R).IsGreaterThan(150);
                await Assert.That(TestFrame.Near(TestFrame.Pixel(shadowed, Size, x, y), lit, 1)).IsTrue();
            }
        }
    }

    [Test]
    public async Task turned_and_scaled_faces_are_shaded_by_their_own_normal()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        // The normal of a hit is each shape's local gradient turned back to world space. Seen and
        // lit straight along a turned face's normal, the face shows Lambert at normal incidence
        // (the albedo) and a rough specular lobe of about 0.01, whatever the turn.
        var turn = Matrix4x4.CreateRotationX(0.7f) * Matrix4x4.CreateRotationZ(0.5f) * Matrix4x4.CreateRotationY(0.3f);
        var face = Vector3.TransformNormal(Vector3.UnitY, turn);
        var center = new Vector3(0f, 1f, 0f);
        foreach (var kind in new[] { SdfShapeKind.Box, SdfShapeKind.Cylinder })
        {
            var place = Matrix4x4.CreateScale(1.3f) * turn * Matrix4x4.CreateTranslation(center);
            var shape = kind == SdfShapeKind.Box
                ? SdfShape.Box(place, new Vector3(1f, 0.4f, 1f))
                : SdfShape.Cylinder(place, 1f, 0.4f);
            var scene = TestFrame.LinearScene(TestFrame.Orthographic(center + face * 6f, center, 3f));
            scene.Shapes.Add(shape with { Material = Matte(0.5f) });
            scene.Lights.Add(new SdfLight { Direction = face });
            var pixels = TestFrame.Render(backend, renderer, scene);

            var expected = TestFrame.Encode(new Vector3(0.51f));
            await Assert.That(TestFrame.Near(TestFrame.Pixel(pixels, Size, Center, Center), expected, 3)).IsTrue();
            await Assert.That(TestFrame.Near(TestFrame.Pixel(pixels, Size, Center + 10, Center - 7), expected, 3)).IsTrue();
        }
    }

    [Test]
    public async Task the_penumbra_reads_nothing_the_shadow_selection_leaves_out()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, OwnShadows(), Size, Size);
        // A soft light: each shadow ray selects shapes by a wide cone, and the penumbra, which is
        // estimated between samples rather than at them, spans many pixels.
        var scene = TestFrame.LinearScene(GroundCamera());
        scene.Tracing = scene.Tracing with { ShadowSharpness = 4f };
        scene.Shapes.Add(SdfShape.Plane() with { Material = Matte(0.5f) });
        scene.Shapes.Add(SdfShape.Box(Matrix4x4.CreateRotationY(0.6f) * Matrix4x4.CreateTranslation(-0.8f, 0.5f, 0f), new Vector3(0.4f)));
        scene.Shapes.Add(SdfShape.Capsule(Matrix4x4.CreateTranslation(1f, 0.8f, 0.3f), 0.06f, 0.6f));
        scene.Lights.Add(new SdfLight { Direction = new Vector3(-0.5f, 0.7f, -0.4f) });
        var selected = TestFrame.Render(backend, renderer, scene);

        // Every ray keeps an intersection, and more of them than a ray may select make every ray
        // fold the whole list. A sphere around everything leaves the field as it was.
        for (var i = 0; i < 33; i++)
            scene.Shapes.Add(SdfShape.Sphere(Vector3.Zero, 1000f) with { Operation = SdfOperation.Intersection });
        var unselected = TestFrame.Render(backend, renderer, scene);

        // A shape left out lengthens steps, so the samples land elsewhere and penumbra pixels move
        // a few levels either way. A shape the penumbra needed would lighten them all: a cone half
        // as wide lightens this frame by 1,100 levels in total, a quarter as wide by 3,100.
        var penumbra = 0;
        var lightening = 0;
        var mostLightened = 0;
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var pixel = TestFrame.Pixel(selected, Size, x, y);
                if (pixel.R is > 30 and < 150) penumbra++;
                var difference = pixel.R - TestFrame.Pixel(unselected, Size, x, y).R;
                lightening += difference;
                mostLightened = Math.Max(mostLightened, difference);
            }
        }
        await Assert.That(penumbra).IsGreaterThan(100);
        await Assert.That(lightening).IsLessThan(600);
        await Assert.That(mostLightened).IsLessThan(32);
    }

    [Test]
    public async Task a_point_light_reaches_exactly_as_far_as_its_range()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        var scene = TestFrame.LinearScene(GroundCamera());
        scene.Shapes.Add(SdfShape.Plane() with { Material = Matte(0.5f) });
        var light = new SdfLight { Type = SdfLightType.Point, Position = new Vector3(0f, 1f, 0f), Range = 2f };
        scene.Lights.Add(light);
        var beyond = GroundPixel(2.5f);

        var ranged = TestFrame.Render(backend, renderer, scene);
        await Assert.That(TestFrame.Pixel(ranged, Size, Center, Center).R).IsGreaterThan(120);
        await Assert.That(TestFrame.Pixel(ranged, Size, beyond, Center)).IsEqualTo((0, 0, 0));

        light.Range = 0f;
        var unbounded = TestFrame.Render(backend, renderer, scene);
        await Assert.That(TestFrame.Pixel(unbounded, Size, beyond, Center).R).IsGreaterThan(20);
    }

    [Test]
    public async Task ambient_occlusion_darkens_a_crease_and_leaves_open_ground_alone()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        var scene = TestFrame.LinearScene(GroundCamera());
        var white = Vector3.One;
        scene.Sky = new SdfSky { Zenith = white, Horizon = white, Ground = white };
        scene.Shapes.Add(SdfShape.Plane() with { Material = Matte(0.5f) });
        scene.Shapes.Add(SdfShape.Box(Matrix4x4.CreateTranslation(0f, 0.5f, 0f), new Vector3(0.5f)) with { Material = Matte(0.5f) });
        // Ground three centimetres from the box's wall, and ground with nothing near it.
        var crease = GroundPixel(0.53f);
        var open = GroundPixel(2.5f);

        var occluded = TestFrame.Render(backend, renderer, scene);
        scene.Tracing = scene.Tracing with { AmbientOcclusion = 0f };
        var plain = TestFrame.Render(backend, renderer, scene);

        await Assert.That(TestFrame.Pixel(plain, Size, crease, Center).R - TestFrame.Pixel(occluded, Size, crease, Center).R)
            .IsGreaterThan(20);
        await Assert.That(TestFrame.Near(TestFrame.Pixel(plain, Size, open, Center), TestFrame.Pixel(occluded, Size, open, Center), 1))
            .IsTrue();
    }

    [Test]
    [Arguments(0.1f)]
    [Arguments(10f)]
    public async Task ambient_occlusion_reaches_as_far_as_the_scene_is_built(float scale)
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        // The crease test's scene and camera, scaled: with the reach scaled alike, the crease
        // darkens as it does at a metre.
        var white = Vector3.One;
        var scene = TestFrame.LinearScene(new SdfCamera
        {
            View = Matrix4x4.CreateLookAt(new Vector3(0f, 6f, 6f) * scale, Vector3.Zero, Vector3.UnitY),
            Projection = Matrix4x4.CreateOrthographic(6f * scale, 6f * scale, 0.1f * scale, 30f * scale),
        });
        scene.Sky = new SdfSky { Zenith = white, Horizon = white, Ground = white };
        scene.Shapes.Add(SdfShape.Plane() with { Material = Matte(0.5f) });
        scene.Shapes.Add(SdfShape.Box(Matrix4x4.CreateTranslation(0f, 0.5f * scale, 0f), new Vector3(0.5f * scale)) with { Material = Matte(0.5f) });
        var crease = GroundPixel(0.53f);
        var open = GroundPixel(2.5f);

        scene.Tracing = scene.Tracing with { AmbientOcclusionReach = 0.13f * scale };
        var occluded = TestFrame.Render(backend, renderer, scene);
        scene.Tracing = scene.Tracing with { AmbientOcclusionReach = 0.13f };
        var unscaled = TestFrame.Render(backend, renderer, scene);
        scene.Tracing = scene.Tracing with { AmbientOcclusion = 0f };
        var plain = TestFrame.Render(backend, renderer, scene);

        var lit = TestFrame.Pixel(plain, Size, crease, Center).R;
        await Assert.That(lit - TestFrame.Pixel(occluded, Size, crease, Center).R).IsGreaterThan(20);
        await Assert.That(TestFrame.Near(TestFrame.Pixel(plain, Size, open, Center), TestFrame.Pixel(occluded, Size, open, Center), 1)).IsTrue();
        // Ground 0.3 of the box's size from its wall is out of reach, as at a metre.
        var aside = GroundPixel(0.8f);
        await Assert.That(TestFrame.Near(TestFrame.Pixel(plain, Size, aside, Center), TestFrame.Pixel(occluded, Size, aside, Center), 2)).IsTrue();
        // The default reach is wrong at either scale: ten times larger it no longer reaches the
        // wall from the crease, ten times smaller it darkens ground well away from it.
        if (scale > 1f) await Assert.That(lit - TestFrame.Pixel(unscaled, Size, crease, Center).R).IsLessThanOrEqualTo(5);
        else await Assert.That(TestFrame.Pixel(plain, Size, aside, Center).R - TestFrame.Pixel(unscaled, Size, aside, Center).R).IsGreaterThan(5);
    }

    [Test]
    public async Task the_scene_switch_presents_black_and_retracts_its_pass()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        var switches = new FeatureSwitches();
        using var renderer = TestFrame.Renderer(backend, switches, Size, Size);
        var scene = TestFrame.LinearScene(TestFrame.Perspective(new Vector3(0f, 0f, 5f), Vector3.Zero));
        scene.Shapes.Add(SdfShape.Sphere(Vector3.Zero, 1f) with { Material = TestFrame.Emissive(1f, 0.25f, 0f) });

        var on = TestFrame.Render(backend, renderer, scene).ToArray();
        await Assert.That(TestFrame.Near(TestFrame.Pixel(on, Size, Center, Center), TestFrame.Encode(new Vector3(1f, 0.25f, 0f)), 1)).IsTrue();
        await Assert.That(renderer.LastPassNames.SequenceEqual(["Sdf.Scene", "Sdf.Composite"])).IsTrue();

        switches.Set(SdfFeatures.Scene.Id, false);
        var off = TestFrame.Render(backend, renderer, scene);
        await Assert.That(off.Where((_, i) => i % 4 != 3).Max()).IsEqualTo((byte)0);
        await Assert.That(renderer.LastPassNames.SequenceEqual(["Sdf.Composite"])).IsTrue();
        await Assert.That(renderer.Pipeline.Find<SdfSceneFeature>()!.ShapeCount).IsEqualTo(0);

        switches.Set(SdfFeatures.Scene.Id, true);
        await Assert.That(TestFrame.Render(backend, renderer, scene).AsSpan().SequenceEqual(on)).IsTrue();
    }

    [Test]
    public async Task rejected_scenes_throw_and_leave_the_renderer_usable()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        var camera = TestFrame.Perspective(new Vector3(0f, 0f, 5f), Vector3.Zero);

        var crowded = TestFrame.LinearScene(camera);
        for (var i = 0; i <= SdfRenderer.MaxShapes; i++) crowded.Shapes.Add(SdfShape.Sphere(new Vector3(i, 0f, 0f), 0.4f));
        await Assert.That(() => renderer.RenderFrame(crowded)).Throws<ArgumentException>();

        var bright = TestFrame.LinearScene(camera);
        for (var i = 0; i <= SdfRenderer.MaxLights; i++) bright.Lights.Add(new SdfLight());
        await Assert.That(() => renderer.RenderFrame(bright)).Throws<ArgumentException>();

        var stretched = TestFrame.LinearScene(camera);
        stretched.Shapes.Add(SdfShape.Box(Matrix4x4.CreateScale(1f, 3f, 1f), Vector3.One));
        await Assert.That(() => renderer.RenderFrame(stretched)).Throws<ArgumentException>();

        var blind = TestFrame.LinearScene(default);
        await Assert.That(() => renderer.RenderFrame(blind)).Throws<ArgumentException>();

        SdfScene Placing(SdfShape shape, SdfInstance instance)
        {
            var placing = TestFrame.LinearScene(camera);
            var group = new SdfShapeGroup();
            group.Shapes.Add(shape);
            placing.Groups.Add(group);
            placing.Instances.Add(instance);
            return placing;
        }
        var sphere = SdfShape.Sphere(Vector3.Zero, 0.5f);
        await Assert.That(() => renderer.RenderFrame(Placing(sphere, new SdfInstance(1, Matrix4x4.Identity)))).Throws<ArgumentException>();
        await Assert.That(() => renderer.RenderFrame(Placing(sphere, new SdfInstance(0, Matrix4x4.CreateScale(1f, 2f, 1f))))).Throws<ArgumentException>();
        await Assert.That(() => renderer.RenderFrame(Placing(SdfShape.Plane(), new SdfInstance(0, Matrix4x4.Identity)))).Throws<ArgumentException>();

        var valid = TestFrame.LinearScene(camera);
        valid.Shapes.Add(SdfShape.Sphere(Vector3.Zero, 1f) with { Material = TestFrame.Emissive(0f, 1f, 0f) });
        var pixels = TestFrame.Render(backend, renderer, valid);
        await Assert.That(TestFrame.Pixel(pixels, Size, Center, Center)).IsEqualTo((0, 255, 0));
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    [Arguments(false, true)]
    public async Task instances_draw_as_their_shapes_copied_into_place_where_their_groups_stand_apart(bool probes, bool reflections)
    {
        // Groups farther apart, from each other and from the ground, than any blend reaches: there a
        // hard union is the smooth one, and a group's subtraction carves nothing of another, so
        // instancing should change only where the grid's steps land. (Copied into the scene, a
        // blob nearer the ground would blend into it; an instance never blends with the scene.)
        var blob = new SdfShapeGroup();
        blob.Shapes.Add(SdfShape.Sphere(new Vector3(0f, 0.6f, 0f), 0.3f) with { Smoothness = 0.15f, Material = new SdfMaterial(new Vector3(0.9f, 0.3f, 0.2f), 0.5f) });
        blob.Shapes.Add(SdfShape.Box(Matrix4x4.CreateTranslation(0.25f, 0.45f, 0f), new Vector3(0.15f), 0.02f) with { Smoothness = 0.15f, Material = new SdfMaterial(new Vector3(0.2f, 0.6f, 0.9f), 0.4f) });
        var post = new SdfShapeGroup();
        post.Shapes.Add(SdfShape.Capsule(Matrix4x4.CreateTranslation(0f, 0.4f, 0f), 0.12f, 0.3f) with { Material = new SdfMaterial(new Vector3(0.8f), 0.3f, 1f) });
        post.Shapes.Add(SdfShape.Sphere(new Vector3(0.1f, 0.55f, 0.1f), 0.08f) with { Operation = SdfOperation.Subtraction, Smoothness = 0.03f });

        SdfScene Scene(bool instanced)
        {
            var scene = new SdfScene { Camera = TestFrame.Perspective(new Vector3(0f, 2.2f, 4f), new Vector3(0f, 0.3f, 0f)) };
            scene.Shapes.Add(SdfShape.Plane() with { Material = Matte(0.7f) });
            if (instanced) scene.Groups.AddRange([blob, post]);
            for (var i = 0; i < 12; i++)
            {
                var scale = 0.8f + 0.05f * i;
                var place = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateRotationY(0.7f * i)
                    * Matrix4x4.CreateTranslation(-1.8f + 1.2f * (i % 4), 0f, -1.5f + 1.2f * (i / 4));
                if (instanced) scene.Instances.Add(new SdfInstance(i % 2, place));
                // An instance scales its group's blends with it; a copy's are the scene's own.
                else foreach (var shape in (i % 2 == 0 ? blob : post).Shapes)
                    scene.Shapes.Add(shape with { Transform = shape.Transform * place, Smoothness = shape.Smoothness * scale });
            }
            scene.Lights.Add(new SdfLight { Direction = new Vector3(0.5f, 0.9f, 0.35f), Intensity = 2f });
            scene.Gi = new SdfGi { Enabled = probes, BoundsMin = new Vector3(-3f, -0.5f, -3f), BoundsMax = new Vector3(3f, 2.5f, 3f), ProbeSpacing = 1f };
            scene.Reflections = new SdfReflections { Enabled = reflections };
            return scene;
        }

        // Every instanced program against the list program of the copies: scene, reflections,
        // probes with reflections, the G-buffer and its ambient pass, and the probe trace.
        byte[] Draw(bool instanced)
        {
            using var backend = TestFrame.Backend(Size)!;
            using var renderer = TestFrame.Renderer(backend, OwnShadows(), Size, Size);
            var scene = Scene(instanced);
            byte[] pixels = [];
            // Long enough for the probes to settle.
            for (var frame = 0; frame < (probes ? 60 : 1); frame++) pixels = TestFrame.Render(backend, renderer, scene);
            var feature = renderer.Pipeline.Find<SdfSceneFeature>()!;
            if (feature.UsedGrid != instanced || feature.InstanceCount != (instanced ? 12 : 0) || feature.UsedProbes != probes
                || renderer.Pipeline.Find<SdfGiFeature>()!.TracedInstances != (instanced && probes))
                throw new InvalidOperationException("The frame ran the wrong programs.");
            return pixels;
        }

        if (TestFrame.Backend(Size) is not { } probe) return;
        probe.Dispose();
        var copied = Draw(instanced: false);
        var placed = Draw(instanced: true);
        var differing = 0;
        var largest = 0;
        for (var y = 0; y < Size; y++)
        for (var x = 0; x < Size; x++)
        {
            var (a, b) = (TestFrame.Pixel(copied, Size, x, y), TestFrame.Pixel(placed, Size, x, y));
            var difference = Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));
            largest = Math.Max(largest, difference);
            if (difference > 4) differing++;
        }
        // The same allowance as the grid's against the list's.
        await Assert.That(differing).IsLessThan((int)(Size * Size) / 100);
        await Assert.That(largest).IsLessThan(48);
    }

    [Test]
    public async Task groups_no_instance_places_and_instances_of_an_empty_group_draw_nothing()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        var feature = renderer.Pipeline.Find<SdfSceneFeature>()!;
        SdfScene Scene()
        {
            var scene = new SdfScene { Camera = TestFrame.Perspective(new Vector3(0f, 2f, 4f), new Vector3(0f, 0.5f, 0f)) };
            scene.Shapes.Add(SdfShape.Plane() with { Material = Matte(0.7f) });
            scene.Shapes.Add(SdfShape.Sphere(new Vector3(0f, 0.5f, 0f), 0.5f) with { Material = Matte(0.4f) });
            scene.Lights.Add(new SdfLight { Direction = new Vector3(0.5f, 0.9f, 0.35f), Intensity = 2f });
            return scene;
        }
        var bare = TestFrame.Render(backend, renderer, Scene());

        // Groups alone change nothing: the same programs, the same pixels.
        var grouped = Scene();
        var unplaced = new SdfShapeGroup();
        unplaced.Shapes.Add(SdfShape.Box(Matrix4x4.Identity, new Vector3(0.6f)) with { Material = Matte(0.9f) });
        grouped.Groups.AddRange([unplaced, new SdfShapeGroup()]);
        var groupedPixels = TestFrame.Render(backend, renderer, grouped);
        await Assert.That(feature.UsedGrid).IsFalse();
        await Assert.That(groupedPixels.AsSpan().SequenceEqual(bare)).IsTrue();

        // An instance of the empty group runs the instanced programs and adds nothing to them.
        grouped.Instances.Add(new SdfInstance(1, Matrix4x4.CreateTranslation(0f, 0.5f, 0f)));
        var empty = TestFrame.Render(backend, renderer, grouped);
        await Assert.That(feature.UsedGrid).IsTrue();
        await Assert.That(feature.InstanceCount).IsEqualTo(1);
        var differing = 0;
        for (var y = 0; y < Size; y++)
        for (var x = 0; x < Size; x++)
        {
            var (a, b) = (TestFrame.Pixel(bare, Size, x, y), TestFrame.Pixel(empty, Size, x, y));
            if (!TestFrame.Near(a, b, 4)) differing++;
        }
        // Only where the grid's steps land differently.
        await Assert.That(differing).IsLessThan((int)(Size * Size) / 100);
    }

    [Test]
    public async Task the_same_group_shapes_split_differently_are_packed_again()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        var scene = TestFrame.LinearScene(TestFrame.Orthographic(new Vector3(0f, 0f, 6f), Vector3.Zero, 6f));
        var right = SdfShape.Sphere(new Vector3(1f, 0f, 0f), 0.5f) with { Material = TestFrame.Emissive(0f, 1f, 0f) };
        var placed = new SdfShapeGroup();
        placed.Shapes.AddRange([SdfShape.Sphere(new Vector3(-1f, 0f, 0f), 0.5f) with { Material = TestFrame.Emissive(1f, 0f, 0f) }, right]);
        var unplaced = new SdfShapeGroup();
        scene.Groups.AddRange([placed, unplaced]);
        scene.Instances.Add(new SdfInstance(0, Matrix4x4.Identity));
        var both = TestFrame.Render(backend, renderer, scene);
        await Assert.That(TestFrame.Pixel(both, Size, GroundPixel(1f), Center)).IsEqualTo((0, 255, 0));

        // The groups' shapes, end to end, are those of the frame before.
        placed.Shapes.Remove(right);
        unplaced.Shapes.Add(right);
        var left = TestFrame.Render(backend, renderer, scene);
        await Assert.That(TestFrame.Pixel(left, Size, GroundPixel(-1f), Center)).IsEqualTo((255, 0, 0));
        await Assert.That(TestFrame.Pixel(left, Size, GroundPixel(1f), Center)).IsEqualTo((0, 0, 255));
    }

    [Test]
    public async Task resize_traces_the_same_view_at_the_new_size()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        var scene = TestFrame.LinearScene(TestFrame.Perspective(new Vector3(0f, 0f, 5f), Vector3.Zero));
        scene.Shapes.Add(SdfShape.Sphere(Vector3.Zero, 1f) with { Material = TestFrame.Emissive(1f, 0f, 0f) });
        renderer.RenderFrame(scene);

        const uint Small = 40;
        backend.Resize(Small, Small);
        renderer.Resize(Small, Small);
        renderer.RenderFrame(scene);
        var pixels = backend.ReadbackColor(out var width, out var height);

        await Assert.That(width).IsEqualTo(Small);
        await Assert.That(height).IsEqualTo(Small);
        await Assert.That(TestFrame.Pixel(pixels, Small, (int)Small / 2, (int)Small / 2)).IsEqualTo((255, 0, 0));
        await Assert.That(TestFrame.Pixel(pixels, Small, 1, 1)).IsEqualTo(TestFrame.Encode(TestFrame.SkyBlue));
        await Assert.That(renderer.AspectRatio).IsEqualTo(1f);
    }

    [Test]
    public async Task the_feature_listing_matches_what_the_renderer_declares()
    {
        var listed = new FeatureSwitches();
        SdfFeatures.DeclareAll(listed);
        await Assert.That(listed.Definitions.Count).IsEqualTo(SdfFeatures.All.Count);
        await Assert.That(listed.IsEnabled(SdfFeatures.Scene.Id)).IsTrue();

        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        await Assert.That(renderer.Pipeline.Features.Select(feature => feature.Definition).SequenceEqual(SdfFeatures.All)).IsTrue();
    }
}
