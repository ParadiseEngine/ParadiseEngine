using System.Globalization;

namespace Paradise.Rendering.Pbr.Benchmarks;

/// <summary><c>--light-grid [counts]</c>: what the Forward+ froxels would hold with more lights than a frame shades
/// today, from <see cref="LightGridOccupancy"/> (#553). Given alone; it draws nothing and needs no GPU.</summary>
/// <remarks>The lights are the <c>lights</c> scenario's, in its proportions (40 point lights in view, 8 spot lights
/// and 15 point lights off screen of every 63), laid out two ways: on the scenario's field, where more lights
/// stand closer together, and on a field grown to keep the scenario's spacing, where more lights reach further
/// out. The figures follow the scene and the frame size alone, so every machine prints the same.</remarks>
internal static class LightGrid
{
    private static readonly int[] s_defaultCounts = [63, 256, 1024, 4096];
    private static readonly (uint Width, uint Height)[] s_frames = [(1280, 720), (1920, 1080), (3840, 2160)];

    // A list of 8, 16 or 32 words a froxel holds this many lights: a count word, then two 16-bit slots a word.
    private static readonly (int Words, int Lights)[] s_lists = [(8, 14), (16, 30), (32, 62)];

    public static int Run(string[] args)
    {
        var counts = args.Length == 0
            ? s_defaultCounts
            : [.. args[0].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(v => int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? count : 0)];
        // What is not a count parses as 0, so one message covers it and a count below 1.
        if (counts.Length == 0 || counts.Any(count => count < 1))
            throw new ArgumentException($"--light-grid takes light counts, each at least 1, such as 63,256,1024,4096, not '{args[0]}'.");

        Console.WriteLine("Froxels are 32 px tiles in 32 depth slices. Every froxel tests every light, so Tests is what binning does a frame.");
        Console.WriteLine("Occupied: froxels a light reaches. Mean, p95 and Largest: lights in an occupied froxel.");
        Console.WriteLine("Over K: occupied froxels more than K lights reach and, in brackets, the share of all froxel-light pairs a list of K would drop.");
        Console.WriteLine("Exact lists: one word a froxel and 16 bits a froxel-light pair, the least a list of any length takes.");
        Console.WriteLine();
        Console.WriteLine("| Frame | Froxels | " + string.Join(" | ", s_lists.Select(list => $"Lists of {list.Lights}, MB")) + " |");
        Console.WriteLine("|---|---:|" + string.Concat(s_lists.Select(_ => "---:|")));
        foreach (var (width, height) in s_frames)
        {
            var froxels = LightGridOccupancy.Measure(Scene(0, width, height, 1f), width, height).Froxels;
            Console.WriteLine(Invariant($"| {width}x{height} | {froxels} | ")
                + string.Join(" | ", s_lists.Select(list => Megabytes((long)froxels * list.Words * 4))) + " |");
        }

        Table("Dense: the `lights` scenario's field holds every light", counts, _ => 1f);
        // A grid of n lights has about sqrt(n) lights a side, so the side grows with it to keep their spacing.
        Table("Spread: the field grows to keep the `lights` scenario's spacing", counts, count => MathF.Max(1f, MathF.Sqrt(count / 63f)));
        return 0;
    }

    private static void Table(string title, int[] counts, Func<int, float> field)
    {
        Console.WriteLine();
        Console.WriteLine($"### {title}");
        Console.WriteLine();
        Console.WriteLine("| Lights | Frame | Tests, M | Occupied | Mean | p95 | Largest | "
            + string.Join(" | ", s_lists.Select(list => $"Over {list.Lights}")) + " | Exact lists, MB |");
        Console.WriteLine("|---:|---|---:|---:|---:|---:|---:|" + string.Concat(s_lists.Select(_ => "---:|")) + "---:|");
        foreach (var count in counts)
        {
            foreach (var (width, height) in s_frames)
            {
                var occupancy = LightGridOccupancy.Measure(Scene(count, width, height, field(count)), width, height);
                var occupied = Math.Max(occupancy.OccupiedFroxels, 1);
                var pairs = Math.Max(occupancy.References, 1);
                var over = s_lists.Select(list => Invariant(
                    $"{100.0 * occupancy.FroxelsOver(list.Lights) / occupied:0.0}% ({100.0 * occupancy.ReferencesOver(list.Lights) / pairs:0.0}%)"));
                Console.WriteLine(Invariant(
                    $"| {occupancy.Lights} | {width}x{height} | {occupancy.Tests / 1e6:0.0} | {100.0 * occupancy.OccupiedFroxels / occupancy.Froxels:0.0}% | {(double)occupancy.References / occupied:0.0} | {occupancy.Percentile(0.95)} | {occupancy.Largest} | ")
                    + string.Join(" | ", over)
                    + $" | {Megabytes((long)occupancy.Froxels * 4 + occupancy.References * 2)} |");
            }
        }
    }

    /// <summary>The stress scene's camera and <paramref name="count"/> point and spot lights in the <c>lights</c>
    /// scenario's proportions, without its sun: a directional light is never binned.</summary>
    private static PbrScene Scene(int count, uint width, uint height, float field)
    {
        var spot = (int)Math.Round(count * 8 / 63.0);
        var offScreen = (int)Math.Round(count * 15 / 63.0);
        var options = Options.Parse([]) with
        {
            Width = width, Height = height,
            PointLights = count - spot - offScreen, SpotLights = spot, OffScreenLights = offScreen, LightField = field,
        };
        var scene = new PbrScene { Camera = StressScene.Camera(options) };
        StressScene.AddLights(scene, options);
        return scene;
    }

    private static string Megabytes(long bytes) => (bytes / 1048576.0).ToString("0.00", CultureInfo.InvariantCulture);

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
