using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Paradise.Features;
using Paradise.Rendering;
using Paradise.Rendering.Benchmarking;
using Paradise.Rendering.Pbr;
using Paradise.Rendering.Pbr.Benchmarks;
using Paradise.Rendering.Vulkan;
using Paradise.Rendering.WebGPU;

// A field of instances of many meshes, each with three levels of detail, rendered headless through
// the CPU path and the GPU-driven path (#457). Each frame starts with the GPU idle. Engine is the
// renderer's own CPU work (extraction, setup, graph compile, uploads), Submit is encoding and handing
// the frame to the driver, Frame is until the GPU is done, and Pass sum adds up the passes' GPU intervals,
// which is not the frame's GPU time (#487).
// --backend runs the same frames on Dawn and on the native Vulkan backend (#479). --with turns on the
// scene features a game ships with, --passes breaks each row down by pass and CPU phase, and --out and
// --diff check that a change leaves the image alone (#506). --scenario runs the workloads the
// optimization items of #517 act on, each with the options that measure them. --mode continuous runs the
// frames back to back instead, with frames in flight, as a game does (ContinuousMode.cs, #526).
if (args.Length == 3 && args[0] == "--diff")
{
    return ImageDiff.Run(args[1], args[2]);
}

// --light-grid prints what the light grid's froxels would hold with more lights than a frame shades (#553).
if (args.Length is 1 or 2 && args[0] == "--light-grid")
{
    return LightGrid.Run(args[1..]);
}

// --volume-grid prints what the light grid's sets hold of the scenarios' decals and fog volumes (#621).
if (args.Length == 1 && args[0] == "--volume-grid")
{
    return VolumeGrid.Run();
}

var (scenarios, others) = Scenarios.Extract(args);
try
{
    if (scenarios.Length == 0)
    {
        var options = Options.Parse(others);
        BenchmarkAdapter.AllowSoftware = options.SoftwareAdapter;
        Run(options);
        return 0;
    }
    foreach (var scenario in scenarios)
    {
        var options = Options.Parse([.. scenario.Arguments, .. others]);
        BenchmarkAdapter.AllowSoftware = options.SoftwareAdapter;
        Console.WriteLine($"## Scenario {scenario.Name}");
        Console.WriteLine();
        Console.WriteLine($"Measures (#517): {scenario.Items}.");
        Console.WriteLine($"Read: {scenario.Read}.");
        Console.WriteLine();
        if (scenario.Name == Traversal.Name) Traversal.Run(options);
        else Run(options);
        Console.WriteLine();
    }
    return 0;
}
catch (SoftwareAdapterException refused)
{
    // A run that would measure WARP or lavapipe in a GPU's place stops here, with the adapter's name (#595).
    Console.Error.WriteLine(refused.Message);
    return 2;
}

static void Run(Options options)
{
    Configuration[] configurations =
    [
        new("CPU path", GpuDriven: false, Occlusion: false, MultiDraw: false),
        new("CPU path, occlusion", GpuDriven: false, Occlusion: true, MultiDraw: false),
        new("GPU-driven", GpuDriven: true, Occlusion: false, MultiDraw: false),
        new("GPU-driven, occlusion", GpuDriven: true, Occlusion: true, MultiDraw: false),
        new("GPU-driven, multi-draw", GpuDriven: true, Occlusion: false, MultiDraw: true),
        new("GPU-driven, occlusion, multi-draw", GpuDriven: true, Occlusion: true, MultiDraw: true),
    ];

    Console.WriteLine($"{options.Meshes} meshes x {options.Levels} levels, {options.Width}x{options.Height}, {options.Frames} frames after {options.Warmup} warm-up, "
        + (options.Mode == FrameMode.Continuous ? $"continuous, {options.InFlight} in flight." : "isolated, medians."));
    Console.WriteLine(options.Moving > 0 ? $"{options.Moving} instances move every frame." : "Static scene.");
    Console.WriteLine($"Scene: {options.Describe()}.");
    Console.WriteLine();
    foreach (var backend in options.Backends)
    {
        if (DescribeBackend(backend, options) is { } description) Console.WriteLine($"{Backends.Label(backend)}: {description}");
    }
    Console.WriteLine();
    if (options.Mode == FrameMode.Continuous)
    {
        ContinuousMode.Run(options, configurations);
        return;
    }
    Console.WriteLine("| Instances | Backend | Path | Engine ms | Submit ms | Frame ms | Pass sum ms | GPU frame ms | Scene calls | Shadow calls | Start ms |");
    Console.WriteLine("|---:|---|---|---:|---:|---:|---:|---:|---:|---:|---:|");
    var runs = new List<(string Label, Result Result)>();
    var geometry = new HashSet<(long Vertices, long Indices)>();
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
                    var result = Measure(options, backend, configuration, instances, run);
                    if (result is null) continue;
                    var r = result;
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"| {instances} | {Backends.Label(backend)} | {path} | {r.Engine:0.00} | {r.Submit:0.00} | {r.Frame:0.00} | {Ms(r.PassSum)} | {Ms(r.GpuFrame)} | {r.SceneDraws} | {r.ShadowDraws} | {r.Start:0.0} |"));
                    if (r.Series is { } series)
                        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {options.Series} each frame, ms: {string.Join(' ', series.Select(v => v.ToString("0.000", CultureInfo.InvariantCulture)))}"));
                    PathReport.PrintPending();
                    runs.Add(($"{instances}, {Backends.Label(backend)}, {path}", r));
                    geometry.Add(r.GeometryBytes);
                }
            }
        }
    }
    if (geometry.Count > 0)
    {
        Console.WriteLine();
        // The same for every path and backend; it changes with the scene's content and the vertex formats.
        foreach (var (vertices, indices) in geometry)
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Geometry: {vertices / 1048576.0:0.00} MiB of vertices, {indices / 1048576.0:0.00} MiB of indices."));
    }
    if (options.Passes && runs.Count > 0) PrintBreakdown(runs);
    if (options.Passes) ShadowCacheReport.Print();
}

static string? DescribeBackend(string backend, Options options)
{
    if (backend != Backends.Vulkan) return null;
    try
    {
        using var vulkan = BenchmarkAdapter.Check(Backends.Label(backend),
            VulkanRenderer.CreateHeadless(new VulkanRendererOptions(), options.Width, options.Height));
        return string.Create(CultureInfo.InvariantCulture,
            $"{vulkan.DeviceName}; async compute {vulkan.SupportsAsyncCompute}, ray queries {vulkan.SupportsRayQuery}, multi-draw count {vulkan.SupportsMultiDrawIndirectCount}");
    }
    catch (VulkanUnavailableException error)
    {
        return $"unavailable ({error.Message})";
    }
}

static Result? Measure(Options options, string backendName, Configuration configuration, int instanceCount, int run)
{
    IReadbackRenderer backend;
    try
    {
        backend = Backends.Create(backendName, configuration.MultiDraw, options.Width, options.Height, options.PipelineCache,
            parallelPipelines: options.ParallelPipelines, skipShaderOptimizations: options.SkipShaderOptimizations, useDxc: options.UseDxc);
    }
    catch (Exception error) when (error is AdapterUnavailableException or VulkanUnavailableException or DllNotFoundException)
    {
        Console.WriteLine($"| {instanceCount} | {Backends.Label(backendName)} | {configuration.Name} | unavailable: {error.Message} | | | | | | | |");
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
        Console.WriteLine($"| {instanceCount} | {Backends.Label(backendName)} | {configuration.Name} | {missing} not offered by this adapter | | | | | | | |");
        return null;
    }
    var started = Stopwatch.StartNew();
    using var pbr = new PbrRenderer(backend, new FeatureSwitches(FeatureOverrides.Parse(options.Features)), options.Width, options.Height);
    var creation = started.Elapsed.TotalMilliseconds;
    var content = StressScene.Build(pbr, options, instanceCount);
    var shadowCache = new ShadowCacheReport(pbr, options);
    var scene = content.Scene;
    // Counting costs the cull passes a little, so only a run that prints the counts does.
    pbr.Pipeline.Find<GpuDrivenFeature>()!.CountCulled = options.Report;
    scene.Visibility.GpuDriven = configuration.GpuDriven;
    scene.Visibility.OcclusionEnabled = configuration.Occlusion;
    var fence = backend.CreateBuffer(new BufferDesc("StressFence", 4, BufferUsage.CopySrc | BufferUsage.Storage));
    void Idle() => backend.ReadbackBuffer(fence, 0, 4);

    var random = new Random(7);
    var engine = new List<double>();
    var submit = new List<double>();
    var frame = new List<double>();
    var gpu = new List<double>();
    var gpuFrame = new List<double>();
    var phases = new Dictionary<string, List<double>>();
    foreach (var phase in CpuPhases.Names) phases[phase] = [];
    // Each pass's GPU ms in every measured frame, summed over passes of the same name; a pass a frame
    // skips counts as zero there.
    var passes = new Dictionary<string, double[]>();
    var passOrder = new List<string>();
    var clock = new Stopwatch();
    var start = 0.0;
    for (var i = 0; i < options.Warmup + options.Frames; i++)
    {
        for (var m = 0; m < options.Moving; m++)
        {
            var instance = scene.Instances[1 + random.Next(instanceCount)];
            instance.Model *= Matrix4x4.CreateTranslation(0.01f, 0f, 0f);
        }
        content.Characters?.Pose(pbr, i / 60f);
        var timed = i >= options.Warmup && backend.SupportsPassTiming;
        backend.PassTimingEnabled = timed;
        Idle();
        clock.Restart();
        pbr.RenderFrame(scene);
        Idle();
        var finished = clock.Elapsed.TotalMilliseconds;
        if (i == 0) start = creation + finished;
        if (i < options.Warmup) continue;
        shadowCache.Record();
        var t = pbr.LastCpuTimings;
        engine.Add(t.Partition + t.TraceBuild + t.Setup + t.Compile + t.Upload);
        submit.Add(t.Submit);
        frame.Add(finished);
        for (var p = 0; p < CpuPhases.Names.Length; p++) phases[CpuPhases.Names[p]].Add(CpuPhases.Of(t, p));
        if (!timed) continue;
        var timings = backend.ReadPassTimings();
        gpu.Add(timings.Sum());
        // Only a backend whose timestamps bound the whole frame on one clock gives its GPU time (#526).
        if (backend.TryReadPassTimings(backend.SubmittedFrames, out var read) == FrameTimingStatus.Read && read.Frame is { } span)
            gpuFrame.Add(span);
        var names = pbr.LastPassNames;
        for (var p = 0; p < names.Count && p < timings.Length; p++)
        {
            if (!passes.TryGetValue(names[p], out var series))
            {
                passes[names[p]] = series = new double[options.Frames];
                passOrder.Add(names[p]);
            }
            series[i - options.Warmup] += timings[p];
        }
    }
    backend.PassTimingEnabled = false;
    shadowCache.Finish($"{instanceCount}, {Backends.Label(backendName)}, {configuration.Name}{(options.Repeat > 1 ? $" (run {run})" : "")}");
    PathReport.Capture(options, pbr);
    if (options.OutDirectory is { } directory)
        ImageDiff.Save(directory, FrameName(instanceCount, backendName, configuration, options.Repeat > 1 ? run : 0), backend);
    backend.DestroyBuffer(fence);
    if (submit.All(ms => ms == 0))
        throw new InvalidOperationException("No CPU timings: build with -p:ParadiseProfiling=true (see README.md).");

    double[]? seriesValues = null;
    if (options.Series is { } wanted)
    {
        if (wanted.StartsWith("cpu.", StringComparison.OrdinalIgnoreCase))
        {
            // Options has checked the phase's name.
            var phase = Array.FindIndex(CpuPhases.Names, n => n.Equals(wanted[4..], StringComparison.OrdinalIgnoreCase));
            seriesValues = [.. phases[CpuPhases.Names[phase]]];
        }
        else if (passes.TryGetValue(wanted, out var values))
        {
            seriesValues = values;
        }
        else
        {
            // A misspelt pass would otherwise print an empty series, the same as a pass that never ran.
            Console.WriteLine(passOrder.Count == 0
                ? $"  --series: no pass timings were read, so there is no '{wanted}' to print."
                : $"  --series: no pass named '{wanted}' ran; the passes were {string.Join(", ", passOrder)}.");
            seriesValues = [];
        }
    }
    return new Result(Median(engine), Median(submit), Median(frame), gpu.Count > 0 ? Median(gpu) : null,
        gpuFrame.Count > 0 ? Median(gpuFrame) : null,
        pbr.Pipeline.Find<InstancingFeature>()!.DrawCalls, pbr.Pipeline.Find<ShadowFeature>()!.DrawCalls,
        [.. passOrder.Select(name => (name, Median([.. passes[name]])))],
        [.. CpuPhases.Names.Select(name => (name, Median(phases[name])))],
        seriesValues, start, content.GeometryBytes);
}

// One column a measured row: each pass's median GPU ms, then each CPU phase's median. On Dawn's Metal
// backend compare passes one by one; their sum there is not the frame's (#487).
static void PrintBreakdown(List<(string Label, Result Result)> runs)
{
    Console.WriteLine();
    for (var r = 0; r < runs.Count; r++) Console.WriteLine($"#{r + 1}: {runs[r].Label}");
    Console.WriteLine();
    var header = "| Pass, GPU ms |" + string.Concat(Enumerable.Range(1, runs.Count).Select(r => $" #{r} |"));
    var rule = "|---|" + string.Concat(Enumerable.Repeat("---:|", runs.Count));
    Console.WriteLine(header);
    Console.WriteLine(rule);
    var names = new List<string>();
    foreach (var (_, result) in runs)
        foreach (var (name, _) in result.Passes)
            if (!names.Contains(name)) names.Add(name);
    foreach (var name in names) Console.WriteLine(Row(name, runs.Select(run => Find(run.Result.Passes, name))));
    Console.WriteLine();
    Console.WriteLine(header.Replace("Pass, GPU ms", "CPU phase, ms", StringComparison.Ordinal));
    Console.WriteLine(rule);
    foreach (var name in CpuPhases.Names) Console.WriteLine(Row(name, runs.Select(run => Find(run.Result.CpuPhases, name))));

    static double? Find((string Name, double Ms)[] values, string name)
    {
        foreach (var (n, ms) in values)
            if (n == name) return ms;
        return null;
    }

    static string Row(string name, IEnumerable<double?> values) =>
        $"| {name} |" + string.Concat(values.Select(v => v is { } ms ? string.Create(CultureInfo.InvariantCulture, $" {ms:0.000} |") : " — |"));
}

static string FrameName(int instances, string backend, Configuration configuration, int run)
{
    var name = $"{instances}-{backend}-{configuration.Name.Replace(", ", "-", StringComparison.Ordinal).Replace(' ', '-')}";
    return run > 0 ? $"{name}-run{run}" : name;
}

static string Ms(double? ms) => ms is { } value ? value.ToString("0.00", CultureInfo.InvariantCulture) : "n/a";

static double Median(List<double> values)
{
    values.Sort();
    return values[values.Count / 2];
}

internal readonly record struct Configuration(string Name, bool GpuDriven, bool Occlusion, bool MultiDraw);

/// <summary>The phases of <see cref="PbrCpuTimings"/>, by name.</summary>
internal static class CpuPhases
{
    public static readonly string[] Names = ["Partition", "TraceBuild", "Setup", "Compile", "Upload", "Submit"];

    public static double Of(in PbrCpuTimings timings, int phase) => phase switch
    {
        0 => timings.Partition,
        1 => timings.TraceBuild,
        2 => timings.Setup,
        3 => timings.Compile,
        4 => timings.Upload,
        _ => timings.Submit,
    };
}

/// <summary>The backends <c>--backend</c> names: Dawn on its default or a chosen graphics API, and the native Vulkan backend.</summary>
internal static class Backends
{
    public const string Dawn = "dawn";
    public const string Vulkan = "vulkan";
    public static readonly string[] All = [Dawn, "dawn-vulkan", "dawn-d3d12", "dawn-metal", Vulkan];

    public static string Label(string backend) => backend switch
    {
        Dawn => "Dawn",
        "dawn-vulkan" => "Dawn (Vulkan)",
        "dawn-d3d12" => "Dawn (D3D12)",
        "dawn-metal" => "Dawn (Metal)",
        _ => "Vulkan",
    };

    /// <summary>A headless renderer; multi-draw is on only for the configurations that measure it, as Dawn offers it
    /// only behind its unsafe APIs. The first of a backend prints the adapter it runs on, and a software adapter is
    /// refused unless <c>--software-adapter true</c> (<see cref="BenchmarkAdapter"/>).</summary>
    /// <param name="pipelineCache">The renderers' own cache for null, none for <c>off</c>, or a directory.</param>
    /// <param name="framesInFlight">Frames the headless target may have submitted and unfinished: one for isolated frames,
    /// <c>--in-flight</c> for continuous ones.</param>
    /// <param name="parallelPipelines">Dawn's <see cref="WebGpuRendererOptions.ParallelPipelineCreation"/>.</param>
    /// <param name="skipShaderOptimizations">Dawn's <see cref="WebGpuRendererOptions.SkipShaderOptimizations"/>.</param>
    /// <param name="useDxc">Dawn's <see cref="WebGpuRendererOptions.UseDxc"/>.</param>
    public static IReadbackRenderer Create(string backend, bool multiDraw, uint width, uint height, string? pipelineCache, int framesInFlight = 1,
        bool parallelPipelines = true, bool skipShaderOptimizations = false, bool? useDxc = null)
    {
        var off = pipelineCache is not null && pipelineCache.Equals("off", StringComparison.OrdinalIgnoreCase);
        if (backend == Vulkan)
        {
            var vulkan = new VulkanRendererOptions
            {
                DisabledFeatures = multiDraw ? VulkanFeatures.None : VulkanFeatures.MultiDrawIndirect | VulkanFeatures.MultiDrawIndirectCount,
                HeadlessFramesInFlight = framesInFlight,
            };
            if (pipelineCache is not null) vulkan = vulkan with { PipelineCacheDirectory = off ? null : Path.Combine(pipelineCache, "vulkan") };
            return BenchmarkAdapter.Check(Label(backend), VulkanRenderer.CreateHeadless(vulkan, width, height, ErrorLog.Instance));
        }
        var api = backend switch
        {
            "dawn-vulkan" => WebGpuBackend.Vulkan,
            "dawn-d3d12" => WebGpuBackend.Direct3D12,
            "dawn-metal" => WebGpuBackend.Metal,
            _ => WebGpuBackend.Default,
        };
        var webGpu = new WebGpuRendererOptions
        {
            Backend = api,
            AllowUnsafeApis = multiDraw,
            HeadlessFramesInFlight = framesInFlight,
            ParallelPipelineCreation = parallelPipelines,
            SkipShaderOptimizations = skipShaderOptimizations,
            UseDxc = useDxc,
        };
        if (pipelineCache is not null) webGpu = webGpu with { PipelineCache = off ? null : WebGpuDiskPipelineCache.For(Path.Combine(pipelineCache, "dawn")) };
        return BenchmarkAdapter.Check(Label(backend), WebGpuRenderer.CreateHeadless(webGpu, width, height, ErrorLog.Instance));
    }
}

/// <param name="Start">Creating the renderer and its first frame until the GPU is done, scene upload excluded: what pipeline
/// caches and warm-up shorten.</param>
/// <param name="PassSum">The median of the passes' GPU intervals added up: not the frame's GPU time (#487).</param>
/// <param name="GpuFrame">The median GPU frame time, where the backend gives one.</param>
internal sealed record Result(double Engine, double Submit, double Frame, double? PassSum, double? GpuFrame, int SceneDraws, int ShadowDraws,
    (string Name, double Ms)[] Passes, (string Name, double Ms)[] CpuPhases, double[]? Series, double Start,
    (long Vertices, long Indices) GeometryBytes);
