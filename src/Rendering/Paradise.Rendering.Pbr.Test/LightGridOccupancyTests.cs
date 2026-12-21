using System.Numerics;

namespace Paradise.Rendering.Pbr.Test;

/// <summary><see cref="LightGridOccupancy"/> counts what light binning sets bits for, and keeps counting past the
/// lights a frame shades (#553).</summary>
public class LightGridOccupancyTests
{
    private const uint Width = 320;
    private const uint Height = 240;
    private const float Near = 0.1f;
    private const float Far = 50f;

    private static PbrScene Scene(int lights, int seed, bool directional = true)
    {
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(new Vector3(1, 2, 3), new Vector3(0, 1, -10), Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 3f, Width / (float)Height, Near, Far),
                Position = new Vector3(1, 2, 3),
            },
        };
        // A directional light among the others: it owns a slot and is never binned.
        if (directional) scene.Lights.Add(new PbrLight { Type = PbrLightType.Directional, Direction = Vector3.UnitY });
        var random = new Random(seed);
        for (var i = 0; i < lights; i++)
        {
            scene.Lights.Add(new PbrLight
            {
                Type = i % 3 == 0 ? PbrLightType.Spot : PbrLightType.Point,
                Position = new Vector3(
                    (float)random.NextDouble() * 30f - 15f, (float)random.NextDouble() * 8f, 3f - (float)random.NextDouble() * 40f),
                Range = 0.5f + (float)random.NextDouble() * 6f,
            });
        }
        return scene;
    }

    /// <summary>The masks light binning fills for the scene, and its grid.</summary>
    private static (uint[] Masks, ClusterGrid Grid) Bin(PbrScene scene)
    {
        // The near and far the frame's binning takes from the projection, not the ones the projection was made from.
        ViewDepthMapping.TryCreate(scene.Camera.Projection, out _, out var near, out var far);
        var grid = ClusterGrid.For(scene.Camera.Projection, Width, Height, near, far);
        var depths = new float[ClusterBinning.ZSlices + 1];
        ClusterBinning.FillSliceDepths(near, far, depths);
        var lights = new List<CullLightGpu>();
        for (var slot = 0; slot < scene.Lights.Count; slot++)
            if (scene.Lights[slot].Type != PbrLightType.Directional)
                lights.Add(ClusterBinning.CullLight(scene.Lights[slot], scene.Camera.View, slot));
        var masks = new uint[grid.FroxelCount * ClusterBinning.MaskWordsPerFroxel];
        ClusterBinning.Bin(grid, depths, lights.ToArray(), masks);
        return (masks, grid);
    }

    [Test]
    [Arguments(1)]
    [Arguments(40)]
    [Arguments(63)]
    public async Task a_froxel_holds_as_many_lights_as_its_mask_has_bits(int lights)
    {
        var scene = Scene(lights, seed: lights);
        var (masks, grid) = Bin(scene);
        var expected = new int[lights + 1];
        for (var froxel = 0; froxel < grid.FroxelCount; froxel++)
            expected[BitOperations.PopCount(masks[froxel * 2]) + BitOperations.PopCount(masks[froxel * 2 + 1])]++;

        var occupancy = LightGridOccupancy.Measure(scene, Width, Height);

        await Assert.That(occupancy.Froxels).IsEqualTo(grid.FroxelCount);
        await Assert.That(occupancy.Lights).IsEqualTo(lights);
        await Assert.That(occupancy.Tests).IsEqualTo((long)grid.FroxelCount * lights);
        // Some froxel is lit and some is not, or the comparison below would say nothing.
        await Assert.That(occupancy.OccupiedFroxels).IsGreaterThan(0);
        await Assert.That(occupancy.OccupiedFroxels).IsLessThan(grid.FroxelCount);
        for (var count = 0; count <= lights; count++)
        {
            var found = count <= occupancy.Largest ? occupancy.FroxelsByCount[count] : 0;
            await Assert.That(found).IsEqualTo(expected[count]).Because($"froxels that {count} lights reach");
        }
    }

    [Test]
    public async Task lights_past_the_frame_limit_are_counted()
    {
        // More lights than a frame shades, all on one spot: every froxel that one reaches, all of them reach.
        var lights = FrameUniformsGpu.MaxSceneLights * 4 + 44;
        var scene = Scene(0, seed: 0);
        for (var i = 0; i < lights; i++)
            scene.Lights.Add(new PbrLight { Type = PbrLightType.Point, Position = new Vector3(0, 1, -10), Range = 3f });
        var one = Scene(0, seed: 0);
        one.Lights.Add(new PbrLight { Type = PbrLightType.Point, Position = new Vector3(0, 1, -10), Range = 3f });

        var occupancy = LightGridOccupancy.Measure(scene, Width, Height);
        var single = LightGridOccupancy.Measure(one, Width, Height);

        await Assert.That(single.OccupiedFroxels).IsGreaterThan(0);
        await Assert.That(occupancy.Lights).IsEqualTo(lights);
        await Assert.That(occupancy.Largest).IsEqualTo(lights);
        await Assert.That(occupancy.OccupiedFroxels).IsEqualTo(single.OccupiedFroxels);
        await Assert.That(occupancy.FroxelsByCount[lights]).IsEqualTo(single.OccupiedFroxels);
        await Assert.That(occupancy.References).IsEqualTo((long)lights * single.OccupiedFroxels);
        // A list of 62 cuts every occupied froxel short, by all its lights but 62; one of every light cuts none.
        await Assert.That(occupancy.FroxelsOver(62)).IsEqualTo(single.OccupiedFroxels);
        await Assert.That(occupancy.ReferencesOver(62)).IsEqualTo((long)(lights - 62) * single.OccupiedFroxels);
        await Assert.That(occupancy.FroxelsOver(lights)).IsEqualTo(0);
        await Assert.That(occupancy.ReferencesOver(lights)).IsEqualTo(0);
        await Assert.That(occupancy.Percentile(0.5)).IsEqualTo(lights);
    }

    [Test]
    public async Task the_figures_add_up()
    {
        var occupancy = LightGridOccupancy.Measure(Scene(500, seed: 7), Width, Height);

        var froxels = 0;
        var references = 0L;
        for (var count = 0; count <= occupancy.Largest; count++)
        {
            froxels += occupancy.FroxelsByCount[count];
            references += (long)count * occupancy.FroxelsByCount[count];
        }
        await Assert.That(froxels).IsEqualTo(occupancy.Froxels);
        await Assert.That(references).IsEqualTo(occupancy.References);
        await Assert.That(occupancy.FroxelsOver(0)).IsEqualTo(occupancy.OccupiedFroxels);
        await Assert.That(occupancy.ReferencesOver(0)).IsEqualTo(occupancy.References);
        await Assert.That(occupancy.FroxelsByCount[occupancy.Largest]).IsGreaterThan(0);
        // Percentiles rise with the share, from the smallest occupied froxel to the largest.
        await Assert.That(occupancy.Percentile(0)).IsGreaterThanOrEqualTo(1);
        await Assert.That(occupancy.Percentile(0.5)).IsLessThanOrEqualTo(occupancy.Percentile(0.95));
        await Assert.That(occupancy.Percentile(1)).IsEqualTo(occupancy.Largest);
        // No froxel holds more than the largest, and the one that holds it is over anything less.
        await Assert.That(occupancy.FroxelsOver(occupancy.Largest)).IsEqualTo(0);
        await Assert.That(occupancy.FroxelsOver(occupancy.Largest - 1)).IsEqualTo(occupancy.FroxelsByCount[occupancy.Largest]);
    }

    [Test]
    public async Task a_scene_without_point_or_spot_lights_occupies_nothing()
    {
        var occupancy = LightGridOccupancy.Measure(Scene(0, seed: 0), Width, Height);

        await Assert.That(occupancy.Lights).IsEqualTo(0);
        await Assert.That(occupancy.OccupiedFroxels).IsEqualTo(0);
        await Assert.That(occupancy.Largest).IsEqualTo(0);
        await Assert.That(occupancy.References).IsEqualTo(0);
        await Assert.That(occupancy.Percentile(0.95)).IsEqualTo(0);
        await Assert.That(occupancy.FroxelsByCount[0]).IsEqualTo(occupancy.Froxels);
    }

    [Test]
    public async Task a_projection_binning_does_not_support_is_refused()
    {
        var scene = Scene(4, seed: 1);
        scene.Camera.Projection = Matrix4x4.Identity with { M12 = 0.5f };

        await Assert.That(() => LightGridOccupancy.Measure(scene, Width, Height)).Throws<ArgumentException>();
    }
}
