using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Checks CPU Forward+ binning against an inclusion oracle and GPU binning against the
/// CPU, list for list.</summary>
/// <remarks>Every in-range point must keep its light in the froxel's list; separate checks reject lists
/// that hold every light, and hold the lists to the masks they replaced (#553). Attenuation is exactly
/// zero outside range, so culling on/off images must match exactly.</remarks>
public class LightCullingTests
{
    public enum ProjectionCase
    {
        Perspective,
        Orthographic,
        OffCenterOrthographic,
        OffCenterPerspective,
        JitteredPerspective,
    }

    private const uint Size = 128;

    private static IReadbackRenderer? TryCreateHeadlessOrSkip()
    {
        try
        {
            return TestBackend.CreateHeadless(Size, Size);
        }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter available on this host: {error.Message}");
            return null;
        }
    }

    // ---- CPU: the twin against brute force -------------------------------------------------

    private static (ClusterGrid Grid, float[] SliceDepths, CullLightGpu[] Lights) Fixture(
        int lightCount, int seed, ProjectionCase projectionKind = ProjectionCase.Perspective, uint width = 320, uint height = 240)
    {
        const float near = 0.1f;
        const float far = 50f;
        var projection = Projection(projectionKind, width / (float)height, near, far);
        var grid = ClusterGrid.For(projection, width, height, near, far);
        var depths = new float[ClusterBinning.ZSlices + 1];
        ClusterBinning.FillSliceDepths(near, far, depths);

        // View space: the camera is at the origin looking down −Z, so a light in front of it has
        // a negative Z. Spread them over the depth range the slices cover.
        var random = new Random(seed);
        var lights = new CullLightGpu[lightCount];
        for (var i = 0; i < lightCount; i++)
        {
            var depth = 0.5f + (float)random.NextDouble() * 25f;
            lights[i] = new CullLightGpu
            {
                ViewPositionRange = new Vector4(
                    ((float)random.NextDouble() * 2f - 1f) * depth,
                    ((float)random.NextDouble() * 2f - 1f) * depth,
                    -depth,
                    0.5f + (float)random.NextDouble() * 4f),
                Slot = (uint)i,
            };
        }
        return (grid, depths, lights);
    }

    /// <summary>A point inside the froxel, parameterised over its pixel rect and its slice.</summary>
    private static Vector3 PointInFroxel(
        in ClusterGrid grid, in Matrix4x4 inverseProjection, ReadOnlySpan<float> depths,
        int tileX, int tileY, int slice, float u, float v, float w)
    {
        var x = MathF.Min((tileX + u) * ClusterBinning.TileSize, grid.Width);
        var y = MathF.Min((tileY + v) * ClusterBinning.TileSize, grid.Height);
        var depth = depths[slice] + (depths[slice + 1] - depths[slice]) * w;

        var ndcX = x / grid.Width * 2f - 1f;
        var ndcY = 1f - y / grid.Height * 2f;
        return UnprojectAtDepth(inverseProjection, new Vector2(ndcX, ndcY), depth);
    }

    private static Vector3 UnprojectAtDepth(in Matrix4x4 inverseProjection, Vector2 ndc, float depth)
    {
        // Independently intersect the full inverse-projected clip ray with z = -depth.
        var nearClip = Vector4.Transform(new Vector4(ndc, 0f, 1f), inverseProjection);
        var farClip = Vector4.Transform(new Vector4(ndc, 1f, 1f), inverseProjection);
        var near = new Vector3(nearClip.X, nearClip.Y, nearClip.Z) / nearClip.W;
        var far = new Vector3(farClip.X, farClip.Y, farClip.Z) / farClip.W;
        return Vector3.Lerp(near, far, (-depth - near.Z) / (far.Z - near.Z));
    }

    internal static Matrix4x4 Projection(ProjectionCase kind, float aspect, float near, float far) => kind switch
    {
        ProjectionCase.Perspective => PbrMath.Perspective(MathF.PI / 3f, aspect, near, far),
        ProjectionCase.Orthographic => PbrMath.Orthographic(12f, aspect, near, far),
        ProjectionCase.OffCenterOrthographic => PbrMath.OrthographicOffCenter(-4f * aspect, 8f * aspect, -5f, 7f, near, far),
        ProjectionCase.OffCenterPerspective => Matrix4x4.CreatePerspectiveOffCenter(-0.4f * near * aspect, 0.8f * near * aspect,
            -0.55f * near, 0.65f * near, near, far),
        ProjectionCase.JitteredPerspective => AntiAliasingMath.JitterProjection(PbrMath.Perspective(MathF.PI / 3f, aspect, near, far),
            new Vector2(0.35f, -0.4f), Size, Size),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown projection case."),
    };

    [Test]
    [Arguments(ProjectionCase.Perspective)]
    [Arguments(ProjectionCase.Orthographic)]
    [Arguments(ProjectionCase.OffCenterOrthographic)]
    [Arguments(ProjectionCase.OffCenterPerspective)]
    [Arguments(ProjectionCase.JitteredPerspective)]
    public async Task every_light_that_reaches_a_froxel_is_in_its_list(ProjectionCase projectionKind)
    {
        var (grid, depths, lights) = Fixture(lightCount: 40, seed: 1, projectionKind);
        var projection = Projection(projectionKind, grid.Width / (float)grid.Height, grid.Near, grid.Far);
        await Assert.That(Matrix4x4.Invert(projection, out var inverseProjection)).IsTrue();
        var starts = new int[grid.FroxelCount + 1];
        var slots = new List<ushort>();
        ClusterBinning.Bin(grid, depths, lights, starts, slots);

        var proved = 0;
        for (var froxel = 0; froxel < grid.FroxelCount; froxel++)
        {
            var tileX = froxel % grid.TilesX;
            var tileY = froxel / grid.TilesX % grid.TilesY;
            var slice = froxel / (grid.TilesX * grid.TilesY);
            for (var i = 0; i < lights.Length; i++)
            {
                var centre = new Vector3(
                    lights[i].ViewPositionRange.X, lights[i].ViewPositionRange.Y, lights[i].ViewPositionRange.Z);
                var range = lights[i].ViewPositionRange.W;
                var reaches = false;
                for (var s = 0; s < 27 && !reaches; s++)
                {
                    var point = PointInFroxel(
                        grid, inverseProjection, depths, tileX, tileY, slice, s % 3 * 0.5f, s / 3 % 3 * 0.5f, s / 9 * 0.5f);
                    reaches = Vector3.DistanceSquared(point, centre) <= range * range;
                }
                if (!reaches) continue;

                proved++;
                if (!slots.GetRange(starts[froxel], starts[froxel + 1] - starts[froxel]).Contains((ushort)i))
                    throw new InvalidOperationException(
                        $"Froxel {froxel} (tile {tileX},{tileY} slice {slice}) contains a point within range of " +
                        $"light {i} at {centre} r={range}, but its list leaves it out.");
            }
        }
        // The fixture actually exercises the claim rather than finding no overlaps at all.
        await Assert.That(proved).IsGreaterThan(200);
    }

    [Test]
    [Arguments(ProjectionCase.Perspective)]
    [Arguments(ProjectionCase.Orthographic)]
    [Arguments(ProjectionCase.OffCenterOrthographic)]
    [Arguments(ProjectionCase.OffCenterPerspective)]
    [Arguments(ProjectionCase.JitteredPerspective)]
    public async Task binning_culls_rather_than_listing_every_light(ProjectionCase projectionKind)
    {
        var (grid, depths, lights) = Fixture(lightCount: 40, seed: 2, projectionKind);
        var starts = new int[grid.FroxelCount + 1];
        ClusterBinning.Bin(grid, depths, lights, starts, []);

        var set = (long)starts[grid.FroxelCount];
        var empty = 0;
        for (var froxel = 0; froxel < grid.FroxelCount; froxel++)
            if (starts[froxel + 1] == starts[froxel]) empty++;
        var average = set / (double)grid.FroxelCount;

        // Something is bound somewhere, the average froxel sees a small fraction of the lights,
        // and a real share of froxels see none at all. Loose bounds on purpose: the claim is that
        // binning discriminates, not that it produces one particular occupancy.
        await Assert.That(set).IsGreaterThan(0);
        await Assert.That(average).IsLessThan(lights.Length / 4.0);
        await Assert.That(empty).IsGreaterThan(grid.FroxelCount / 8);
    }

    /// <summary>Lights placed to strain the bound: crowded on one spot, across the near plane, around the camera,
    /// behind it, across and beyond the far plane, beside the frustum, tiny, and at random.</summary>
    private static CullLightGpu[] StrainingLights(int seed)
    {
        var random = new Random(seed);
        var lights = new List<CullLightGpu>();
        void Add(Vector3 centre, float range) =>
            lights.Add(new CullLightGpu { ViewPositionRange = new Vector4(centre, range), Slot = (uint)lights.Count });
        for (var i = 0; i < 16; i++) Add(new Vector3(0.5f, -0.3f, -6f), 2.5f);
        Add(new Vector3(0.1f, 0.2f, -0.05f), 0.3f);
        Add(Vector3.Zero, 4f);
        Add(new Vector3(0f, 0f, 5f), 3f);
        Add(new Vector3(0f, 0f, -55f), 8f);
        Add(new Vector3(0f, 0f, -80f), 10f);
        Add(new Vector3(60f, 0f, -10f), 5f);
        Add(new Vector3(-1f, 0.5f, -25f), 0.01f);
        Add(Vector3.Zero, ClusterBinning.UnboundedRange);
        while (lights.Count < 64)
        {
            var depth = 0.2f + (float)random.NextDouble() * 45f;
            Add(new Vector3(((float)random.NextDouble() * 2.4f - 1.2f) * depth, ((float)random.NextDouble() * 2.4f - 1.2f) * depth, -depth),
                0.05f + (float)random.NextDouble() * 12f);
        }
        return lights.ToArray();
    }

    /// <summary>The list buffer is sized between frames from <see cref="ClusterBinning.SlotBound"/>, so a frame whose
    /// lists held more would have to drop a light: the bound holds light by light, for the test binning lists by and
    /// for the slightly wider one the compute pass counts by, and the words it gives hold every list.</summary>
    [Test]
    [Arguments(ProjectionCase.Perspective)]
    [Arguments(ProjectionCase.Orthographic)]
    [Arguments(ProjectionCase.OffCenterOrthographic)]
    [Arguments(ProjectionCase.OffCenterPerspective)]
    [Arguments(ProjectionCase.JitteredPerspective)]
    public async Task the_slot_bound_is_never_below_what_binning_lists(ProjectionCase projectionKind)
    {
        var tightest = double.MaxValue;
        for (var seed = 1; seed <= 6; seed++)
        {
            var (grid, depths, _) = Fixture(0, seed, projectionKind, width: 333, height: 197);
            var lights = StrainingLights(seed);
            var starts = new int[grid.FroxelCount + 1];
            ClusterBinning.Bin(grid, depths, lights, starts, []);
            foreach (var light in lights)
            {
                // The compute pass counts with its squared range 1.0001 times wider than the test it lists by.
                var wider = light with { ViewPositionRange = light.ViewPositionRange with { W = light.ViewPositionRange.W * 1.0001f } };
                var reached = new int[grid.FroxelCount + 1];
                ClusterBinning.Bin(grid, depths, [wider], reached, []);
                var bound = ClusterBinning.SlotBound(grid, depths, [light]);
                if (bound < reached[grid.FroxelCount])
                    throw new InvalidOperationException(
                        $"Light {light.Slot} at {light.ViewPositionRange} reaches {reached[grid.FroxelCount]} froxels, over its bound of {bound}.");
            }

            var listed = starts[grid.FroxelCount];
            var total = ClusterBinning.SlotBound(grid, depths, lights);
            var words = 0L;
            for (var froxel = 0; froxel < grid.FroxelCount; froxel++)
                words += FroxelLightLayout.SlotWords(starts[froxel + 1] - starts[froxel]);
            await Assert.That(total).IsGreaterThanOrEqualTo(listed);
            await Assert.That(FroxelLightLayout.SlotWordsBound(total, grid.FroxelCount)).IsGreaterThanOrEqualTo(words);
            await Assert.That(total).IsLessThan((long)grid.FroxelCount * lights.Length);
            tightest = Math.Min(tightest, total / (double)listed);
        }
        // A bound, not every froxel for every light: what it reserves stays within a few times what the lists take.
        await Assert.That(tightest).IsLessThan(8.0);
    }

    [Test]
    [Arguments(ProjectionCase.Perspective)]
    [Arguments(ProjectionCase.Orthographic)]
    [Arguments(ProjectionCase.OffCenterOrthographic)]
    [Arguments(ProjectionCase.OffCenterPerspective)]
    [Arguments(ProjectionCase.JitteredPerspective)]
    public async Task view_depth_mapping_matches_full_matrix_projection_and_unprojection(ProjectionCase projectionKind)
    {
        const float near = 0.1f;
        const float far = 50f;
        var projection = Projection(projectionKind, 4f / 3f, near, far);
        await Assert.That(Matrix4x4.Invert(projection, out var inverse)).IsTrue();
        await Assert.That(ViewDepthMapping.TryCreate(projection, out var mapping, out var actualNear, out var actualFar)).IsTrue();
        await Assert.That(actualNear).IsEqualTo(near).Within(1e-5f);
        await Assert.That(actualFar).IsEqualTo(far).Within(0.01f);

        foreach (var ndc in new[] { new Vector2(-1, -1), new Vector2(1, -1), new Vector2(-1, 1), new Vector2(1, 1), new Vector2(0.2f, -0.3f) })
        foreach (var depth in new[] { near, 0.75f, 5f, far })
        {
            var mapped = mapping.AtDepth(ndc, depth);
            var expected = UnprojectAtDepth(inverse, ndc, depth);
            var tolerance = 2e-5f * MathF.Max(1f, depth);
            await Assert.That(Vector3.Distance(mapped, expected)).IsLessThan(tolerance);
            var clip = Vector4.Transform(new Vector4(mapped, 1), projection);
            await Assert.That(clip.X / clip.W).IsEqualTo(ndc.X).Within(2e-5f);
            await Assert.That(clip.Y / clip.W).IsEqualTo(ndc.Y).Within(2e-5f);
            await Assert.That(mapped.Z).IsEqualTo(-depth);
        }
    }

    [Test]
    public async Task invalid_or_unsupported_projections_are_rejected_before_binning()
    {
        var finite = Projection(ProjectionCase.Perspective, 1, 0.1f, 50f);
        var singular = finite;
        singular.M11 = 0;
        var nan = finite;
        nan.M22 = float.NaN;
        var infinite = finite;
        infinite.M31 = float.PositiveInfinity;
        var shear = finite;
        shear.M12 = 0.2f;
        var projective = finite;
        projective.M14 = 0.1f;
        var coefficientOverflow = finite;
        coefficientOverflow.M11 = float.Epsilon;
        var endpointOverflow = finite;
        endpointOverflow.M11 = 1e-38f;
        var ratioOverflow = Projection(ProjectionCase.Orthographic, 1, 0.1f, 50f);
        ratioOverflow.M33 = -1e-20f;
        ratioOverflow.M43 = -1e-40f;
        foreach (var (name, projection) in new[]
        {
            ("singular", singular), ("NaN", nan), ("infinite coefficient", infinite),
            ("XY shear", shear), ("XY-dependent perspective divide", projective),
            ("unbounded far plane", Projection(ProjectionCase.Perspective, 1, 0.1f, float.PositiveInfinity)),
            ("mapping coefficient overflow", coefficientOverflow), ("far endpoint overflow", endpointOverflow),
            ("finite depth range with overflowing ratio", ratioOverflow),
        })
        {
            if (ViewDepthMapping.TryCreate(projection, out _, out _, out _))
                throw new InvalidOperationException($"Accepted unsupported {name} projection.");
            await Assert.That(() => ClusterGrid.For(projection, Size, Size, 0.1f, 50f)).Throws<ArgumentException>();
        }
    }

    [Test]
    public async Task orthographic_tiles_keep_their_xy_bounds_at_every_depth()
    {
        var (grid, depths, _) = Fixture(0, 1, projectionKind: ProjectionCase.OffCenterOrthographic, width: 97, height: 65);
        for (var y = 0; y < grid.TilesY; y++)
        for (var x = 0; x < grid.TilesX; x++)
        {
            ClusterBinning.FroxelBounds(grid, depths, x, y, 0, out var firstMin, out var firstMax);
            for (var slice = 1; slice < ClusterBinning.ZSlices; slice++)
            {
                ClusterBinning.FroxelBounds(grid, depths, x, y, slice, out var min, out var max);
                await Assert.That(new Vector2(min.X, min.Y)).IsEqualTo(new Vector2(firstMin.X, firstMin.Y));
                await Assert.That(new Vector2(max.X, max.Y)).IsEqualTo(new Vector2(firstMax.X, firstMax.Y));
                await Assert.That(min.Z).IsEqualTo(-depths[slice + 1]);
                await Assert.That(max.Z).IsEqualTo(-depths[slice]);
            }
        }
    }

    [Test]
    public async Task a_slice_boundary_maps_back_to_its_own_slice()
    {
        const float near = 0.1f;
        const float far = 50f;
        var depths = new float[ClusterBinning.ZSlices + 1];
        ClusterBinning.FillSliceDepths(near, far, depths);

        await Assert.That(depths[0]).IsEqualTo(near).Within(1e-5f);
        await Assert.That(depths[ClusterBinning.ZSlices]).IsEqualTo(far).Within(1e-3f);
        await Assert.That(ClusterBinning.SliceOf(near, near, far)).IsEqualTo(0);
        await Assert.That(ClusterBinning.SliceOf(far, near, far)).IsEqualTo(ClusterBinning.ZSlices - 1);

        // The mid-point of every slice falls back into that slice: the shader's per-fragment
        // lookup and the boundaries the compute pass bins against are one mapping.
        for (var k = 0; k < ClusterBinning.ZSlices; k++)
        {
            var middle = MathF.Sqrt(depths[k] * depths[k + 1]); // geometric mean — the log-space centre
            var slice = ClusterBinning.SliceOf(middle, near, far);
            if (slice != k) throw new InvalidOperationException($"Slice {k} mid-point {middle} mapped to {slice}.");
        }
        await Assert.That(depths[1]).IsGreaterThan(depths[0]);
    }

    // ---- GPU: the shader against the twin --------------------------------------------------

    /// <summary>A floor under a row of point lights, each with a range small enough that the grid
    /// has something to cull.</summary>
    private static PbrScene BuildScene(PbrRenderer pbr, int lights, ProjectionCase projectionKind = ProjectionCase.Perspective)
    {
        var (vertices, indices) = Procedural.UnitCube();
        var materialId = pbr.Materials.AddDefaultMaterial(new Vector4(0.8f, 0.8f, 0.8f, 1f));
        var mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, materialId)]);

        var eye = new Vector3(0f, 4f, 7f);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(eye, Vector3.Zero, Vector3.UnitY),
                Projection = Projection(projectionKind, 1f, 0.1f, 100f),
                Position = eye,
            },
            Ambient = new PbrAmbient { Sky = Vector3.Zero, Equator = Vector3.Zero, Ground = Vector3.Zero, Flat = true },
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
        };
        scene.Instances.Add(new PbrInstance
        {
            Mesh = mesh,
            Model = Matrix4x4.CreateScale(new Vector3(12f, 0.1f, 12f)) * Matrix4x4.CreateTranslation(0f, -0.05f, 0f),
        });
        for (var i = 0; i < lights; i++)
        {
            var angle = i * MathF.Tau / lights;
            scene.Lights.Add(new PbrLight
            {
                Type = PbrLightType.Point,
                Position = new Vector3(MathF.Cos(angle) * 4f, 0.9f, MathF.Sin(angle) * 4f),
                Color = new Vector3(1f, 0.9f, 0.8f),
                Intensity = 4f,
                Range = 3f,
            });
        }
        return scene;
    }

    [Test]
    [Arguments(ProjectionCase.Perspective)]
    [Arguments(ProjectionCase.Orthographic)]
    [Arguments(ProjectionCase.OffCenterOrthographic)]
    [Arguments(ProjectionCase.OffCenterPerspective)]
    [Arguments(ProjectionCase.JitteredPerspective)]
    public async Task the_compute_pass_bins_exactly_what_the_cpu_twin_does(ProjectionCase projectionKind)
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using var _ = backend;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var culling = pbr.Pipeline.Find<LightCullingFeature>()!;

        var scene = BuildScene(pbr, lights: 40, projectionKind);
        // A directional light (every froxel holds it) and a point light of no range (the fog shades it everywhere).
        scene.Lights[3] = new PbrLight { Type = PbrLightType.Directional, Direction = Vector3.UnitY, Intensity = 0.2f };
        scene.Lights[7] = scene.Lights[7] with { Range = 0f };
        // Masks alone, as a frame of up to 64 lights holds them; lists alone; and the two split mid-frame.
        foreach (var maskedSlots in (int[])[FroxelLightLayout.MaskedSlots, 0, 21])
        {
            culling.MaskedSlots = maskedSlots;
            pbr.RenderFrame(scene);

            var frame = ReadLists(backend, culling);
            await Assert.That(culling.Active).IsTrue();
            await Assert.That(culling.Near).IsEqualTo(0.1f).Within(1e-5f);
            await Assert.That(culling.Far).IsEqualTo(100f).Within(0.01f);
            await Assert.That(frame.Lights.Length).IsEqualTo(40);
            await Assert.That(frame.Unbounded).IsEquivalentTo(new ushort[] { 7 });
            AssertListsMatchTheTwin(frame);
            await Assert.That(frame.Lists.All(list => list.Contains((ushort)3))).IsTrue();
            // Not vacuous: the shader listed more than the directional light, and not everything.
            var listed = frame.Lists.Sum(list => (long)list.Length) - frame.Lists.Length;
            await Assert.That(listed).IsGreaterThan(0);
            await Assert.That(listed).IsLessThan((long)frame.Lists.Length * frame.Lights.Length / 4);
            await Assert.That(frame.Runs.Any(run => run.Words > 0)).IsEqualTo(maskedSlots < frame.Lights.Length);
        }
    }

    /// <summary>What one frame's binning left in the list buffer, read back, with the lights and grid it binned.</summary>
    /// <param name="Lists">Each froxel's set, its mask's slots and then its list's, as a reader walks them.</param>
    /// <param name="Listed">The slots of each froxel's list alone.</param>
    private sealed record ReadBack(
        ushort[][] Lists, ushort[][] Listed, ushort[] Unbounded, (int First, int Words)[] Runs, int Cursor, int Capacity,
        int FirstFroxelSlotWord, int MaskedSlots, ClusterGrid Grid, float[] Depths, CullLightGpu[] Lights);

    private static ReadBack ReadLists(IReadbackRenderer backend, LightCullingFeature culling)
    {
        var words = MemoryMarshal.Cast<byte, uint>(backend.ReadbackBuffer(culling.ListBuffer, 0, culling.ListBufferBytes)).ToArray();
        // A frame without lists leaves the cursor where binning last left it.
        var cursor = culling.HasLists
            ? (int)MemoryMarshal.Read<uint>(backend.ReadbackBuffer(culling.CursorBuffer, 0, sizeof(uint)))
            : culling.FirstFroxelSlotWord;
        var grid = culling.Grid;
        var depths = new float[ClusterBinning.ZSlices + 1];
        ClusterBinning.FillSliceDepths(culling.Near, culling.Far, depths);
        var lists = new ushort[grid.FroxelCount][];
        var listed = new ushort[grid.FroxelCount][];
        var runs = new (int, int)[grid.FroxelCount];
        for (var froxel = 0; froxel < grid.FroxelCount; froxel++)
        {
            var record = FroxelLightLayout.FirstFroxelRecord + froxel;
            lists[froxel] = FroxelLightLayout.ReadList(words, record);
            var (first, count) = FroxelLightLayout.ListOf(words, record);
            listed[froxel] = lists[froxel][^count..];
            runs[froxel] = (first, FroxelLightLayout.SlotWords(count));
        }
        return new ReadBack(lists, listed, FroxelLightLayout.ReadList(words, FroxelLightLayout.UnboundedRecord), runs, cursor,
            culling.ListWords, culling.FirstFroxelSlotWord, culling.MaskedSlots, grid, depths, culling.LightsForTest.ToArray());
    }

    /// <summary>Every froxel's set, read from the shader's buffer, is the twin's list, light for light and in the same
    /// (ascending) order; its slots below the mask limit are its mask's and the rest its list's, whose words are its
    /// own, between where binning started reserving and where it stopped.</summary>
    private static void AssertListsMatchTheTwin(ReadBack frame)
    {
        var starts = new int[frame.Grid.FroxelCount + 1];
        var slots = new List<ushort>();
        ClusterBinning.Bin(frame.Grid, frame.Depths, frame.Lights, starts, slots);
        var owner = new int[frame.Capacity];
        for (var froxel = 0; froxel < frame.Grid.FroxelCount; froxel++)
        {
            var expected = slots.GetRange(starts[froxel], starts[froxel + 1] - starts[froxel]);
            if (!frame.Lists[froxel].SequenceEqual(expected))
                throw new InvalidOperationException(
                    $"Froxel {froxel}: shader lists [{string.Join(", ", frame.Lists[froxel])}], twin [{string.Join(", ", expected)}].");
            for (var n = 1; n < expected.Count; n++)
                if (expected[n] <= expected[n - 1])
                    throw new InvalidOperationException($"Froxel {froxel}'s list is not in ascending slot order.");
            if (!frame.Listed[froxel].SequenceEqual(expected.Where(slot => slot >= frame.MaskedSlots)))
                throw new InvalidOperationException(
                    $"Froxel {froxel}: its list holds [{string.Join(", ", frame.Listed[froxel])}], not its slots from {frame.MaskedSlots} up.");
            var (first, words) = frame.Runs[froxel];
            if (words > 0 && (first < frame.FirstFroxelSlotWord || first + words > frame.Cursor))
                throw new InvalidOperationException(
                    $"Froxel {froxel}'s slots, words {first} to {first + words}, lie outside the {frame.FirstFroxelSlotWord} to {frame.Cursor} binning reserved.");
            for (var word = first; word < first + words; word++)
            {
                if (owner[word] != 0)
                    throw new InvalidOperationException($"Froxels {owner[word] - 1} and {froxel} both hold word {word}.");
                owner[word] = froxel + 1;
            }
        }
        if (frame.Cursor > frame.Capacity)
            throw new InvalidOperationException($"Binning reserved up to word {frame.Cursor} of a buffer of {frame.Capacity}.");
    }

    /// <summary>The lists hold exactly the set the scene pass made of the two mask words a froxel held before #553,
    /// the froxel's bits ORed with the directional slots, lowest first: the lights a frame of up to 64 shades, in the
    /// order it sums them. The masks come from the binning they replaced, kept here as the oracle, over 64 lights whose
    /// slots span both words with directional lights among them.</summary>
    [Test]
    [Arguments(ProjectionCase.Perspective, FroxelLightLayout.MaskedSlots)]
    [Arguments(ProjectionCase.OffCenterOrthographic, FroxelLightLayout.MaskedSlots)]
    [Arguments(ProjectionCase.Perspective, 40)]
    [Arguments(ProjectionCase.Perspective, 0)]
    public async Task the_lists_hold_the_bits_the_masks_held(ProjectionCase projectionKind, int maskedSlots)
    {
        using var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var culling = pbr.Pipeline.Find<LightCullingFeature>()!;
        culling.MaskedSlots = maskedSlots;
        var scene = BuildScene(pbr, lights: FroxelLightLayout.MaskedSlots, projectionKind);
        foreach (var slot in (int[])[0, 31, 32, 45])
            scene.Lights[slot] = new PbrLight { Type = PbrLightType.Directional, Direction = Vector3.UnitY, Intensity = 0.05f };
        pbr.RenderFrame(scene);
        var frame = ReadLists(backend, culling);

        int[] directional = [0, 31, 32, 45];
        var masks = MaskOracle(frame.Grid, frame.Depths, frame.Lights.Where(light => !directional.Contains((int)light.Slot)).ToArray());
        var directionalMask = 0ul;
        foreach (var slot in directional) directionalMask |= 1ul << slot;
        var bits = 0L;
        for (var froxel = 0; froxel < frame.Grid.FroxelCount; froxel++)
        {
            var expected = new List<ushort>();
            var shaded = (masks[froxel * 2] | ((ulong)masks[froxel * 2 + 1] << 32)) | directionalMask;
            for (var slot = 0; slot < 64; slot++)
                if ((shaded & (1ul << slot)) != 0) expected.Add((ushort)slot);
            bits += expected.Count;
            if (!frame.Lists[froxel].SequenceEqual(expected))
                throw new InvalidOperationException(
                    $"Froxel {froxel}: list [{string.Join(", ", frame.Lists[froxel])}], mask bits [{string.Join(", ", expected)}].");
        }
        await Assert.That(frame.Lights.Length).IsEqualTo(FroxelLightLayout.MaskedSlots);
        await Assert.That(bits).IsGreaterThan((long)frame.Grid.FroxelCount * directional.Length);
        await Assert.That(frame.Lists.Any(list => list.Any(slot => slot >= 32))).IsTrue();
    }

    /// <summary>The binning before #553, of point and spot lights: two mask words a froxel, bit s for the light of slot s.</summary>
    private static uint[] MaskOracle(in ClusterGrid grid, ReadOnlySpan<float> depths, ReadOnlySpan<CullLightGpu> lights)
    {
        var masks = new uint[grid.FroxelCount * 2];
        for (var froxel = 0; froxel < grid.FroxelCount; froxel++)
        {
            var tileX = froxel % grid.TilesX;
            var tileY = froxel / grid.TilesX % grid.TilesY;
            var slice = froxel / (grid.TilesX * grid.TilesY);
            ClusterBinning.FroxelBounds(grid, depths, tileX, tileY, slice, out var min, out var max);
            foreach (ref readonly var light in lights)
            {
                var centre = new Vector3(light.ViewPositionRange.X, light.ViewPositionRange.Y, light.ViewPositionRange.Z);
                var delta = centre - Vector3.Clamp(centre, min, max);
                if (Vector3.Dot(delta, delta) > light.ViewPositionRange.W * light.ViewPositionRange.W) continue;
                masks[froxel * 2 + (int)(light.Slot >> 5)] |= 1u << (int)(light.Slot & 31);
            }
        }
        return masks;
    }

    /// <summary>A frame of more lights than the masks hold: binned, its froxels hold what the twin lists; unbinned, the
    /// slots past the masks shade from positions that name them; the two draw the same picture. A budget of 64 leaves
    /// the rest out, counts them, and draws another.</summary>
    [Test]
    [Arguments(65)]
    [Arguments(200)]
    [Arguments(FrameUniformsGpu.MaxSceneLights)]
    public async Task a_frame_past_the_masks_draws_every_light_binned_and_unbinned_alike(int count)
    {
        using var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        var switches = new FeatureSwitches();
        using var pbr = new PbrRenderer(backend, switches, Size, Size) { LightBudget = FrameUniformsGpu.MaxSceneLights };
        var culling = pbr.Pipeline.Find<LightCullingFeature>()!;
        var scene = BuildScene(pbr, lights: 0);
        // A field of small lights over the floor, each reaching a few neighbours, and a dim sun in the last slot.
        var side = (int)MathF.Ceiling(MathF.Sqrt(count));
        for (var i = 0; i < count - 1; i++)
        {
            scene.Lights.Add(new PbrLight
            {
                Type = PbrLightType.Point,
                Position = new Vector3(((i % side + 0.5f) / side - 0.5f) * 11f, 0.25f, ((i / side + 0.5f) / side - 0.5f) * 11f),
                Color = new Vector3(0.4f + i % 3 * 0.3f, 0.4f + i % 5 * 0.15f, 0.4f + i % 7 * 0.1f),
                Intensity = 0.5f,
                Range = 11f / side * 1.6f,
            });
        }
        scene.Lights.Add(new PbrLight { Type = PbrLightType.Directional, Direction = Vector3.UnitY, Intensity = 0.1f });

        pbr.RenderFrame(scene);
        var binned = backend.ReadbackColor(out _, out _).ToArray();
        var frame = ReadLists(backend, culling);
        await Assert.That(culling.Active).IsTrue();
        await Assert.That(culling.HasLists).IsTrue();
        await Assert.That(frame.Lights.Length).IsEqualTo(count);
        await Assert.That(pbr.LastDroppedLights).IsEqualTo(0);
        AssertListsMatchTheTwin(frame);
        await Assert.That(frame.Lists.All(list => list[^1] == count - 1)).IsTrue();

        switches.Set(PbrFeatures.LightCulling.Id, false);
        pbr.RenderFrame(scene);
        var unbinned = backend.ReadbackColor(out _, out _).ToArray();
        await Assert.That(culling.Active).IsFalse();
        await Assert.That(unbinned.AsSpan().SequenceEqual(binned)).IsTrue();

        switches.Set(PbrFeatures.LightCulling.Id, true);
        pbr.LightBudget = FroxelLightLayout.MaskedSlots;
        pbr.RenderFrame(scene);
        await Assert.That(pbr.LastDroppedLights).IsEqualTo(count - FroxelLightLayout.MaskedSlots);
        await Assert.That(backend.ReadbackColor(out _, out _).AsSpan().SequenceEqual(binned)).IsFalse();
    }

    /// <summary>Every light on one spot, reaching far: the froxels it covers hold all of them. The first frame has one
    /// light, so the buffer must grow for the second, before it bins: no frame's lists are cut short, and binning
    /// stays inside the bound the buffer was sized from.</summary>
    [Test]
    public async Task lights_crowding_one_spot_fill_their_froxels_within_the_bound()
    {
        using var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var culling = pbr.Pipeline.Find<LightCullingFeature>()!;
        // Lists alone, which the buffer must grow to hold.
        culling.MaskedSlots = 0;
        var scene = BuildScene(pbr, lights: 0);
        var crowd = new PbrLight { Type = PbrLightType.Point, Position = new Vector3(0.5f, 0.5f, 0.5f), Intensity = 0.1f, Range = 6f };
        scene.Lights.Add(crowd);
        pbr.RenderFrame(scene);
        var before = culling.ListWords;

        const int count = PbrRenderer.DefaultLightBudget;
        for (var i = 1; i < count; i++) scene.Lights.Add(crowd with { Type = i % 2 == 0 ? PbrLightType.Point : PbrLightType.Spot });
        pbr.RenderFrame(scene);
        var frame = ReadLists(backend, culling);
        AssertListsMatchTheTwin(frame);

        var full = frame.Lists.Count(list => list.Length == count);
        var listed = frame.Lists.Sum(list => (long)list.Length);
        var bound = ClusterBinning.SlotBound(frame.Grid, frame.Depths, frame.Lights);
        await Assert.That(culling.ListWords).IsGreaterThan(before);
        await Assert.That(full).IsGreaterThan(frame.Grid.FroxelCount / 8);
        await Assert.That(frame.Lists.All(list => list.Length is 0 or count)).IsTrue();
        await Assert.That(bound).IsGreaterThanOrEqualTo(listed);
        await Assert.That((long)(frame.Cursor - frame.FirstFroxelSlotWord))
            .IsLessThanOrEqualTo(FroxelLightLayout.SlotWordsBound(bound, frame.Grid.FroxelCount));
        await Assert.That(frame.Cursor).IsLessThanOrEqualTo(frame.Capacity);
    }

    [Test]
    [Arguments(ProjectionCase.Perspective)]
    [Arguments(ProjectionCase.Orthographic)]
    [Arguments(ProjectionCase.OffCenterOrthographic)]
    [Arguments(ProjectionCase.OffCenterPerspective)]
    [Arguments(ProjectionCase.JitteredPerspective)]
    public async Task culling_switched_off_leaves_the_frame_and_not_the_picture(ProjectionCase projectionKind)
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using var _ = backend;
        var switches = new FeatureSwitches();
        using var pbr = new PbrRenderer(backend, switches, Size, Size);

        var scene = BuildScene(pbr, lights: 12, projectionKind);
        pbr.RenderFrame(scene);
        var passesOn = Passes(pbr, "LightCull");
        var pixelsOn = (byte[])backend.ReadbackColor(out var width, out var height).Clone();

        switches.Set(PbrFeatures.LightCulling.Id, false);
        pbr.RenderFrame(scene);
        var passesOff = Passes(pbr, "LightCull");
        var pixelsOff = (byte[])backend.ReadbackColor(out var offWidth, out var offHeight).Clone();

        switches.Set(PbrFeatures.LightCulling.Id, true);
        pbr.RenderFrame(scene);
        var passesBack = Passes(pbr, "LightCull");

        await Assert.That((width, height)).IsEqualTo((offWidth, offHeight));
        await Assert.That(passesOn).IsEqualTo(1);
        await Assert.That(passesOff).IsEqualTo(0);
        await Assert.That(passesBack).IsEqualTo(1);

        // Disabling culling must preserve pixel order and values, including after mask retraction.
        // Membership-only comparisons would miss shuffled pixels.
        await Assert.That(pixelsOff.Length).IsEqualTo(pixelsOn.Length);
        for (var i = 0; i < pixelsOn.Length; i++)
        {
            if (pixelsOff[i] == pixelsOn[i]) continue;
            throw new InvalidOperationException(
                $"Byte {i} (pixel {i / 4}, channel {i % 4}) differs: culling on {pixelsOn[i]}, off {pixelsOff[i]}.");
        }
        // And not vacuously: two black frames would match byte for byte and prove nothing about
        // whether the lights were ever shaded.
        var lit = 0;
        foreach (var value in pixelsOn) if (value != 0) lit++;
        await Assert.That(lit).IsGreaterThan(pixelsOn.Length / 4);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task unsupported_projection_retracts_old_masks_and_supported_projection_restores_them(bool shear)
    {
        using var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        var switches = new FeatureSwitches();
        using var pbr = new PbrRenderer(backend, switches, Size, Size);
        var culling = pbr.Pipeline.Find<LightCullingFeature>()!;
        var scene = BuildScene(pbr, lights: 12, projectionKind: ProjectionCase.Orthographic);
        pbr.RenderFrame(scene);
        await Assert.That(culling.Active).IsTrue();

        var unsupported = Projection(ProjectionCase.Perspective, 1, 0.1f, shear ? 100f : float.PositiveInfinity);
        if (shear) unsupported.M12 = 0.2f;
        scene.Camera = scene.Camera with { Projection = unsupported };
        pbr.RenderFrame(scene);
        var fallback = backend.ReadbackColor(out _, out _).ToArray();
        await Assert.That(culling.Active).IsFalse();
        await Assert.That(Passes(pbr, "LightCull")).IsEqualTo(0);
        switches.Set(PbrFeatures.LightCulling.Id, false);
        pbr.RenderFrame(scene);
        await Assert.That(backend.ReadbackColor(out _, out _).AsSpan().SequenceEqual(fallback)).IsTrue();

        switches.Set(PbrFeatures.LightCulling.Id, true);
        scene.Camera = scene.Camera with { Projection = Projection(ProjectionCase.Orthographic, 1, 0.1f, 100f) };
        pbr.RenderFrame(scene);
        await Assert.That(culling.Active).IsTrue();
        await Assert.That(Passes(pbr, "LightCull")).IsEqualTo(1);
    }

    [Test]
    public async Task a_moving_camera_keeps_lighting_the_scene_after_the_switch_goes_off()
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using var _ = backend;
        var switches = new FeatureSwitches();
        using var pbr = new PbrRenderer(backend, switches, Size, Size);

        // Bin once from here, then switch off and move: the masks left in the buffer describe a
        // camera that no longer exists, so a frame that still trusted them would go dark.
        var scene = BuildScene(pbr, lights: 12);
        pbr.RenderFrame(scene);

        switches.Set(PbrFeatures.LightCulling.Id, false);
        var eye = new Vector3(6f, 3f, -6f);
        scene.Camera = scene.Camera with { View = PbrMath.LookAt(eye, Vector3.Zero, Vector3.UnitY), Position = eye };
        pbr.RenderFrame(scene);
        var moved = Brightness(backend);

        // The same view, from a renderer that never had culling on, is what "lit correctly" means.
        using var reference = new PbrRenderer(backend, Never(), Size, Size);
        var referenceScene = BuildScene(reference, lights: 12);
        referenceScene.Camera = scene.Camera;
        reference.RenderFrame(referenceScene);
        var expected = Brightness(backend);

        await Assert.That(moved).IsEqualTo(expected).Within(0.01);
        await Assert.That(moved).IsGreaterThan(1.0);
    }

    /// <summary>Every froxel's set holds every directional light, so binning takes them all, in slot order; the fog
    /// walks its froxel's set with the point and spot lights of no range, so the frame's own record holds those,
    /// as mask bits below binning's mask limit and a list from it up; the frame uniforms name
    /// the sun, the lowest directional slot, and say whether any set holds a list.</summary>
    [Test]
    [Arguments(41, FroxelLightLayout.MaskedSlots)]
    [Arguments(64, FroxelLightLayout.MaskedSlots)]
    [Arguments(70, FroxelLightLayout.MaskedSlots)]
    [Arguments(64, 0)]
    [Arguments(64, 30)]
    public async Task the_frame_bins_every_light_lists_the_unbounded_ones_and_names_its_sun(int count, int maskedSlots)
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var uniforms = backend.Buffers.Single(entry => entry.Value.Name == "PbrFrameUniforms").Key;
        var culling = pbr.Pipeline.Find<LightCullingFeature>()!;
        culling.MaskedSlots = maskedSlots;
        var scene = BuildScene(pbr, lights: count);
        int[] directional = [1, 40, 63, 66];
        foreach (var slot in directional)
            if (slot < count) scene.Lights[slot] = new PbrLight { Type = PbrLightType.Directional, Direction = Vector3.UnitY, Intensity = 0.1f };
        int[] rangeless = [5, 38, 68];
        foreach (var slot in rangeless)
            if (slot < count) scene.Lights[slot] = scene.Lights[slot] with { Range = 0f };
        scene.Lights[2] = scene.Lights[2] with { Type = PbrLightType.Spot };
        pbr.RenderFrame(scene);

        // Binning writes the frame's record; its list, if any, is uploaded past every froxel's record.
        var records = FroxelLightLayout.RecordsWords(culling.TilesX * culling.TilesY * ClusterBinning.ZSlices);
        var words = MemoryMarshal.Cast<byte, uint>(backend.BufferData[culling.ListBuffer]).ToArray();
        culling.UnboundedRecordForTest.CopyTo(words.AsSpan(FroxelLightLayout.UnboundedRecord * FroxelLightLayout.RecordWords));
        var frame = MemoryMarshal.Read<FrameUniformsGpu>(backend.BufferData[uniforms]);
        var binned = culling.LightsForTest.ToArray();
        var expectedUnbounded = rangeless.Where(slot => slot < count).Select(slot => (ushort)slot).ToArray();
        var expectedListed = expectedUnbounded.Count(slot => slot >= maskedSlots);
        await Assert.That(binned.Select(light => (int)light.Slot)).IsEquivalentTo(Enumerable.Range(0, count));
        await Assert.That(binned.Where(light => light.ViewPositionRange.W == ClusterBinning.UnboundedRange).Select(light => (int)light.Slot))
            .IsEquivalentTo(directional.Where(slot => slot < count));
        await Assert.That(FroxelLightLayout.ReadList(words, FroxelLightLayout.UnboundedRecord)).IsEquivalentTo(expectedUnbounded);
        await Assert.That(FroxelLightLayout.ListOf(words, FroxelLightLayout.UnboundedRecord))
            .IsEqualTo((expectedListed > 0 ? records : 0, expectedListed));
        await Assert.That(frame.LightSets.Sun).IsEqualTo(1u);
        await Assert.That(frame.LightSets.Lists).IsEqualTo(count > maskedSlots ? 1u : 0u);
        await Assert.That((frame.LightSets.EveryFirst, frame.LightSets.EveryEnd)).IsEqualTo(count > FroxelLightLayout.MaskedSlots
            ? (FrameLightSetsGpu.EverySlotPosition + FroxelLightLayout.MaskedSlots, FrameLightSetsGpu.EverySlotPosition + (uint)count)
            : (0u, 0u));
        await Assert.That(frame.AmbientEquator.W).IsEqualTo((float)count);
        // Binning reserves the froxels' words past the frame's list, from a cursor it is given only when it lists.
        await Assert.That(culling.HasLists).IsEqualTo(count > maskedSlots);
        await Assert.That(culling.FirstFroxelSlotWord).IsEqualTo(records + FroxelLightLayout.SlotWords(expectedListed));
        await Assert.That(MemoryMarshal.Read<uint>(backend.BufferData[culling.CursorBuffer]))
            .IsEqualTo(culling.HasLists ? (uint)culling.FirstFroxelSlotWord : 0u);
    }

    /// <summary>A frame whose lists could take more than a storage binding holds is not binned: it shades every live
    /// slot, which draws the binned picture, and the next frame whose lists fit is binned again.</summary>
    [Test]
    public async Task lists_past_the_binding_limit_leave_the_frame_unbinned_and_the_picture_alone()
    {
        using var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var culling = pbr.Pipeline.Find<LightCullingFeature>()!;
        var scene = BuildScene(pbr, lights: 12);
        pbr.RenderFrame(scene);
        var binned = backend.ReadbackColor(out _, out _).ToArray();
        var words = culling.ListWords;

        // The records alone take more than this.
        culling.ListBytesLimit = 1024;
        pbr.RenderFrame(scene);
        var unbinned = backend.ReadbackColor(out _, out _).ToArray();
        var activeOverLimit = culling.Active;
        var passesOverLimit = Passes(pbr, "LightCull");

        culling.ListBytesLimit = LightCullingFeature.MaxListBytes;
        pbr.RenderFrame(scene);

        await Assert.That(activeOverLimit).IsFalse();
        await Assert.That(passesOverLimit).IsEqualTo(0);
        await Assert.That(unbinned.AsSpan().SequenceEqual(binned)).IsTrue();
        await Assert.That(culling.ListWords).IsEqualTo(words);
        await Assert.That(culling.Active).IsTrue();
        await Assert.That(Passes(pbr, "LightCull")).IsEqualTo(1);
    }

    [Test]
    public async Task a_frame_without_a_directional_light_names_no_sun()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var uniforms = backend.Buffers.Single(entry => entry.Value.Name == "PbrFrameUniforms").Key;
        pbr.RenderFrame(BuildScene(pbr, lights: 3));

        await Assert.That(MemoryMarshal.Read<FrameUniformsGpu>(backend.BufferData[uniforms]).LightSets.Sun).IsEqualTo(FrameUniformsGpu.NoSunLight);
    }

    /// <summary>The walk sums a fragment's lights in ascending slot order, with the directional ones in their place
    /// among the binned ones: two point lights on one spot, one far too bright and one its negative, with a dim
    /// directional light between them in slot order. Summed in that order, the dim light is lost in the bright one
    /// before the negative one cancels it; summed in any order that cancels them first, it shows. Culling on and off
    /// must draw the same picture, and the picture with the dim light last must differ from it.</summary>
    [Test]
    public async Task lights_sum_in_ascending_slot_order_with_directional_lights_among_binned_ones()
    {
        using var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        var switches = new FeatureSwitches();
        using var pbr = new PbrRenderer(backend, switches, Size, Size);
        var scene = BuildScene(pbr, lights: 0);
        var bright = new PbrLight { Type = PbrLightType.Point, Position = new Vector3(0f, 1.5f, 0f), Intensity = 1e9f, Range = 5f };
        var dim = new PbrLight { Type = PbrLightType.Directional, Direction = Vector3.UnitY, Intensity = 0.5f };
        scene.Lights.AddRange([bright, dim, bright with { Intensity = -1e9f }]);

        pbr.RenderFrame(scene);
        var on = backend.ReadbackColor(out _, out _).ToArray();
        // The same lights from lists, and split between a mask and a list at each slot.
        var culling = pbr.Pipeline.Find<LightCullingFeature>()!;
        var split = new List<byte[]>();
        foreach (var maskedSlots in (int[])[0, 1, 2])
        {
            culling.MaskedSlots = maskedSlots;
            pbr.RenderFrame(scene);
            split.Add(backend.ReadbackColor(out _, out _).ToArray());
        }
        culling.MaskedSlots = FroxelLightLayout.MaskedSlots;
        switches.Set(PbrFeatures.LightCulling.Id, false);
        pbr.RenderFrame(scene);
        var off = backend.ReadbackColor(out _, out _).ToArray();
        switches.Set(PbrFeatures.LightCulling.Id, true);
        scene.Lights.Clear();
        scene.Lights.AddRange([bright, bright with { Intensity = -1e9f }, dim]);
        pbr.RenderFrame(scene);
        var dimLast = backend.ReadbackColor(out _, out _).ToArray();

        await Assert.That(on.AsSpan().SequenceEqual(off)).IsTrue();
        foreach (var pixels in split) await Assert.That(on.AsSpan().SequenceEqual(pixels)).IsTrue();
        await Assert.That(on.AsSpan().SequenceEqual(dimLast)).IsFalse();
    }

    /// <summary>Directional lights are in every froxel's set, in either mask word or in its list, between binned
    /// lights: the scene pass draws what unbinned shading does.</summary>
    [Test]
    public async Task directional_lights_between_binned_ones_shade_the_same_with_culling_on_and_off()
    {
        using var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        var switches = new FeatureSwitches();
        using var pbr = new PbrRenderer(backend, switches, Size, Size);
        var scene = BuildScene(pbr, lights: 60);
        var sun = new PbrLight { Type = PbrLightType.Directional, Direction = Vector3.Normalize(new Vector3(0.3f, 1f, 0.2f)), Intensity = 0.15f };
        var withoutSuns = scene.Lights.ToArray();
        scene.Lights[5] = sun;
        scene.Lights[45] = sun with { Direction = Vector3.Normalize(new Vector3(-0.4f, 1f, 0.1f)), Color = new Vector3(0.5f, 0.6f, 1f) };

        pbr.RenderFrame(scene);
        var on = backend.ReadbackColor(out _, out _).ToArray();
        var culling = pbr.Pipeline.Find<LightCullingFeature>()!;
        foreach (var maskedSlots in (int[])[0, 30, 50])
        {
            culling.MaskedSlots = maskedSlots;
            pbr.RenderFrame(scene);
            await Assert.That(backend.ReadbackColor(out _, out _).AsSpan().SequenceEqual(on)).IsTrue().Because($"lists from slot {maskedSlots}");
        }
        culling.MaskedSlots = FroxelLightLayout.MaskedSlots;
        switches.Set(PbrFeatures.LightCulling.Id, false);
        pbr.RenderFrame(scene);
        var off = backend.ReadbackColor(out _, out _).ToArray();
        switches.Set(PbrFeatures.LightCulling.Id, true);
        scene.Lights.Clear();
        scene.Lights.AddRange(withoutSuns);
        scene.Lights[5] = scene.Lights[5] with { Intensity = 0 };
        scene.Lights[45] = scene.Lights[45] with { Intensity = 0 };
        pbr.RenderFrame(scene);
        var unlitBySuns = backend.ReadbackColor(out _, out _).ToArray();

        await Assert.That(on.AsSpan().SequenceEqual(off)).IsTrue();
        // Not vacuous: the suns light the picture, so a set that dropped them would differ.
        await Assert.That(on.AsSpan().SequenceEqual(unlitBySuns)).IsFalse();
    }

    private static FeatureSwitches Never()
    {
        var switches = new FeatureSwitches();
        switches.Set(PbrFeatures.LightCulling.Id, false);
        return switches;
    }

    private static int Passes(PbrRenderer pbr, string prefix)
    {
        var count = 0;
        foreach (var name in pbr.LastPassNames)
            if (name.StartsWith(prefix, StringComparison.Ordinal)) count++;
        return count;
    }

    /// <summary>Mean channel value of the presented frame — enough to tell a lit picture from an
    /// unlit one without pinning pixels to an adapter.</summary>
    private static double Brightness(IReadbackRenderer backend)
    {
        var pixels = backend.ReadbackColor(out _, out _);
        long total = 0;
        foreach (var value in pixels) total += value;
        return (double)total / pixels.Length;
    }
}
