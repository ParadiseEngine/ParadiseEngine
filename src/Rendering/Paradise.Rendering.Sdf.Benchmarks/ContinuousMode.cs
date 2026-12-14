using System.Diagnostics;
using Paradise.Features;
using Paradise.Rendering.Benchmarking;

namespace Paradise.Rendering.Sdf.Benchmarks;

/// <summary><c>--mode continuous</c>: each scene's frames back to back with <c>--in-flight</c> frames in flight, each
/// observed to finish without stalling the next, and a control run that measures nothing but the loop (#526).</summary>
internal static class ContinuousMode
{
    // Update is the scene's motion (--orbit, --moving, --walk); RenderFrame is the renderer's whole call, which holds
    // the backend's wait for a free frame in flight.
    private static readonly string[] s_phases = ["Update", "RenderFrame"];

    /// <param name="createBackend">Makes a headless backend of the given size with the given frames in flight.</param>
    /// <param name="configure">Applies the scene options (--shadows, --ao, ...) to a built scene.</param>
    /// <param name="mover">The per-frame motion of a built scene, by frame index.</param>
    public static int Run(Options options, Func<uint, uint, int, IReadbackRenderer> createBackend, Action<SdfScene> configure,
        Func<SdfScene, Action<int>> mover)
    {
        Console.WriteLine($"{options.Backend}, {options.Width}x{options.Height}, {options.Frames} frames after {options.Warmup} warm-up, continuous, {options.InFlight} in flight.");
        Console.WriteLine();
        Console.WriteLine($"| Scene | {ContinuousReport.Header(s_phases)}");
        Console.WriteLine("|---|" + ContinuousReport.Rule(s_phases.Length));
        foreach (var bench in BenchScenes.All)
        {
            if (options.Only is { } only && !only.Any(o => bench.Name.Equals(o, StringComparison.OrdinalIgnoreCase)
                || (o.EndsWith('*') && bench.Name.StartsWith(o[..^1], StringComparison.OrdinalIgnoreCase)))) continue;
            var lead = $"| {bench.Name} | ";
            Row(lead, Measure(options, bench, control: false, createBackend, configure, mover), control: false);
            if (options.Control) Row(lead, Measure(options, bench, control: true, createBackend, configure, mover), control: true);
        }
        return 0;
    }

    private static void Row(string lead, ContinuousSummary summary, bool control)
    {
        Console.WriteLine(lead + ContinuousReport.Cells(summary, control, summary.CpuP50));
        foreach (var note in ContinuousReport.Notes(summary, control, s_phases)) Console.WriteLine(note);
    }

    private static ContinuousSummary Measure(Options options, BenchScene bench, bool control, Func<uint, uint, int, IReadbackRenderer> createBackend,
        Action<SdfScene> configure, Func<SdfScene, Action<int>> mover)
    {
        using var backend = createBackend(options.Width, options.Height, options.InFlight);
        using var sdf = new SdfRenderer(backend, new FeatureSwitches(FeatureOverrides.Parse(options.Features)), options.Width, options.Height);
        var scene = bench.Build(sdf.AspectRatio);
        configure(scene);
        var move = mover(scene);
        var timed = !control && options.Timestamps && backend.SupportsPassTiming;
        backend.PassTimingEnabled = timed;
        var settings = new ContinuousSettings(Math.Max(options.Warmup, bench.MinimumWarmup), options.Frames, Observe: !control, ReadTimings: timed,
            options.StallFactor);
        var clock = new Stopwatch();
        var summary = ContinuousRun.Execute(new RendererSignals(backend), settings, s_phases.Length, (i, cpu) =>
        {
            if (control)
            {
                move(i);
                sdf.RenderFrame(scene);
                return;
            }
            clock.Restart();
            move(i);
            cpu[0] = clock.Elapsed.TotalMilliseconds;
            clock.Restart();
            sdf.RenderFrame(scene);
            cpu[1] = clock.Elapsed.TotalMilliseconds;
        });
        backend.PassTimingEnabled = false;
        return summary;
    }
}
