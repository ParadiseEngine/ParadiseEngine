using System.Numerics;

namespace Paradise.Rendering.Pbr;

/// <summary>How many point and spot lights reach each froxel of the Forward+ light grid, for a scene seen at a frame
/// size: what every froxel's light list would hold if nothing cut it short.</summary>
/// <remarks>A diagnostic for choosing a light budget and a froxel's capacity (#553), not a part of any frame. It
/// counts every point and spot light of the scene, those past <see cref="FrameUniformsGpu.MaxSceneLights"/> too, with
/// the CPU reference <c>lightCull.slang</c> is tested against: one sphere-box test for every froxel and light, so
/// thousands of lights at a large frame take seconds.</remarks>
public sealed class LightGridOccupancy
{
    private readonly int[] _froxelsByCount;

    private LightGridOccupancy(int tilesX, int tilesY, int lights, int[] froxelsByCount)
    {
        TilesX = tilesX;
        TilesY = tilesY;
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

    /// <summary>Depth slices of every tile.</summary>
    public int Slices => ClusterBinning.ZSlices;

    public int Froxels => TilesX * TilesY * Slices;

    /// <summary>Point and spot lights binned: directional lights reach every froxel and are not.</summary>
    public int Lights { get; }

    /// <summary>Sphere-box tests binning makes when every froxel tests every light, as <c>lightCull.slang</c> does.</summary>
    public long Tests => (long)Froxels * Lights;

    /// <summary>Froxels at least one light reaches.</summary>
    public int OccupiedFroxels { get; }

    /// <summary>Lights over all froxels: the slots their lists would hold together.</summary>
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

    /// <summary>Bins every point and spot light of <paramref name="scene"/> as its camera sees them in a frame of
    /// this size.</summary>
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
        for (var slot = 0; slot < scene.Lights.Count; slot++)
            if (scene.Lights[slot].Type != PbrLightType.Directional)
                lights.Add(ClusterBinning.CullLight(scene.Lights[slot], view, slot));
        var binned = lights.ToArray();

        // A slice a worker: each fills its own histogram, and they are added up afterwards.
        var bySlice = new int[ClusterBinning.ZSlices][];
        var tiles = grid.TilesX * grid.TilesY;
        Parallel.For(0, ClusterBinning.ZSlices, slice =>
        {
            var histogram = new int[binned.Length + 1];
            for (var tile = 0; tile < tiles; tile++)
                histogram[ClusterBinning.CountFroxel(grid, depths, binned, slice * tiles + tile)]++;
            bySlice[slice] = histogram;
        });

        var largest = 0;
        foreach (var histogram in bySlice)
            for (var count = histogram.Length - 1; count > largest; count--)
                if (histogram[count] != 0) largest = count;
        var froxelsByCount = new int[largest + 1];
        foreach (var histogram in bySlice)
            for (var count = 0; count <= largest; count++) froxelsByCount[count] += histogram[count];
        return new LightGridOccupancy(grid.TilesX, grid.TilesY, binned.Length, froxelsByCount);
    }
}
