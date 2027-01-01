using System.Numerics;

namespace Paradise.Rendering.Pbr;

/// <summary>How many lights reach each froxel of the Forward+ light grid, for a scene seen at a frame size: what every
/// froxel's light set holds, nothing cut short.</summary>
/// <remarks>A diagnostic for choosing a light budget (#553), not a part of any frame. It counts every light of the
/// scene that can add light, those past <see cref="PbrRenderer.LightBudget"/> too, with the CPU reference <c>lightCull.slang</c>
/// is tested against: one sphere-box test for every froxel and light, so thousands of lights at a large frame take
/// seconds. A directional light reaches every froxel, as it does in the lists. <see cref="MeasureDecals"/> and
/// <see cref="MeasureFogVolumes"/> count the scene's decals and fog volumes the same way (#621); what is called a
/// light here is then a decal or a volume.</remarks>
public sealed class LightGridOccupancy
{
    private readonly int[] _froxelsByCount;

    private LightGridOccupancy(int tilesX, int tilesY, int slices, int lights, int[] froxelsByCount)
    {
        TilesX = tilesX;
        TilesY = tilesY;
        Slices = slices;
        Lights = lights;
        _froxelsByCount = froxelsByCount;
        for (var count = 1; count < froxelsByCount.Length; count++)
        {
            OccupiedFroxels += froxelsByCount[count];
            References += (long)count * froxelsByCount[count];
        }
    }

    /// <summary>Froxel tiles across the frame, 32 pixels each.</summary>
    public int TilesX { get; }

    /// <summary>Froxel tiles down the frame.</summary>
    public int TilesY { get; }

    /// <summary>Depth slices of every tile; one where the sets are a tile column's, as a marched fog's volumes are.</summary>
    public int Slices { get; }

    public int Froxels => TilesX * TilesY * Slices;

    /// <summary>Lights binned, directional ones (which reach every froxel) included.</summary>
    public int Lights { get; }

    /// <summary>Sphere-box tests binning makes when every froxel tests every light, as <c>lightCull.slang</c> does.</summary>
    public long Tests => (long)Froxels * Lights;

    /// <summary>Froxels at least one light reaches.</summary>
    public int OccupiedFroxels { get; }

    /// <summary>Lights over all froxels: the slots their sets would hold together.</summary>
    public long References { get; }

    /// <summary>The most lights that reach one froxel.</summary>
    public int Largest => _froxelsByCount.Length - 1;

    /// <summary>Froxels by how many lights reach them: element n is the number of froxels exactly n lights reach,
    /// up to <see cref="Largest"/>.</summary>
    public ReadOnlySpan<int> FroxelsByCount => _froxelsByCount;

    /// <summary>Froxels more than <paramref name="capacity"/> lights reach: the lists a capacity would cut short.</summary>
    public int FroxelsOver(int capacity)
    {
        var froxels = 0;
        for (var count = Math.Max(capacity, 0) + 1; count < _froxelsByCount.Length; count++) froxels += _froxelsByCount[count];
        return froxels;
    }

    /// <summary>Lights a capacity would drop, over all froxels: what each froxel holds beyond it.</summary>
    public long ReferencesOver(int capacity)
    {
        var dropped = 0L;
        for (var count = Math.Max(capacity, 0) + 1; count < _froxelsByCount.Length; count++)
            dropped += (long)(count - capacity) * _froxelsByCount[count];
        return dropped;
    }

    /// <summary>The light count that <paramref name="share"/> of the occupied froxels stay at or under
    /// (0.95 for the 95th percentile); 0 when no froxel is occupied.</summary>
    public int Percentile(double share)
    {
        if (OccupiedFroxels == 0) return 0;
        var wanted = (long)Math.Ceiling(Math.Clamp(share, 0, 1) * OccupiedFroxels);
        var seen = 0L;
        for (var count = 1; count < _froxelsByCount.Length; count++)
        {
            seen += _froxelsByCount[count];
            if (seen >= wanted) return count;
        }
        return Largest;
    }

    /// <summary>Bins every light of <paramref name="scene"/> as its camera sees them in a frame of this size.</summary>
    /// <exception cref="ArgumentException">The camera's projection is not one light binning supports.</exception>
    public static LightGridOccupancy Measure(PbrScene scene, uint width, uint height)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (!ViewDepthMapping.TryCreate(scene.Camera.Projection, out _, out var near, out var far))
            throw new ArgumentException("The camera's projection is not one light binning supports.", nameof(scene));
        var grid = ClusterGrid.For(scene.Camera.Projection, width, height, near, far);
        var depths = new float[ClusterBinning.ZSlices + 1];
        ClusterBinning.FillSliceDepths(near, far, depths);

        var view = scene.Camera.View;
        var lights = new List<CullLightGpu>(scene.Lights.Count);
        foreach (var light in scene.Lights)
            if (light.AddsLight) lights.Add(ClusterBinning.CullLight(light, view, lights.Count));
        var binned = lights.ToArray();
        return Histogram(grid, ClusterBinning.ZSlices, binned.Length, froxel => ClusterBinning.CountFroxel(grid, depths, binned, froxel));
    }

    /// <summary>Bins every valid, enabled decal of <paramref name="scene"/>, those past
    /// <see cref="PbrRenderer.DecalBudget"/> too: the decals each froxel's fragments would walk.</summary>
    /// <exception cref="ArgumentException">The camera's projection is not one light binning supports.</exception>
    public static LightGridOccupancy MeasureDecals(PbrScene scene, uint width, uint height)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var transforms = new List<Matrix4x4>();
        foreach (var decal in scene.Decals.Volumes)
            if (decal.Enabled && DecalPacking.TryPack(decal, 0, out _)) transforms.Add(decal.Model);
        return MeasureBoxes(scene, width, height, transforms, columns: false);
    }

    /// <summary>Bins every fog volume of <paramref name="scene"/>, those past <see cref="PbrRenderer.FogVolumeBudget"/>
    /// too, as a frame of <paramref name="integration"/> does: a froxel for the froxel grid, whose cells would each
    /// test its froxel's volumes, and a screen tile for the march, whose pixels would each clip its tile's.</summary>
    /// <exception cref="ArgumentException">The camera's projection is not one light binning supports.</exception>
    public static LightGridOccupancy MeasureFogVolumes(PbrScene scene, uint width, uint height, PbrFogIntegration integration)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var transforms = new List<Matrix4x4>(scene.FogVolumes.Count);
        foreach (var volume in scene.FogVolumes) transforms.Add(volume.Transform);
        return MeasureBoxes(scene, width, height, transforms, integration == PbrFogIntegration.RayMarch);
    }

    private static LightGridOccupancy MeasureBoxes(PbrScene scene, uint width, uint height, List<Matrix4x4> transforms, bool columns)
    {
        if (!ViewDepthMapping.TryCreate(scene.Camera.Projection, out _, out var near, out var far))
            throw new ArgumentException("The camera's projection is not one light binning supports.", nameof(scene));
        var grid = ClusterGrid.For(scene.Camera.Projection, width, height, near, far);
        var depths = new float[ClusterBinning.ZSlices + 1];
        ClusterBinning.FillSliceDepths(near, far, depths);
        var boxes = new CullBoxGpu[transforms.Count];
        for (var slot = 0; slot < boxes.Length; slot++)
            boxes[slot] = ClusterBinning.CullBox(transforms[slot], scene.Camera.View, scene.Camera.Position, slot);
        return columns
            ? Histogram(grid, 1, boxes.Length, tile => ClusterBinning.CountColumn(grid, boxes, tile))
            : Histogram(grid, ClusterBinning.ZSlices, boxes.Length, froxel => ClusterBinning.CountBoxes(grid, depths, boxes, froxel));
    }

    /// <summary>The sets of <paramref name="slices"/> slices of tiles by how many things reach them.</summary>
    private static LightGridOccupancy Histogram(ClusterGrid grid, int slices, int things, Func<int, int> countOf)
    {
        // A slice a worker: each fills its own histogram, and they are added up afterwards.
        var bySlice = new int[slices][];
        var tiles = grid.TilesX * grid.TilesY;
        Parallel.For(0, slices, slice =>
        {
            var histogram = new int[things + 1];
            for (var tile = 0; tile < tiles; tile++)
                histogram[countOf(slice * tiles + tile)]++;
            bySlice[slice] = histogram;
        });

        var largest = 0;
        foreach (var histogram in bySlice)
            for (var count = histogram.Length - 1; count > largest; count--)
                if (histogram[count] != 0) largest = count;
        var froxelsByCount = new int[largest + 1];
        foreach (var histogram in bySlice)
            for (var count = 0; count <= largest; count++) froxelsByCount[count] += histogram[count];
        return new LightGridOccupancy(grid.TilesX, grid.TilesY, slices, things, froxelsByCount);
    }
}
