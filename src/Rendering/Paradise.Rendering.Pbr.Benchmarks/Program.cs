using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Paradise.Features;
using Paradise.Rendering;
using Paradise.Rendering.Pbr;
using Paradise.Rendering.Vulkan;
using Paradise.Rendering.WebGPU;

// A field of instances of many meshes, each with three levels of detail, rendered headless through
// the CPU path and the GPU-driven path (#457). Each frame starts with the GPU idle. Engine is the
// renderer's own CPU work (extraction, setup, graph compile, uploads), Submit is encoding and handing
// the frame to the driver, Frame is until the GPU is done, and GPU passes sums the passes' timestamps.
// --backend runs the same frames on Dawn and on the native Vulkan backend (#479).
var options = Options.Parse(args);
var configurations = new[]
{
    new Configuration("CPU path", GpuDriven: false, Occlusion: false, MultiDraw: false),
    new Configuration("CPU path, occlusion", GpuDriven: false, Occlusion: true, MultiDraw: false),
    new Configuration("GPU-driven", GpuDriven: true, Occlusion: false, MultiDraw: false),
    new Configuration("GPU-driven, occlusion", GpuDriven: true, Occlusion: true, MultiDraw: false),
    new Configuration("GPU-driven, multi-draw", GpuDriven: true, Occlusion: false, MultiDraw: true),
    new Configuration("GPU-driven, occlusion, multi-draw", GpuDriven: true, Occlusion: true, MultiDraw: true),
};

Console.WriteLine($"{options.Meshes} meshes x 3 levels, {options.Width}x{options.Height}, {options.Frames} frames after {options.Warmup} warm-up, medians.");
Console.WriteLine(options.Moving > 0 ? $"{options.Moving} instances move every frame." : "Static scene.");
Console.WriteLine();
foreach (var backend in options.Backends)
{
    if (DescribeBackend(backend, options) is { } description) Console.WriteLine($"{Backends.Label(backend)}: {description}");
}
Console.WriteLine();
Console.WriteLine("| Instances | Backend | Path | Engine ms | Submit ms | Frame ms | GPU passes ms | Scene calls | Shadow calls |");
Console.WriteLine("|---:|---|---|---:|---:|---:|---:|---:|---:|");
foreach (var instances in options.InstanceCounts)
{
    foreach (var configuration in configurations)
    {
        if (options.Only is { } only && !configuration.Name.Contains(only, StringComparison.OrdinalIgnoreCase)) continue;
        foreach (var backend in options.Backends)
        {
            var result = Measure(options, backend, configuration, instances);
            if (result is null) continue;
            var r = result.Value;
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"| {instances} | {Backends.Label(backend)} | {configuration.Name} | {r.Engine:0.00} | {r.Submit:0.00} | {r.Frame:0.00} | {(r.GpuPasses is { } gpu ? gpu.ToString("0.00", CultureInfo.InvariantCulture) : "n/a")} | {r.SceneDraws} | {r.ShadowDraws} |"));
        }
    }
}

static string? DescribeBackend(string backend, Options options)
{
    if (backend != Backends.Vulkan) return null;
    try
    {
        using var vulkan = VulkanRenderer.CreateHeadless(new VulkanRendererOptions(), options.Width, options.Height);
        return string.Create(CultureInfo.InvariantCulture,
            $"{vulkan.DeviceName}; async compute {vulkan.SupportsAsyncCompute}, ray queries {vulkan.SupportsRayQuery}, multi-draw count {vulkan.SupportsMultiDrawIndirectCount}");
    }
    catch (VulkanUnavailableException error)
    {
        return $"unavailable ({error.Message})";
    }
}

static Result? Measure(Options options, string backendName, Configuration configuration, int instanceCount)
{
    IReadbackRenderer backend;
    try
    {
        backend = Backends.Create(backendName, configuration.MultiDraw, options.Width, options.Height);
    }
    catch (Exception error) when (error is AdapterUnavailableException or VulkanUnavailableException or DllNotFoundException)
    {
        Console.WriteLine($"| {instanceCount} | {Backends.Label(backendName)} | {configuration.Name} | unavailable: {error.Message} | | | | | |");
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
        Console.WriteLine($"| {instanceCount} | {Backends.Label(backendName)} | {configuration.Name} | {missing} not offered by this adapter | | | | | |");
        return null;
    }
    using var pbr = new PbrRenderer(backend, new FeatureSwitches(), options.Width, options.Height);
    var scene = StressScene.Build(pbr, options, instanceCount);
    scene.Visibility.GpuDriven = configuration.GpuDriven;
    scene.Visibility.OcclusionEnabled = configuration.Occlusion;
    var fence = backend.CreateBuffer(new BufferDesc("StressFence", 4, BufferUsage.CopySrc | BufferUsage.Storage));
    void Idle() => backend.ReadbackBuffer(fence, 0, 4);

    var random = new Random(7);
    var engine = new List<double>();
    var submit = new List<double>();
    var frame = new List<double>();
    var gpu = new List<double>();
    var clock = new Stopwatch();
    for (var i = 0; i < options.Warmup + options.Frames; i++)
    {
        for (var m = 0; m < options.Moving; m++)
        {
            var instance = scene.Instances[1 + random.Next(scene.Instances.Count - 1)];
            instance.Model *= Matrix4x4.CreateTranslation(0.01f, 0f, 0f);
        }
        var timed = i >= options.Warmup && backend.SupportsPassTiming;
        backend.PassTimingEnabled = timed;
        Idle();
        clock.Restart();
        pbr.RenderFrame(scene);
        Idle();
        var finished = clock.Elapsed.TotalMilliseconds;
        if (i < options.Warmup) continue;
        var t = pbr.LastCpuTimings;
        engine.Add(t.Partition + t.TraceBuild + t.Setup + t.Compile + t.Upload);
        submit.Add(t.Submit);
        frame.Add(finished);
        if (timed) gpu.Add(backend.ReadPassTimings().Sum());
    }
    backend.PassTimingEnabled = false;
    backend.DestroyBuffer(fence);
    if (submit.All(ms => ms == 0))
        throw new InvalidOperationException("No CPU timings: build with -p:ParadiseProfiling=true (see README.md).");
    return new Result(Median(engine), Median(submit), Median(frame), gpu.Count > 0 ? Median(gpu) : null,
        pbr.Pipeline.Find<InstancingFeature>()!.DrawCalls, pbr.Pipeline.Find<ShadowFeature>()!.DrawCalls);
}

static double Median(List<double> values)
{
    values.Sort();
    return values[values.Count / 2];
}

internal readonly record struct Configuration(string Name, bool GpuDriven, bool Occlusion, bool MultiDraw);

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
    /// only behind its unsafe APIs.</summary>
    public static IReadbackRenderer Create(string backend, bool multiDraw, uint width, uint height)
    {
        if (backend == Vulkan)
        {
            return VulkanRenderer.CreateHeadless(new VulkanRendererOptions
            {
                DisabledFeatures = multiDraw ? VulkanFeatures.None : VulkanFeatures.MultiDrawIndirect | VulkanFeatures.MultiDrawIndirectCount,
            }, width, height);
        }
        var api = backend switch
        {
            "dawn-vulkan" => WebGpuBackend.Vulkan,
            "dawn-d3d12" => WebGpuBackend.Direct3D12,
            "dawn-metal" => WebGpuBackend.Metal,
            _ => WebGpuBackend.Default,
        };
        return WebGpuRenderer.CreateHeadless(new WebGpuRendererOptions { Backend = api, AllowUnsafeApis = multiDraw }, width, height);
    }
}

internal readonly record struct Result(double Engine, double Submit, double Frame, double? GpuPasses, int SceneDraws, int ShadowDraws);

internal sealed record Options(int[] InstanceCounts, int Meshes, uint Width, uint Height, int Frames, int Warmup, int Moving, string? Only = null)
{
    public string[] Backends { get; init; } = [global::Backends.Dawn];

    public static Options Parse(string[] args)
    {
        if (args.Length % 2 != 0)
            throw new ArgumentException($"Option '{args[^1]}' has no value.");
        var options = new Options([12_500, 25_000, 50_000], 200, 1280, 720, 60, 10, 0);
        for (var i = 0; i < args.Length; i += 2)
        {
            var value = args[i + 1];
            options = args[i] switch
            {
                "--instances" => options with { InstanceCounts = [.. value.Split(',').Select(int.Parse)] },
                "--meshes" => options with { Meshes = int.Parse(value, CultureInfo.InvariantCulture) },
                "--frames" => options with { Frames = int.Parse(value, CultureInfo.InvariantCulture) },
                "--warmup" => options with { Warmup = int.Parse(value, CultureInfo.InvariantCulture) },
                "--moving" => options with { Moving = int.Parse(value, CultureInfo.InvariantCulture) },
                "--only" => options with { Only = value },
                "--backend" => options with { Backends = ParseBackends(value) },
                "--size" => options with
                {
                    Width = uint.Parse(value.Split('x')[0], CultureInfo.InvariantCulture),
                    Height = uint.Parse(value.Split('x')[1], CultureInfo.InvariantCulture),
                },
                _ => throw new ArgumentException($"Unknown option '{args[i]}'."),
            };
        }
        return options;
    }

    private static string[] ParseBackends(string value)
    {
        var backends = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var backend in backends)
        {
            if (Array.IndexOf(global::Backends.All, backend) < 0)
                throw new ArgumentException($"Unknown backend '{backend}'; use {string.Join(", ", global::Backends.All)}.");
        }
        return backends;
    }
}

/// <summary>The stress scene: a ground plane and instances of displaced spheres at three tessellations
/// over eight shared materials, scattered over a 400 m square under a shadowing sun.</summary>
internal static class StressScene
{
    public static PbrScene Build(PbrRenderer pbr, Options options, int instanceCount)
    {
        var random = new Random(457);
        var materials = Enumerable.Range(0, 8).Select(i => pbr.Materials.AddMaterial(new PbrMaterialDesc
        {
            Name = $"stress{i}",
            BaseColorFactor = new Vector4(0.3f + 0.08f * i, 0.8f - 0.06f * i, 0.4f + (i % 3) * 0.2f, 1f),
            RoughnessFactor = 0.4f + 0.06f * i,
        })).ToArray();
        var meshes = new PbrMesh[options.Meshes];
        for (var m = 0; m < meshes.Length; m++)
        {
            var shape = new Vector4(2 + m % 5, 1 + m % 4, (float)random.NextDouble() * 6f, 0.1f + (float)random.NextDouble() * 0.25f);
            var material = materials[m % materials.Length];
            PbrPrimitive Level(int rings) { var (v, ix) = Sphere(rings, rings * 2, shape); return pbr.UploadPrimitive(v, ix, material); }
            meshes[m] = new PbrMesh([Level(32)])
            {
                Lods = [new PbrMeshLod([Level(16)], 0.08f), new PbrMeshLod([Level(7)], 0.025f)],
            };
        }
        var (cubeVertices, cubeIndices) = Procedural.UnitCube();
        var ground = new PbrMesh([pbr.UploadPrimitive(cubeVertices, cubeIndices, materials[0])]);
        var eye = new Vector3(0, 14, 160);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(eye, new Vector3(0, 0, 40), Vector3.UnitY),
                Position = eye,
                Projection = PbrMath.Perspective(MathF.PI / 3f, options.Width / (float)options.Height, 0.1f, 600f),
            },
            ClearColor = new ColorRgba(0.4f, 0.55f, 0.75f, 1f),
        };
        scene.Lights.Add(new PbrLight
        {
            Type = PbrLightType.Directional, Direction = Vector3.Normalize(new Vector3(0.4f, 1f, 0.3f)),
            Intensity = 3f, CastsShadows = true,
        });
        scene.Instances.Add(new PbrInstance { Mesh = ground, Model = Matrix4x4.CreateScale(420f, 0.5f, 420f) * Matrix4x4.CreateTranslation(0, -1f, 0) });
        for (var i = 0; i < instanceCount; i++)
        {
            var scale = 0.5f + (float)random.NextDouble() * 1.5f;
            scene.Instances.Add(new PbrInstance
            {
                Mesh = meshes[random.Next(meshes.Length)],
                Model = Matrix4x4.CreateRotationY((float)random.NextDouble() * MathF.Tau) * Matrix4x4.CreateScale(scale)
                    * Matrix4x4.CreateTranslation((float)random.NextDouble() * 400f - 200f, scale * 0.8f, (float)random.NextDouble() * 400f - 200f),
            });
        }
        return scene;
    }

    /// <summary>A sphere of <paramref name="rings"/> by <paramref name="segments"/> quads with its radius rippled by
    /// <paramref name="shape"/>, in the renderer's 12-float vertex layout.</summary>
    private static (float[] Vertices, uint[] Indices) Sphere(int rings, int segments, Vector4 shape)
    {
        var vertices = new List<float>((rings + 1) * (segments + 1) * 12);
        for (var r = 0; r <= rings; r++)
        {
            var theta = MathF.PI * r / rings;
            for (var s = 0; s <= segments; s++)
            {
                var phi = MathF.Tau * s / segments;
                var normal = new Vector3(MathF.Sin(theta) * MathF.Cos(phi), MathF.Cos(theta), MathF.Sin(theta) * MathF.Sin(phi));
                var radius = 1f + shape.W * MathF.Sin(shape.X * theta + shape.Z) * MathF.Cos(shape.Y * phi);
                var position = normal * radius;
                vertices.AddRange([position.X, position.Y, position.Z, normal.X, normal.Y, normal.Z,
                    s / (float)segments, r / (float)rings, -MathF.Sin(phi), 0f, MathF.Cos(phi), 1f]);
            }
        }
        var indices = new List<uint>(rings * segments * 6);
        for (var r = 0; r < rings; r++)
            for (var s = 0; s < segments; s++)
            {
                var a = (uint)(r * (segments + 1) + s);
                var b = a + (uint)segments + 1;
                indices.AddRange([a, b, a + 1, a + 1, b, b + 1]);
            }
        return ([.. vertices], [.. indices]);
    }
}
