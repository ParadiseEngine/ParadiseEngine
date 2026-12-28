using System.Globalization;

namespace Paradise.Rendering.Pbr.Benchmarks;

/// <summary><c>--volume-grid</c>: what the light grid's sets hold of the scenarios' decals and fog volumes, from
/// <see cref="LightGridOccupancy"/> (#621). Given alone; it draws nothing and needs no GPU.</summary>
/// <remarks>The decals and fog volumes are <c>--decals</c>' and <c>--fog-volumes</c>', on the field the scenarios put
/// them on, seen by the stress scene's camera. The figures follow the scene and the frame size alone, so every machine
/// prints the same.</remarks>
internal static class VolumeGrid
{
    private static readonly int[] s_decals = [32, 256, 1024];
    private static readonly int[] s_fogVolumes = [16, 256, 1024];
    private static readonly (uint Width, uint Height)[] s_frames = [(1280, 720), (1920, 1080), (3840, 2160)];

    public static int Run()
    {
        Console.WriteLine("Sets are a froxel's (a 32 px tile in one of 32 depth slices) or, for a marched fog, a screen tile's.");
        Console.WriteLine("Every set tests every decal or volume, so Tests is what binning does a frame.");
        Console.WriteLine("Occupied: sets that name any. Mean, p95 and Largest: how many an occupied set names, which is what a");
        Console.WriteLine("fragment, a fog cell or a marched pixel there walks, where it walked every one before.");
        Console.WriteLine("Records: four words a set. Lists at most: 16 bits a set and member, were every slot past the masks.");

        Table("Decals: a froxel's set", "Decals", s_decals,
            (count, width, height) => LightGridOccupancy.MeasureDecals(Scene(count, 0, width, height), width, height));
        Table("Fog volumes in the froxel grid: a froxel's set", "Volumes", s_fogVolumes,
            (count, width, height) => LightGridOccupancy.MeasureFogVolumes(Scene(0, count, width, height), width, height, PbrFogIntegration.Froxels));
        Table("Fog volumes marched: a screen tile's set", "Volumes", s_fogVolumes,
            (count, width, height) => LightGridOccupancy.MeasureFogVolumes(Scene(0, count, width, height), width, height, PbrFogIntegration.RayMarch));
        return 0;
    }

    private static void Table(string title, string kind, int[] counts, Func<int, uint, uint, LightGridOccupancy> measure)
    {
        Console.WriteLine();
        Console.WriteLine($"### {title}");
        Console.WriteLine();
        Console.WriteLine($"| {kind} | Frame | Sets | Tests, M | Occupied | Mean | p95 | Largest | Records, MB | Lists at most, MB |");
        Console.WriteLine("|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var count in counts)
        {
            foreach (var (width, height) in s_frames)
            {
                var occupancy = measure(count, width, height);
                var occupied = Math.Max(occupancy.OccupiedFroxels, 1);
                Console.WriteLine(Invariant(
                    $"| {occupancy.Lights} | {width}x{height} | {occupancy.Froxels} | {occupancy.Tests / 1e6:0.0} | {100.0 * occupancy.OccupiedFroxels / occupancy.Froxels:0.0}% | {(double)occupancy.References / occupied:0.0} | {occupancy.Percentile(0.95)} | {occupancy.Largest} | {Megabytes((long)occupancy.Froxels * 16)} | {Megabytes(occupancy.References * 2)} |"));
            }
        }
    }

    private static PbrScene Scene(int decals, int fogVolumes, uint width, uint height)
    {
        var options = Options.Parse([]) with { Width = width, Height = height, Decals = decals, FogVolumes = fogVolumes };
        var scene = new PbrScene { Camera = StressScene.Camera(options) };
        StressScene.AddDecals(scene, options);
        StressScene.AddFogVolumes(scene, options);
        return scene;
    }

    private static string Megabytes(long bytes) => (bytes / 1048576.0).ToString("0.00", CultureInfo.InvariantCulture);

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
