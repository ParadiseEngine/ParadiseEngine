using System.Numerics;
using Paradise.Features;
using Paradise.Rendering.Benchmarking;
using Paradise.Rendering.Vulkan;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Benchmarks;

/// <summary><c>--mode continuous</c>: the stress scene's frames back to back with <c>--in-flight</c> frames in flight,
/// each observed to finish without stalling the next, and a control run that measures nothing but the loop (#526).</summary>
internal static class ContinuousMode
{
    // Engine is every phase before Submit, as in the isolated table; Submit includes the backend's wait for a free
    // frame in flight.
    private static readonly string[] s_cpuColumns = ["Engine", "Submit"];

    public static void Run(Options options, Configuration[] configurations)
    {
        Console.WriteLine($"| Instances | Backend | Path | {ContinuousReport.Header(s_cpuColumns)}");
        Console.WriteLine("|---:|---|---|" + ContinuousReport.Rule(s_cpuColumns.Length));
        foreach (var instances in options.InstanceCounts)
        {
            foreach (var configuration in configurations)
            {
                if (options.Only is { } only && !configuration.Name.Contains(only, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var backend in options.Backends)
                {
                    for (var run = 1; run <= options.Repeat; run++)
                    {
                        var path = options.Repeat > 1 ? $"{configuration.Name} (run {run})" : configuration.Name;
                        var lead = $"| {instances} | {Backends.Label(backend)} | {path} | ";
                        Row(lead, Measure(options, backend, configuration, instances, control: false, lead), control: false);
                        if (options.Control) Row(lead, Measure(options, backend, configuration, instances, control: true, lead), control: true);
                    }
                }
            }
        }
    }

    private static void Row(string lead, ContinuousSummary? summary, bool control)
    {
        if (summary is null) return;
        var engine = summary.CpuP50[..^1].Sum();
        Console.WriteLine(lead + ContinuousReport.Cells(summary, control, engine, summary.CpuP50[^1]));
        foreach (var note in ContinuousReport.Notes(summary, control, CpuPhases.Names)) Console.WriteLine(note);
        PathReport.PrintPending();
    }

    private static ContinuousSummary? Measure(Options options, string backendName, Configuration configuration, int instanceCount, bool control, string lead)
    {
        IReadbackRenderer backend;
        try
        {
            backend = Backends.Create(backendName, configuration.MultiDraw, options.Width, options.Height, options.PipelineCache, options.InFlight,
                options.ParallelPipelines, options.SkipShaderOptimizations, options.UseDxc);
        }
        catch (Exception error) when (error is AdapterUnavailableException or VulkanUnavailableException or DllNotFoundException)
        {
            Console.WriteLine($"{lead}unavailable: {error.Message} |");
            return null;
        }
        using var _ = backend;
        var missing = configuration switch
        {
            { GpuDriven: true } when !backend.SupportsIndirectFirstInstance => "indirect first instance",
            { MultiDraw: true } when !backend.SupportsMultiDrawIndirect => "multi-draw indirect",
            _ => null,
        };
        if (missing is not null)
        {
            Console.WriteLine($"{lead}{missing} not offered by this adapter |");
            return null;
        }
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(FeatureOverrides.Parse(options.Features)), options.Width, options.Height);
        var content = StressScene.Build(pbr, options, instanceCount);
        pbr.Pipeline.Find<ShadowFeature>()!.ForceRedraw = options.ShadowRedraw;
        var scene = content.Scene;
        scene.Visibility.GpuDriven = configuration.GpuDriven;
        scene.Visibility.OcclusionEnabled = configuration.Occlusion;

        var timed = !control && backend.SupportsPassTiming;
        backend.PassTimingEnabled = timed;
        pbr.CpuTimingEnabled = !control;
        var random = new Random(7);
        var settings = new ContinuousSettings(options.Warmup, options.Frames, Observe: !control, ReadTimings: timed, options.StallFactor);
        var summary = ContinuousRun.Execute(new RendererSignals(backend), settings, CpuPhases.Names.Length, (i, cpu) =>
        {
            // The scene's own motion is part of a game's frame, so it is part of the interval here.
            for (var m = 0; m < options.Moving; m++)
            {
                var instance = scene.Instances[1 + random.Next(instanceCount)];
                instance.Model *= Matrix4x4.CreateTranslation(0.01f, 0f, 0f);
            }
            content.Characters?.Pose(pbr, i / 60f);
            pbr.RenderFrame(scene);
            if (control) return;
            var timings = pbr.LastCpuTimings;
            for (var p = 0; p < cpu.Length; p++) cpu[p] = CpuPhases.Of(timings, p);
        });
        backend.PassTimingEnabled = false;
        if (!control) PathReport.Capture(options, pbr);
        if (!control && summary.CpuP50.All(ms => ms == 0))
            throw new InvalidOperationException("No CPU timings: build with -p:ParadiseProfiling=true (see README.md).");
        return summary;
    }
}
