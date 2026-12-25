using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Paradise.Features;
using Paradise.Rendering;
using Paradise.Rendering.Benchmarking;
using Paradise.Rendering.Sdf;
using Paradise.Rendering.Sdf.Benchmarks;
using Paradise.Rendering.Vulkan;
using Paradise.Rendering.WebGPU;

// Fixed SDF scenes rendered headless through one of the engine's backends (--backend webgpu, the
// default, or vulkan). Each frame starts with the
// GPU idle; Pass sum ms adds up the passes' GPU intervals, which is not the frame's GPU time (#487),
// Scene ms is the Sdf.Scene pass alone, Probes ms the
// passes that trace and blend the probes, Ambient ms the pass that adds their light, and Frame ms
// is wall time until the GPU is done. With --out every scene's last frame is saved, and --diff
// compares two such directories pixel by pixel. With --cpu true no renderer runs: Set ms times
// SdfField.Set alone.
//
// Much of the CPU's work for a moving scene runs once a frame, so the JIT can keep its first, slower
// code for dozens of frames: read CPU times after --warmup 100 or more.
//
// --mode continuous renders each scene's frames back to back instead, --in-flight of them at a time,
// and reports throughput and the frame interval (ContinuousMode.cs, README.md).
if (args.Length == 3 && args[0] == "--diff")
{
    return ImageDiff.Run(args[1], args[2]);
}

var options = Options.Parse(args);
if (options.Cpu)
{
    return MeasureField(options);
}
BenchmarkAdapter.AllowSoftware = options.SoftwareAdapter;
try
{
    return Render(options);
}
catch (SoftwareAdapterException refused)
{
    // A run that would measure WARP or lavapipe in a GPU's place stops here, with the adapter's name (#595).
    Console.Error.WriteLine(refused.Message);
    return 2;
}

static int Render(Options options)
{
    if (options.Timestamps)
    {
        using var probe = CreateBackend(options, 16, 16);
        if (!probe.SupportsPassTiming)
            throw new InvalidOperationException("No pass timestamps: build with -p:ParadiseProfiling=true on an adapter with timestamp queries, or pass --timestamps false.");
    }
    if (options.Continuous)
    {
        return ContinuousMode.Run(options, (width, height, inFlight) => CreateBackend(options, width, height, inFlight),
            scene => Configure(options, scene), scene => Mover(options, scene));
    }

    Console.WriteLine($"{options.Backend}, {options.Width}x{options.Height}, {options.Frames} frames after {options.Warmup} warm-up, medians.");
    Console.WriteLine();
    Console.WriteLine("| Scene | Shapes | Instances | Stand-ins | Pass sum ms | Scene ms | Probes ms | Ambient ms | Frame ms |");
    Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|");
    foreach (var bench in BenchScenes.All)
    {
        if (options.Only is { } only && !only.Any(o => bench.Name.Equals(o, StringComparison.OrdinalIgnoreCase)
            || (o.EndsWith('*') && bench.Name.StartsWith(o[..^1], StringComparison.OrdinalIgnoreCase)))) continue;
        var result = Measure(options, bench);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"| {bench.Name} | {result.Shapes} | {result.Instances} | {result.StandIns} | {result.Gpu:0.00} | {result.Scene:0.00} | {result.Probes:0.00} | {result.Ambient:0.00} | {result.Frame:0.00} |"));
    }
    return 0;
}

static Result Measure(Options options, BenchScene bench)
{
    using var backend = CreateBackend(options, options.Width, options.Height);
    using var sdf = new SdfRenderer(backend, new FeatureSwitches(FeatureOverrides.Parse(options.Features)), options.Width, options.Height);
    var scene = bench.Build(sdf.AspectRatio);
    Configure(options, scene);
    var camera = scene.Camera;
    var placed = scene.Shapes.ToArray();
    var stood = scene.Instances.ToArray();
    var crowd = options.Walk is not null ? BenchScenes.CrowdOf(scene) : null;
    var grid = sdf.SceneData.GpuBuild;
    long[]? updatesAtStart = null;
    var fence = backend.CreateBuffer(new BufferDesc("SdfBenchFence", 4, BufferUsage.CopySrc | BufferUsage.Storage));
    void Idle() => backend.ReadbackBuffer(fence, 0, 4);

    var warmup = Math.Max(options.Warmup, bench.MinimumWarmup);
    var gpu = new List<double>();
    var scenePass = new List<double>();
    var probePasses = new List<double>();
    var ambientPass = new List<double>();
    var frame = new List<double>();
    var standIns = new List<double>();
    // With --passes: each pass's GPU ms, and the CPU's time in RenderFrame.
    var perPass = new Dictionary<string, List<double>>();
    var rendering = new List<double>();
    var clock = new Stopwatch();
    for (var i = 0; i < warmup + options.Frames; i++)
    {
        var timed = i >= warmup;
        if (i == warmup) updatesAtStart = GridUpdates(grid);
        backend.PassTimingEnabled = timed && options.Timestamps;
        Orbit(scene, camera, options.Orbit, i);
        if (crowd is not null) Walk(scene, placed, stood, crowd, i, options.MovingStride, options.Walk!.Value, options.WalkBounded);
        else if (options.Moving) Nudge(scene, placed, stood, i, options.MovingStride);
        Idle();
        clock.Restart();
        sdf.RenderFrame(scene);
        var recorded = clock.Elapsed.TotalMilliseconds;
        Idle();
        var finished = clock.Elapsed.TotalMilliseconds;
        if (!timed) continue;
        if (options.Passes) rendering.Add(recorded);
        var timings = options.Timestamps ? backend.ReadPassTimings() : [];
        gpu.Add(timings.Sum());
        var names = sdf.LastPassNames;
        var sceneMs = 0.0;
        var probesMs = 0.0;
        var ambientMs = 0.0;
        for (var p = 0; p < names.Count && p < timings.Length; p++)
        {
            if (names[p] == "Sdf.Scene") sceneMs += timings[p];
            else if (names[p].StartsWith("Sdf.Probe", StringComparison.Ordinal)) probesMs += timings[p];
            else if (names[p] == "Sdf.Ambient") ambientMs += timings[p];
            if (!options.Passes) continue;
            if (!perPass.TryGetValue(names[p], out var list)) perPass[names[p]] = list = [];
            list.Add(timings[p]);
        }
        standIns.Add(sdf.Pipeline.Find<SdfSceneFeature>()!.StandInCount);
        scenePass.Add(sceneMs);
        probePasses.Add(probesMs);
        ambientPass.Add(ambientMs);
        frame.Add(finished);
    }
    backend.PassTimingEnabled = false;
    if (updatesAtStart is not null && (options.Moving || crowd is not null || options.Orbit != 0f))
        Console.WriteLine($"|   grid | {GridSummary(grid, updatesAtStart)} |");
    if (rendering.Count > 0) perPass["RenderFrame (CPU)"] = rendering;
    foreach (var (name, list) in perPass)
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"|   {name} | {Median(list):0.000} | {list.Count} |"));

    if (options.OutDirectory is { } directory)
    {
        Orbit(scene, camera, options.Orbit, warmup + options.Frames);
        sdf.RenderFrame(scene);
        var pixels = backend.ReadbackColor(out var width, out var height);
        Directory.CreateDirectory(directory);
        ImageDiff.WriteRaw(Path.Combine(directory, bench.Name + ".raw"), pixels, width, height);
        using var png = File.Create(Path.Combine(directory, bench.Name + ".png"));
        PngWriter.Write(png, new Paradise.Rendering.WebGPU.ColorReadback(pixels, width, height), backend.ColorFormat);
    }
    backend.DestroyBuffer(fence);
    return new Result(scene.Shapes.Count, scene.Instances.Count, (int)Median(standIns), Median(gpu), Median(scenePass), Median(probePasses), Median(ambientPass), Median(frame));
}

// The scene options: --shadows, --ao, --shadow-resolution and --stand-in-pixels.
static void Configure(Options options, SdfScene scene)
{
    if (options.Shadows is { } shadows) scene.Tracing = scene.Tracing with { Shadows = shadows };
    if (options.AmbientOcclusion is { } occlusion) scene.Tracing = scene.Tracing with { AmbientOcclusion = occlusion };
    if (options.ShadowResolution is { } resolution) scene.Tracing = scene.Tracing with { ShadowResolution = resolution };
    if (options.StandInPixels is { } standInPixels)
    {
        foreach (var group in scene.Groups)
            if (group.StandIn is { } standIn) group.StandIn = standIn with { Pixels = standInPixels };
    }
}

// A scene's motion by frame, as Measure moves it: --orbit, then --walk or --moving.
static Action<int> Mover(Options options, SdfScene scene)
{
    var camera = scene.Camera;
    var placed = scene.Shapes.ToArray();
    var stood = scene.Instances.ToArray();
    var crowd = options.Walk is not null ? BenchScenes.CrowdOf(scene) : null;
    return i =>
    {
        Orbit(scene, camera, options.Orbit, i);
        if (crowd is not null) Walk(scene, placed, stood, crowd, i, options.MovingStride, options.Walk!.Value, options.WalkBounded);
        else if (options.Moving) Nudge(scene, placed, stood, i, options.MovingStride);
    };
}

// --cpu true times SdfField.Set alone, with no renderer: what packing a scene, finding its blend
// margins and, with --moving or --walk, finding what moved costs the CPU each frame, without a GPU's noise.
static int MeasureField(Options options)
{
    // --features +rendering.sdfParallelMargins finds the margins on several threads, as it does for the renderer.
    var switches = new FeatureSwitches(FeatureOverrides.Parse(options.Features));
    switches.Declare(SdfFeatures.ParallelMargins);
    var parallel = switches.IsEnabled(SdfFeatures.ParallelMargins.Id);
    Console.WriteLine($"SdfField.Set{(parallel ? ", margins on threads" : "")}, {options.Frames} frames after {options.Warmup} warm-up, medians.");
    Console.WriteLine();
    Console.WriteLine("| Scene | Shapes | Instances | Set ms |");
    Console.WriteLine("|---|---:|---:|---:|");
    foreach (var bench in BenchScenes.All)
    {
        if (options.Only is { } only && !only.Any(o => bench.Name.Equals(o, StringComparison.OrdinalIgnoreCase)
            || (o.EndsWith('*') && bench.Name.StartsWith(o[..^1], StringComparison.OrdinalIgnoreCase)))) continue;
        var scene = bench.Build(16f / 9f);
        var placed = scene.Shapes.ToArray();
        var stood = scene.Instances.ToArray();
        var crowd = options.Walk is not null ? BenchScenes.CrowdOf(scene) : null;
        var field = new SdfField { ParallelMargins = parallel };
        var clock = new Stopwatch();
        var times = new List<double>();
        // Frames this short pass the warm-up before the JIT has compiled its optimized code, which it
        // does on a thread of its own: warm up for a few seconds as well.
        const double FieldWarmupSeconds = 3.0;
        var warming = Stopwatch.StartNew();
        for (var i = 0; times.Count < options.Frames; i++)
        {
            if (crowd is not null) Walk(scene, placed, stood, crowd, i, options.MovingStride, options.Walk!.Value, options.WalkBounded);
            else if (options.Moving) Nudge(scene, placed, stood, i, options.MovingStride);
            clock.Restart();
            field.Set(scene);
            if (i >= options.Warmup && warming.Elapsed.TotalSeconds >= FieldWarmupSeconds) times.Add(clock.Elapsed.TotalMilliseconds);
        }
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"| {bench.Name} | {scene.Shapes.Count} | {scene.Instances.Count} | {Median(times):0.000} |"));
    }
    return 0;
}

// webgpu-* pins Dawn to one native API, so Dawn over Vulkan and the native Vulkan backend can be told apart
// on one driver. Dawn keeps what it compiles in --pipeline-cache, so only a run's first scene of a kind
// waits for its compiler. framesInFlight is the headless frames in flight, one but in continuous mode.
// The first renderer prints the adapter it runs on, and a software adapter is refused unless
// --software-adapter true (BenchmarkAdapter).
static IReadbackRenderer CreateBackend(Options options, uint width, uint height, int framesInFlight = 1)
{
    if (options.Backend == "vulkan")
        return BenchmarkAdapter.Check(options.Backend,
            VulkanRenderer.CreateHeadless(new VulkanRendererOptions { HeadlessFramesInFlight = framesInFlight }, width, height));
    var webGpu = new WebGpuRendererOptions
    {
        Backend = options.Backend switch
        {
            "webgpu" => WebGpuBackend.Default,
            "webgpu-d3d12" => WebGpuBackend.Direct3D12,
            "webgpu-vulkan" => WebGpuBackend.Vulkan,
            "webgpu-metal" => WebGpuBackend.Metal,
            _ => throw new ArgumentException($"Unknown backend '{options.Backend}'."),
        },
        PipelineCache = PipelineCache(options.PipelineCacheDirectory),
        HeadlessFramesInFlight = framesInFlight,
    };
    return BenchmarkAdapter.Check(options.Backend, WebGpuRenderer.CreateHeadless(webGpu, width, height));
}

static IWebGpuPipelineCache? PipelineCache(string? directory) => directory switch
{
    null => WebGpuDiskPipelineCache.Default,
    _ when directory.Equals("none", StringComparison.OrdinalIgnoreCase) => null,
    _ => WebGpuDiskPipelineCache.For(directory),
};

// --orbit turns the world about its vertical axis by that many degrees a frame, so the camera
// circles it: a moving view for temporal anti-aliasing, with the same scene.
static void Orbit(SdfScene scene, SdfCamera camera, float degreesPerFrame, int frame)
{
    if (degreesPerFrame == 0f) return;
    scene.Camera = camera with { View = Matrix4x4.CreateRotationY(degreesPerFrame * frame * MathF.PI / 180f) * camera.View };
}

static double Median(List<double> values)
{
    values.Sort();
    return values[values.Count / 2];
}

// Moves every shape and instance a tenth of a millimetre up or back, outside the timed frame, so
// that the renderer packs the whole scene again as it would for one whose shapes all move; an
// instanced scene moves its instances, and its groups stand as they are.
// With --moving-share, only every stride-th shape and instance moves.
static void Nudge(SdfScene scene, SdfShape[] placed, SdfInstance[] stood, int frame, int stride)
{
    var lift = Matrix4x4.CreateTranslation(0f, frame % 2 == 0 ? 1e-4f : 0f, 0f);
    for (var i = stride / 2; i < placed.Length; i += stride) scene.Shapes[i] = placed[i] with { Transform = placed[i].Transform * lift };
    for (var i = stride / 2; i < stood.Length; i += stride) scene.Instances[i] = stood[i] with { Transform = stood[i].Transform * lift };
}

// With --walk, the crowd's figures walk that many metres a second, a frame being a 60th of one: every
// stride-th figure, each its own way. With --walk-bounded true they turn back at the crowd's edges, so
// that its bounds stay about as they were.
static void Walk(SdfScene scene, SdfShape[] placed, SdfInstance[] stood, CrowdLayout crowd, int frame, int stride, float speed, bool bounded)
{
    var count = crowd.Standing.Length;
    var offsets = new Vector3[count];
    var walking = new bool[count];
    for (var i = stride / 2; i < count; i += stride)
    {
        if (!crowd.Walks[i]) continue;
        walking[i] = true;
        var angle = unchecked((uint)i * 2654435761u) / (float)uint.MaxValue * MathF.Tau;
        var at = crowd.Standing[i] + new Vector3(MathF.Cos(angle), 0f, MathF.Sin(angle)) * (speed * frame / 60f);
        if (bounded) at = new Vector3(TurnBack(at.X, crowd.Half), 0f, TurnBack(at.Z, crowd.Half));
        offsets[i] = at - crowd.Standing[i];
    }
    if (crowd.Owners.Length == 0)
    {
        for (var i = 0; i < count; i++)
            if (walking[i]) scene.Instances[i] = stood[i] with { Transform = stood[i].Transform * Matrix4x4.CreateTranslation(offsets[i]) };
        return;
    }
    for (var s = 0; s < crowd.Owners.Length; s++)
    {
        var owner = crowd.Owners[s];
        if (owner >= 0 && walking[owner]) scene.Shapes[s] = placed[s] with { Transform = placed[s].Transform * Matrix4x4.CreateTranslation(offsets[owner]) };
    }

    // Folds a walk along one axis back into [-half, half], as a figure turning at the edge.
    static float TurnBack(float x, float half)
    {
        var period = 4f * half;
        var y = ((x + half) % period + period) % period;
        return y <= 2f * half ? y - half : 3f * half - y;
    }
}

static long[] GridUpdates(SdfGridGpu grid) => [.. Enum.GetValues<SdfGridUpdate>().Select(grid.Updates)];

// What the GPU grid did over the timed frames: patched, left, or built and why.
static string GridSummary(SdfGridGpu grid, long[] atStart)
{
    var now = GridUpdates(grid);
    var parts = Enum.GetValues<SdfGridUpdate>().Where(u => now[(int)u] > atStart[(int)u])
        .Select(u => $"{u.ToString().ToLowerInvariant()} {now[(int)u] - atStart[(int)u]}");
    return string.Join(", ", parts.DefaultIfEmpty("not planned"));
}

internal readonly record struct Result(int Shapes, int Instances, int StandIns, double Gpu, double Scene, double Probes, double Ambient, double Frame);

internal sealed record Options(uint Width, uint Height, int Frames, int Warmup, string[]? Only, string? OutDirectory, bool Timestamps = true,
    string Backend = "webgpu", float Orbit = 0f, bool Moving = false, string? Features = null, int MovingStride = 1,
    bool? Shadows = null, float? AmbientOcclusion = null, float? StandInPixels = null, bool Passes = false, float? Walk = null, bool WalkBounded = false,
    SdfShadowResolution? ShadowResolution = null, bool Cpu = false, string? PipelineCacheDirectory = null)
{
    // --mode continuous (ContinuousMode.cs): --in-flight frames at a time, 1 to 4; --control false skips the run
    // that times only the loop; --stall-factor is how many median intervals make a stall.
    public bool Continuous { get; init; }
    public int InFlight { get; init; } = 2;
    public bool Control { get; init; } = true;
    public double StallFactor { get; init; } = 2.0;

    // --software-adapter true measures a software adapter (WARP, lavapipe) instead of stopping with its name (#595).
    public bool SoftwareAdapter { get; init; }

    public static Options Parse(string[] args)
    {
        if (args.Length % 2 != 0)
            throw new ArgumentException($"Option '{args[^1]}' has no value.");
        var options = new Options(1920, 1080, 60, 20, null, null);
        for (var i = 0; i < args.Length; i += 2)
        {
            var value = args[i + 1];
            options = args[i] switch
            {
                "--mode" => options with
                {
                    Continuous = value.ToLowerInvariant() switch
                    {
                        "isolated" => false,
                        "continuous" => true,
                        _ => throw new ArgumentException($"Unknown mode '{value}': isolated or continuous."),
                    },
                },
                "--in-flight" => options with { InFlight = Math.Clamp(int.Parse(value, CultureInfo.InvariantCulture), 1, 4) },
                "--control" => options with { Control = bool.Parse(value) },
                "--stall-factor" => options with
                {
                    StallFactor = double.Parse(value, CultureInfo.InvariantCulture) is > 1.0 and var factor
                        ? factor
                        : throw new ArgumentException("--stall-factor must be more than 1."),
                },
                "--frames" => options with { Frames = int.Parse(value, CultureInfo.InvariantCulture) },
                "--warmup" => options with { Warmup = int.Parse(value, CultureInfo.InvariantCulture) },
                "--only" => options with { Only = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) },
                "--out" => options with { OutDirectory = value },
                "--timestamps" => options with { Timestamps = bool.Parse(value) },
                "--orbit" => options with { Orbit = float.Parse(value, CultureInfo.InvariantCulture) },
                "--moving" => options with { Moving = bool.Parse(value) },
                "--features" => options with { Features = value },
                "--moving-share" => options with { MovingStride = Math.Max(1, (int)MathF.Round(1f / float.Parse(value, CultureInfo.InvariantCulture))) },
                "--shadows" => options with { Shadows = bool.Parse(value) },
                "--passes" => options with { Passes = bool.Parse(value) },
                "--cpu" => options with { Cpu = bool.Parse(value) },
                "--walk" => options with { Walk = float.Parse(value, CultureInfo.InvariantCulture) },
                "--walk-bounded" => options with { WalkBounded = bool.Parse(value) },
                "--ao" => options with { AmbientOcclusion = float.Parse(value, CultureInfo.InvariantCulture) },
                "--shadow-resolution" => options with { ShadowResolution = Enum.Parse<SdfShadowResolution>(value, ignoreCase: true) },
                "--stand-in-pixels" => options with { StandInPixels = float.Parse(value, CultureInfo.InvariantCulture) },
                "--pipeline-cache" => options with { PipelineCacheDirectory = value },
                BenchmarkAdapter.Option => options with { SoftwareAdapter = bool.Parse(value) },
                "--backend" => options with
                {
                    Backend = value.ToLowerInvariant() is "webgpu" or "webgpu-d3d12" or "webgpu-vulkan" or "webgpu-metal" or "vulkan"
                        ? value.ToLowerInvariant()
                        : throw new ArgumentException($"Unknown backend '{value}': webgpu, webgpu-d3d12, webgpu-vulkan, webgpu-metal or vulkan."),
                },
                "--size" => options with
                {
                    Width = uint.Parse(value.Split('x')[0], CultureInfo.InvariantCulture),
                    Height = uint.Parse(value.Split('x')[1], CultureInfo.InvariantCulture),
                },
                _ => throw new ArgumentException($"Unknown option '{args[i]}'."),
            };
        }
        // Tail percentiles need more frames than a median, and the first frames' JIT would read as stalls.
        if (options.Continuous)
        {
            var (frames, warmup) = Paradise.Rendering.Benchmarking.ContinuousDefaults.Apply(args, options.Frames, options.Warmup);
            options = options with { Frames = frames, Warmup = warmup };
        }
        return options;
    }
}
