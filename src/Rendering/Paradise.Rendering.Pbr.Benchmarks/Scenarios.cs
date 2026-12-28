namespace Paradise.Rendering.Pbr.Benchmarks;

/// <summary>A named workload for one group of the optimization items in #517: the options it runs with,
/// the items it measures, and which figures those items should move.</summary>
/// <remarks>The command line's other options are read after the scenario's own, so they override them; <c>--with</c> adds to them.</remarks>
internal sealed record Scenario(string Name, string Items, string Read, string[] Arguments);

internal static class Scenarios
{
    public static readonly Scenario[] All =
    [
        new("lights",
            "lights (#369), 64 of them: what the froxel masks hold",
            "Main, LightCull.Bin, cpu.Setup",
            ["--instances", "12500", "--only", "CPU path", "--point-lights", "40", "--spot-lights", "8", "--off-screen-lights", "15", "--passes", "true"]),
        new("lights-256",
            "the default light budget (#553)",
            "as lights, with 256 lights on the same field: 192 of them past the froxel masks, in lists",
            ["--instances", "12500", "--only", "CPU path", "--point-lights", "162", "--spot-lights", "32", "--off-screen-lights", "61", "--passes", "true"]),
        new("lights-1024",
            "the most lights a frame shades (#553)",
            "as lights, with 1,024 lights on the same field; --light-field 4 spreads them out at the lights scenario's spacing",
            ["--instances", "12500", "--only", "CPU path", "--point-lights", "649", "--spot-lights", "130", "--off-screen-lights", "244", "--passes", "true"]),
        new("decals",
            "decals (#369 item 2, #621), 32 of them: the most a frame drew before their froxel sets",
            "Main, whose every fragment walks its decals, LightCull.Bin, cpu.Setup",
            ["--instances", "12500", "--only", "CPU path", "--decals", "32", "--passes", "true"]),
        new("decals-256",
            "the default decal budget (#621)",
            "as decals, with 256 decals on the same field: 192 of them past the froxel masks, in lists",
            ["--instances", "12500", "--only", "CPU path", "--decals", "256", "--passes", "true"]),
        new("decals-1024",
            "the most decals a frame draws (#621)",
            "as decals, with 1,024 decals on the same field, each overlapping its neighbours",
            ["--instances", "12500", "--only", "CPU path", "--decals", "1024", "--passes", "true"]),
        new("fog-volumes",
            "fog volumes (#369 item 2, #621), 16 of them: the most a scene held before their froxel sets",
            "Fog.Froxels.Scatter, or Fog.Integrate with --fog-integration march, LightCull.Bin, cpu.Setup",
            ["--instances", "12500", "--only", "CPU path", "--fog-volumes", "16", "--passes", "true"]),
        new("fog-volumes-256",
            "the default fog volume budget (#621)",
            "as fog-volumes, with 256 volumes on the same field: 192 of them past the froxel masks, in lists",
            ["--instances", "12500", "--only", "CPU path", "--fog-volumes", "256", "--passes", "true"]),
        new("shadows",
            "shadow caching, shadow update budget, caster culling by receivers",
            "Shadow.Atlas, Shadow calls, cpu.Compile; a static scene is what caching saves most on",
            ["--instances", "12500", "--only", "CPU path", "--point-lights", "8", "--shadowed-lights", "8", "--spot-lights", "8", "--shadowed-spot-lights", "8", "--passes", "true"]),
        new("shadows-moving",
            "shadow caching, shadow update budget",
            "as shadows, with 500 casters moving every frame: what caching has to keep redrawing",
            ["--instances", "12500", "--only", "CPU path", "--point-lights", "8", "--shadowed-lights", "8", "--spot-lights", "8", "--shadowed-spot-lights", "8", "--moving", "500", "--passes", "true"]),
        new("culling",
            "spatial index for CPU culling, screen-size culling",
            "cpu.Partition and cpu.Compile, Scene and Shadow calls, Engine",
            ["--instances", "50000", "--debris", "50000", "--moving", "1000", "--only", "CPU path", "--passes", "true"]),
        new("recording",
            "parallel command recording",
            "cpu.Compile and Submit, which recording on worker threads divides",
            ["--instances", "12500,50000", "--only", "CPU path", "--passes", "true"]),
        new("skinning",
            "skinning once per frame, compact skinned vertices, morph targets",
            "the passes that draw the characters, each skinning them again: Shadow.Atlas, Prepass.DepthNormal, MotionVectors.Geometry, "
            + "Main.DepthPrime and Main; the field is left out, so they time the characters alone",
            ["--instances", "0", "--skinned", "1000", "--with", "ssao,taa", "--only", "CPU path", "--passes", "true"]),
        new("transparency",
            "order-independent transparency, refraction, dithered fade",
            "Main (the transparent draws are in it), cpu.Compile, Scene calls",
            ["--instances", "12500", "--transparent", "2000", "--only", "CPU path", "--passes", "true"]),
        new("mixed",
            "occlusion for CPU-path draws in GPU-driven frames (#466), meshlets and cluster culling",
            "how much of the GPU-driven rows the characters and transparent instances, left on the CPU path, still cost",
            ["--instances", "50000", "--skinned", "200", "--transparent", "500", "--only", "GPU-driven", "--passes", "true"]),
        new("startup",
            "persistent Vulkan pipeline cache, Dawn pipeline cache on desktop, pipeline warm-up",
            "Start: the renderer's creation and its first frame, with every feature compiling its pipelines",
            ["--instances", "12500", "--with", "all", "--point-lights", "16", "--shadowed-lights", "4", "--skinned", "50", "--transparent", "50",
             "--frames", "10", "--warmup", "0", "--only", "CPU path", "--repeat", "3"]),
        new(Traversal.Name,
            "pipeline warm-up (#522): pipelines first built after start-up",
            "each step's frame: the pipelines it built, their time and cache outcome, and the frame against the steady frames after it",
            ["--instances", "12500", "--frames", "5"]),
        new("memory",
            "compact vertex formats, 16-bit indices",
            "the geometry line: vertex and index bytes of every primitive the scene uploaded",
            ["--instances", "12500", "--skinned", "100", "--frames", "5", "--warmup", "1", "--only", "CPU path"]),
    ];

    public static Scenario Find(string name) =>
        Array.Find(All, s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"Unknown scenario '{name}'; use all, or one of {string.Join(", ", All.Select(s => s.Name))}.");

    /// <summary>Splits <c>--scenario a,b</c> out of the command line: the scenarios it names, in order
    /// (every one for <c>all</c>), and the rest of the arguments.</summary>
    public static (Scenario[] Scenarios, string[] Others) Extract(string[] args)
    {
        var index = Array.IndexOf(args, "--scenario");
        if (index < 0) return ([], args);
        if (index + 1 >= args.Length) throw new ArgumentException("Option '--scenario' has no value.");
        var names = args[index + 1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var scenarios = names.Length == 1 && names[0].Equals("all", StringComparison.OrdinalIgnoreCase)
            ? All
            : [.. names.Select(Find)];
        return (scenarios, [.. args[..index], .. args[(index + 2)..]]);
    }
}
