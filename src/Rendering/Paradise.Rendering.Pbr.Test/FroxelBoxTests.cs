using System.Numerics;
using ProjectionCase = Paradise.Rendering.Pbr.Test.LightCullingTests.ProjectionCase;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>The CPU twin of how <c>lightCull.slang</c> bins decals and fog volumes (#621), against brute force: a box
/// is in the set of every froxel a point of it lies in and of every screen tile a ray through it crosses, the sets
/// cull, and the bounds the buffer is sized from hold box by box.</summary>
public class FroxelBoxTests
{
    private const float Near = 0.1f;
    private const float Far = 50f;
    private static readonly Vector3 s_eye = new(3f, 4f, 9f);
    private static readonly Matrix4x4 s_view = PbrMath.LookAt(s_eye, new Vector3(0.5f, 0f, -2f), Vector3.UnitY);

    private static (ClusterGrid Grid, float[] Depths, Matrix4x4 Projection) Grid(ProjectionCase kind, uint width = 320, uint height = 240)
    {
        var projection = LightCullingTests.Projection(kind, width / (float)height, Near, Far);
        var depths = new float[ClusterBinning.ZSlices + 1];
        ClusterBinning.FillSliceDepths(Near, Far, depths);
        return (ClusterGrid.For(projection, width, height, Near, Far), depths, projection);
    }

    /// <summary>Unit cubes under transforms a decal and a fog volume take: scaled unevenly (some as flat as a decal),
    /// sheared, mirrored and turned, in the world, in front of the camera and around it.</summary>
    private static Matrix4x4[] Transforms(int count, int seed)
    {
        var random = new Random(seed);
        float Next(float low, float high) => low + (float)random.NextDouble() * (high - low);
        var transforms = new Matrix4x4[count];
        for (var i = 0; i < count; i++)
        {
            var shear = Matrix4x4.Identity;
            if (i % 3 == 0) shear.M21 = Next(-0.4f, 0.4f);
            var scale = new Vector3(Next(0.2f, 4f), Next(0.2f, 4f), i % 2 == 0 ? Next(0.02f, 0.3f) : Next(0.2f, 4f));
            if (i % 5 == 0) scale.X = -scale.X;
            transforms[i] = Matrix4x4.CreateScale(scale) * shear
                * Matrix4x4.CreateFromYawPitchRoll(Next(0f, MathF.Tau), Next(0f, MathF.Tau), Next(0f, MathF.Tau))
                * Matrix4x4.CreateTranslation(Next(-14f, 14f), Next(-6f, 6f), Next(-30f, 12f));
        }
        return transforms;
    }

    private static CullBoxGpu[] Boxes(Matrix4x4[] transforms)
    {
        var boxes = new CullBoxGpu[transforms.Length];
        for (var slot = 0; slot < boxes.Length; slot++) boxes[slot] = ClusterBinning.CullBox(transforms[slot], s_view, s_eye, slot);
        return boxes;
    }

    /// <summary>The points of a unit cube the tests look for: its corners, edges, faces and inside.</summary>
    private static IEnumerable<Vector3> CubePoints()
    {
        float[] steps = [-0.5f, -0.25f, 0f, 0.25f, 0.5f];
        foreach (var x in steps)
            foreach (var y in steps)
                foreach (var z in steps)
                    yield return new Vector3(x, y, z);
    }

    /// <summary>The pixel a view-space point is seen through, or false where it is off screen or not in front of the
    /// eye.</summary>
    private static bool TryPixel(in ClusterGrid grid, in Matrix4x4 projection, Vector3 viewPoint, out float x, out float y)
    {
        x = y = 0f;
        var clip = Vector4.Transform(new Vector4(viewPoint, 1f), projection);
        if (!(clip.W > 1e-6f)) return false;
        x = (clip.X / clip.W * 0.5f + 0.5f) * grid.Width;
        y = (0.5f - clip.Y / clip.W * 0.5f) * grid.Height;
        return x >= 0f && x < grid.Width && y >= 0f && y < grid.Height;
    }

    [Test]
    [Arguments(ProjectionCase.Perspective)]
    [Arguments(ProjectionCase.Orthographic)]
    [Arguments(ProjectionCase.OffCenterOrthographic)]
    [Arguments(ProjectionCase.OffCenterPerspective)]
    [Arguments(ProjectionCase.JitteredPerspective)]
    public async Task a_box_is_in_the_set_of_every_froxel_a_point_of_it_lies_in(ProjectionCase projectionKind)
    {
        var (grid, depths, projection) = Grid(projectionKind);
        var transforms = Transforms(60, seed: 3);
        var boxes = Boxes(transforms);
        var starts = new int[grid.FroxelCount + 1];
        var slots = new List<ushort>();
        ClusterBinning.BinBoxes(grid, depths, boxes, starts, slots);

        var proved = 0;
        for (var slot = 0; slot < transforms.Length; slot++)
        {
            foreach (var local in CubePoints())
            {
                var point = Vector3.Transform(Vector3.Transform(local, transforms[slot]), s_view);
                var depth = -point.Z;
                if (depth < Near || depth > Far || !TryPixel(grid, projection, point, out var x, out var y)) continue;
                var froxel = (ClusterBinning.SliceOf(depth, Near, Far) * grid.TilesY + (int)(y / ClusterBinning.TileSize)) * grid.TilesX
                    + (int)(x / ClusterBinning.TileSize);
                proved++;
                if (!slots.GetRange(starts[froxel], starts[froxel + 1] - starts[froxel]).Contains((ushort)slot))
                    throw new InvalidOperationException(
                        $"Box {slot} holds the view-space point {point}, seen at pixel ({x}, {y}) and depth {depth}, but froxel {froxel}'s set leaves it out.");
            }
        }
        // The fixture exercises the claim, and the sets cull rather than naming every box everywhere.
        await Assert.That(proved).IsGreaterThan(500);
        await Assert.That(starts[grid.FroxelCount]).IsGreaterThan(0);
        await Assert.That(starts[grid.FroxelCount] / (double)grid.FroxelCount).IsLessThan(boxes.Length / 4.0);
        for (var froxel = 0; froxel < grid.FroxelCount; froxel++)
            for (var n = starts[froxel] + 1; n < starts[froxel + 1]; n++)
                if (slots[n] <= slots[n - 1]) throw new InvalidOperationException($"Froxel {froxel}'s set is not in ascending slot order.");
    }

    /// <summary>A marched pixel clips its whole ray, before the camera's near plane and past its far plane too, so its
    /// tile's set must name every box a ray through the tile can cross at any depth in front of the eye.</summary>
    [Test]
    [Arguments(ProjectionCase.Perspective)]
    [Arguments(ProjectionCase.Orthographic)]
    [Arguments(ProjectionCase.OffCenterOrthographic)]
    [Arguments(ProjectionCase.OffCenterPerspective)]
    [Arguments(ProjectionCase.JitteredPerspective)]
    public async Task a_box_is_in_the_set_of_every_tile_a_ray_through_it_crosses(ProjectionCase projectionKind)
    {
        var (grid, _, projection) = Grid(projectionKind);
        // Among them one before the near plane and one past the far plane, both in view.
        var forward = Vector3.Normalize(new Vector3(0.5f, 0f, -2f) - s_eye);
        Matrix4x4[] transforms =
        [
            .. Transforms(60, seed: 4),
            Matrix4x4.CreateScale(0.04f) * Matrix4x4.CreateTranslation(s_eye + forward * 0.06f),
            Matrix4x4.CreateScale(4f) * Matrix4x4.CreateTranslation(s_eye + forward * 60f),
        ];
        var boxes = Boxes(transforms);
        var tiles = grid.TilesX * grid.TilesY;
        var starts = new int[tiles + 1];
        var slots = new List<ushort>();
        ClusterBinning.BinColumns(grid, boxes, starts, slots);

        var proved = 0;
        var outsideTheGrid = 0;
        for (var slot = 0; slot < transforms.Length; slot++)
        {
            foreach (var local in CubePoints())
            {
                var point = Vector3.Transform(Vector3.Transform(local, transforms[slot]), s_view);
                var depth = -point.Z;
                if (depth <= 0f || !TryPixel(grid, projection, point, out var x, out var y)) continue;
                var tile = (int)(y / ClusterBinning.TileSize) * grid.TilesX + (int)(x / ClusterBinning.TileSize);
                proved++;
                if (depth < Near || depth > Far) outsideTheGrid++;
                if (!slots.GetRange(starts[tile], starts[tile + 1] - starts[tile]).Contains((ushort)slot))
                    throw new InvalidOperationException(
                        $"Box {slot} holds the view-space point {point}, seen at pixel ({x}, {y}), but tile {tile}'s set leaves it out.");
            }
        }
        await Assert.That(proved).IsGreaterThan(500);
        await Assert.That(outsideTheGrid).IsGreaterThan(100);
        await Assert.That(starts[tiles] / (double)tiles).IsLessThan(boxes.Length / 2.0);
    }

    /// <summary>Boxes placed to strain the bounds: across the near plane, around the eye, behind it, across and past
    /// the far plane, beside the frustum, tiny, flat, and at random.</summary>
    private static CullBoxGpu[] StrainingBoxes(int seed)
    {
        var transforms = new List<Matrix4x4>
        {
            Matrix4x4.CreateScale(0.5f) * Matrix4x4.CreateTranslation(s_eye),
            Matrix4x4.CreateScale(8f) * Matrix4x4.CreateTranslation(s_eye),
            Matrix4x4.CreateScale(3f) * Matrix4x4.CreateTranslation(s_eye + new Vector3(0f, 0f, 6f)),
            Matrix4x4.CreateScale(0.001f) * Matrix4x4.CreateTranslation(0f, 0f, 0f),
            Matrix4x4.CreateScale(40f, 0.01f, 40f),
            Matrix4x4.CreateScale(10f) * Matrix4x4.CreateTranslation(-20f, -15f, -45f),
            Matrix4x4.CreateScale(6f) * Matrix4x4.CreateTranslation(-30f, -25f, -70f),
            Matrix4x4.CreateScale(4f) * Matrix4x4.CreateTranslation(60f, 0f, 0f),
            Matrix4x4.CreateScale(500f),
        };
        transforms.AddRange(Transforms(40, seed));
        return Boxes([.. transforms]);
    }

    /// <summary>The compute pass counts a list's slots by a test a hair wider than the one it fills by: the box's
    /// reach by 1.0001 and, for a tile column, the tile's bounds by a hundred-thousandth of their size, which a
    /// reach wider by twice that of the box's own coordinates stands for here.</summary>
    private static CullBoxGpu Widened(CullBoxGpu box) => box with
    {
        Extent = box.Extent * 1.0001f + (Vector3.Abs(box.Centre) + box.Extent) * 2e-5f,
        Radius = box.Radius * MathF.Sqrt(1.0001f) + (box.Centre.Length() + box.Radius) * 2e-5f,
    };

    [Test]
    [Arguments(ProjectionCase.Perspective)]
    [Arguments(ProjectionCase.Orthographic)]
    [Arguments(ProjectionCase.OffCenterOrthographic)]
    [Arguments(ProjectionCase.OffCenterPerspective)]
    [Arguments(ProjectionCase.JitteredPerspective)]
    public async Task the_box_bounds_are_never_below_what_binning_lists(ProjectionCase projectionKind)
    {
        var tightest = double.MaxValue;
        for (var seed = 1; seed <= 4; seed++)
        {
            var (grid, depths, _) = Grid(projectionKind, width: 333, height: 197);
            var tiles = grid.TilesX * grid.TilesY;
            var boxes = StrainingBoxes(seed);
            var froxelStarts = new int[grid.FroxelCount + 1];
            var tileStarts = new int[tiles + 1];
            foreach (var box in boxes)
            {
                ClusterBinning.BinBoxes(grid, depths, [Widened(box)], froxelStarts, []);
                var froxelBound = ClusterBinning.BoxSlotBound(grid, depths, [box]);
                if (froxelBound < froxelStarts[grid.FroxelCount])
                    throw new InvalidOperationException(
                        $"Box {box.Slot} at {box.Centre}, extent {box.Extent}, reaches {froxelStarts[grid.FroxelCount]} froxels, over its bound of {froxelBound}.");
                ClusterBinning.BinColumns(grid, [Widened(box)], tileStarts, []);
                var tileBound = ClusterBinning.ColumnSlotBound(grid, [box]);
                if (tileBound < tileStarts[tiles])
                    throw new InvalidOperationException(
                        $"Box {box.Slot} at {box.Centre}, extent {box.Extent}, reaches {tileStarts[tiles]} tiles, over its bound of {tileBound}.");
            }

            ClusterBinning.BinBoxes(grid, depths, boxes, froxelStarts, []);
            var listed = froxelStarts[grid.FroxelCount];
            var total = ClusterBinning.BoxSlotBound(grid, depths, boxes);
            await Assert.That(total).IsGreaterThanOrEqualTo(listed);
            await Assert.That(total).IsLessThan((long)grid.FroxelCount * boxes.Length);
            tightest = Math.Min(tightest, total / (double)listed);
        }
        // A bound, not every froxel for every box.
        await Assert.That(tightest).IsLessThan(8.0);
    }

    [Test]
    public async Task a_box_that_is_not_finite_reaches_every_froxel_and_tile()
    {
        var (grid, depths, _) = Grid(ProjectionCase.Perspective);
        var broken = Matrix4x4.Identity;
        broken.M41 = float.PositiveInfinity;
        CullBoxGpu[] boxes = [ClusterBinning.CullBox(broken, s_view, s_eye, 0), ClusterBinning.CullBox(Matrix4x4.CreateScale(1e30f), s_view, s_eye, 1)];
        var starts = new int[grid.FroxelCount + 1];
        ClusterBinning.BinBoxes(grid, depths, boxes, starts, []);
        await Assert.That(starts[grid.FroxelCount]).IsEqualTo(grid.FroxelCount * 2);
        await Assert.That(ClusterBinning.BoxSlotBound(grid, depths, boxes)).IsEqualTo(grid.FroxelCount * 2L);
        var tiles = grid.TilesX * grid.TilesY;
        var tileStarts = new int[tiles + 1];
        ClusterBinning.BinColumns(grid, boxes, tileStarts, []);
        await Assert.That(tileStarts[tiles]).IsEqualTo(tiles * 2);
        await Assert.That(ClusterBinning.ColumnSlotBound(grid, boxes)).IsEqualTo(tiles * 2L);
    }

    [Test]
    public async Task the_tables_follow_the_lights_records_and_only_the_kinds_a_frame_has()
    {
        var lights = FroxelLightLayout.RecordsWords(100);
        await Assert.That(new FroxelTables(100, 12, Decals: false, FogVolumes: false, FogColumns: false).RecordsWords).IsEqualTo(lights);
        var decals = new FroxelTables(100, 12, Decals: true, FogVolumes: false, FogColumns: false);
        await Assert.That((decals.DecalRecord, decals.FogVolumeRecord, decals.RecordsWords)).IsEqualTo((101, 0, lights + 400));
        var fog = new FroxelTables(100, 12, Decals: false, FogVolumes: true, FogColumns: false);
        await Assert.That((fog.DecalRecord, fog.FogVolumeRecord, fog.RecordsWords)).IsEqualTo((0, 101, lights + 400));
        var both = new FroxelTables(100, 12, Decals: true, FogVolumes: true, FogColumns: true);
        await Assert.That((both.DecalRecord, both.FogVolumeRecord, both.FogVolumeSets, both.RecordsWords)).IsEqualTo((101, 201, 12, lights + 400 + 48));
    }
}
