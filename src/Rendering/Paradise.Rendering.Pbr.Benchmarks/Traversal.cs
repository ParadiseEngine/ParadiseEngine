using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Paradise.Features;
using Paradise.Rendering.Vulkan;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Benchmarks;

/// <summary>The <c>traversal</c> scenario (#522): the stress field at start-up, then content and features brought in one
/// step at a time, as a level would, reporting the pipelines each frame builds after the first and what they cost.</summary>
/// <remarks>The sequence is fixed, so runs with the pipeline cache off, empty and filled compare step for step. Each step
/// changes the scene, renders one frame, then <see cref="Options.Frames"/> frames more with nothing new, whose median is
/// the step's steady frame. Every frame starts with the GPU idle, as in the other scenarios.</remarks>
internal static class Traversal
{
    public const string Name = "traversal";

    /// <summary>A change a level makes while it is played: null when it ran, or why this backend cannot run it.</summary>
    private sealed record Step(string Name, Func<Level, string?> Apply);

    private static readonly Step[] s_steps =
    [
        new("a skinned character", level => level.AddCharacter()),
        new("a cutout, double-sided material", level => level.AddSpheres(new PbrMaterialDesc { Name = "cutout", AlphaMode = PbrAlphaMode.Mask, BaseColorFactor = new Vector4(0.3f, 0.7f, 0.2f, 1f) })),
        new("a single-sided material", level => level.AddSpheres(new PbrMaterialDesc { Name = "single-sided", DoubleSided = false, BaseColorFactor = new Vector4(0.7f, 0.4f, 0.2f, 1f) })),
        new("a mirrored instance of it", level => level.AddMirrored()),
        new("a blended material", level => level.AddSpheres(new PbrMaterialDesc { Name = "blended", AlphaMode = PbrAlphaMode.Blend, BaseColorFactor = new Vector4(0.4f, 0.7f, 0.9f, 0.4f) })),
        new("a shadowed spot light", level => level.AddLight(PbrLightType.Spot)),
        new("a shadowed point light", level => level.AddLight(PbrLightType.Point)),
        new("TAA", level => Enable(() => level.Scene.Taa.Enabled = true)),
        new("bloom", level => Enable(() => level.Scene.Bloom.Enabled = true)),
        new("SSAO", level => Enable(() => level.Scene.Ssao.Enabled = true)),
        new("fog", level => Enable(() =>
        {
            level.Scene.Fog.Enabled = true;
            level.Scene.Fog.Density = 0.004f;
            level.Scene.Fog.MaxDistance = 300f;
        })),
        new("probe GI", level => Enable(() =>
            level.Pbr.Pipeline.Find<ProbeGiFeature>()!.Settings = new PbrGi { Enabled = true, ProbesPerFrame = level.Options.GiProbesPerFrame })),
        new("SSR", level => Enable(() => level.Scene.Ssr.Enabled = true)),
        new("the GPU-driven path", level => level.Backend.SupportsIndirectFirstInstance
            ? Enable(() => level.Scene.Visibility.GpuDriven = true)
            : "indirect first instance not offered by this adapter"),
        new("occlusion culling", level => Enable(() => level.Scene.Visibility.OcclusionEnabled = true)),
    ];

    public static void Run(Options options)
    {
        var instances = options.InstanceCounts[0];
        Console.WriteLine($"{instances} instances of {options.Meshes} meshes, {options.Width}x{options.Height}; each step renders one frame, then {options.Frames} with nothing new.");
        Console.WriteLine($"Pipeline cache: {options.PipelineCache ?? "the renderers' own"}.");
        Console.WriteLine();
        foreach (var backend in options.Backends)
        {
            for (var run = 1; run <= options.Repeat; run++) RunOnce(options, backend, run, instances);
        }
    }

    private static void RunOnce(Options options, string backendName, int run, int instanceCount)
    {
        var label = global::Backends.Label(backendName);
        var title = options.Repeat > 1 ? $"{label}, run {run}" : label;
        IReadbackRenderer backend;
        try
        {
            backend = global::Backends.Create(backendName, multiDraw: false, options.Width, options.Height, options.PipelineCache,
                parallelPipelines: options.ParallelPipelines, skipShaderOptimizations: options.SkipShaderOptimizations, useDxc: options.UseDxc);
        }
        catch (Exception error) when (error is AdapterUnavailableException or VulkanUnavailableException or DllNotFoundException)
        {
            Console.WriteLine($"### {title}: unavailable ({error.Message})");
            Console.WriteLine();
            return;
        }
        using var _ = backend;
        if (backend.PipelineCreations is not { } log)
        {
            Console.WriteLine($"### {title}: the backend reports no pipelines");
            Console.WriteLine();
            return;
        }
        log.Recording = true;
        var fence = backend.CreateBuffer(new BufferDesc("TraversalFence", 4, BufferUsage.CopySrc | BufferUsage.Storage));
        void Idle() => backend.ReadbackBuffer(fence, 0, 4);

        var clock = Stopwatch.StartNew();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(FeatureOverrides.Parse(options.Features)), options.Width, options.Height);
        var creation = clock.Elapsed.TotalMilliseconds;
        clock.Restart();
        var content = StressScene.Build(pbr, options, instanceCount);
        var upload = clock.Elapsed.TotalMilliseconds;
        var level = new Level(pbr, backend, content.Scene, options);

        var frames = new List<Frame>();
        var seconds = 0f;
        Frame Render(string? step, in PipelineCreationMark before)
        {
            content.Characters?.Pose(pbr, seconds);
            level.Characters?.Pose(pbr, seconds);
            seconds += 1f / 60f;
            Idle();
            clock.Restart();
            pbr.RenderFrame(level.Scene);
            Idle();
            var frame = new Frame(frames.Count, step, clock.Elapsed.TotalMilliseconds, pbr.LastFramePipelines.Pipelines, log.Since(before));
            frames.Add(frame);
            return frame;
        }

        var first = Render(null, log.Mark());
        for (var i = 0; i < options.Frames; i++) Render(null, log.Mark());
        var startup = pbr.StartupPipelines;
        var skipped = new List<(string Step, string Reason)>();
        foreach (var step in s_steps)
        {
            var before = log.Mark();
            if (step.Apply(level) is { } reason)
            {
                skipped.Add((step.Name, reason));
                continue;
            }
            Render(step.Name, before);
            for (var i = 0; i < options.Frames; i++) Render(null, log.Mark());
        }
        backend.DestroyBuffer(fence);
        Print(title, log, frames, startup, skipped, creation, upload, first.Milliseconds);
    }

    private static string? Enable(Action change)
    {
        change();
        return null;
    }

    private static void Print(string title, PipelineCreationLog log, List<Frame> frames, PipelineCreationRange startup,
        List<(string Step, string Reason)> skipped, double creation, double upload, double firstFrame)
    {
        var median = Median(frames.Skip(1).Select(f => f.Milliseconds));
        var lateFrames = frames.Skip(1).Where(f => f.InFrame.Count > 0).ToList();
        var late = lateFrames.Sum(f => f.InFrame.Count);
        var lateMs = lateFrames.Sum(f => f.InFrame.Duration.TotalMilliseconds);
        Console.WriteLine($"### {title}");
        Console.WriteLine();
        Console.WriteLine(Invariant($"First playable: {creation + upload + firstFrame:0.0} ms (renderer {creation:0.0}, scene upload {upload:0.0}, first frame {firstFrame:0.0})."));
        Console.WriteLine(Invariant($"Built at start-up: {startup.Count} pipelines in {startup.Duration.TotalMilliseconds:0.0} ms ({Outcomes(log.RecordsOf(startup).ToArray())})."));
        Console.WriteLine(Invariant($"Built late: {late} pipelines in {lateMs:0.0} ms over {lateFrames.Count} frames ({Outcomes(lateFrames.SelectMany(f => log.RecordsOf(f.InFrame).ToArray()))}); median frame {median:0.00} ms."));
        if (lateFrames.Count > 0)
        {
            var worst = lateFrames.MaxBy(f => f.Milliseconds)!;
            Console.WriteLine(Invariant($"Worst late frame: {worst.Milliseconds:0.0} ms, {worst.Milliseconds / median:0.0}x the median, of which {worst.InFrame.Duration.TotalMilliseconds:0.0} ms building {worst.InFrame.Count} pipelines."));
        }
        Console.WriteLine();
        Console.WriteLine("| Frame | Step | Pipelines | Building ms | Frame ms | Steady ms | x median | Outside the frame |");
        Console.WriteLine("|---:|---|---:|---:|---:|---:|---:|---|");
        for (var i = 1; i < frames.Count; i++)
        {
            var frame = frames[i];
            if (frame.Step is null && frame.InFrame.Count == 0) continue;
            var steady = Median(frames.Skip(i + 1).TakeWhile(f => f.Step is null).Select(f => f.Milliseconds));
            var outside = frame.Step is null ? 0 : frame.Total.Count - frame.InFrame.Count;
            var outsideMs = frame.Total.Duration.TotalMilliseconds - frame.InFrame.Duration.TotalMilliseconds;
            Console.WriteLine(Invariant(
                $"| {frame.Index} | {frame.Step ?? "(none)"} | {frame.InFrame.Count} | {frame.InFrame.Duration.TotalMilliseconds:0.00} | {frame.Milliseconds:0.00} | {(double.IsNaN(steady) ? "n/a" : steady.ToString("0.00", CultureInfo.InvariantCulture))} | {frame.Milliseconds / median:0.0} | {(outside > 0 ? Invariant($"{outside} in {outsideMs:0.00} ms") : "")} |"));
        }
        foreach (var (step, reason) in skipped) Console.WriteLine($"Skipped {step}: {reason}.");
        Console.WriteLine();
        foreach (var frame in lateFrames)
        {
            Console.WriteLine($"Frame {frame.Index} ({frame.Step ?? "no step"}) built:");
            foreach (var record in log.RecordsOf(frame.InFrame))
            {
                var entries = record.FragmentEntryPoint is null ? record.EntryPoint : $"{record.EntryPoint}/{record.FragmentEntryPoint}";
                Console.WriteLine(Invariant($"- {record.Kind} {record.Program ?? "(unnamed)"} {entries}: {record.Duration.TotalMilliseconds:0.00} ms, cache {record.Cache}"));
            }
        }
        Console.WriteLine();
    }

    private static string Outcomes(IEnumerable<PipelineCreation> records)
    {
        var counts = records.GroupBy(r => r.Cache).OrderBy(g => g.Key).Select(g => $"{g.Key.ToString().ToLowerInvariant()} {g.Count()}").ToList();
        return counts.Count == 0 ? "none recorded" : "cache " + string.Join(", ", counts);
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? double.NaN : sorted[sorted.Length / 2];
    }

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    /// <param name="InFrame">What the backend built during the frame, as <see cref="PbrRenderer.LastFramePipelines"/> says.</param>
    /// <param name="Total">What it built from the start of the frame's step, its scene changes included.</param>
    private sealed record Frame(int Index, string? Step, double Milliseconds, PipelineCreationRange InFrame, PipelineCreationRange Total);

    /// <summary>The scene a traversal changes, and the content its steps add 80–120 m ahead of the camera, each step in a
    /// column of its own.</summary>
    private sealed class Level(PbrRenderer pbr, IReadbackRenderer backend, PbrScene scene, Options options)
    {
        private PbrMesh? _singleSided;
        private int _column;

        public PbrRenderer Pbr { get; } = pbr;
        public IReadbackRenderer Backend { get; } = backend;
        public PbrScene Scene { get; } = scene;
        public Options Options { get; } = options;
        public Characters? Characters { get; private set; }

        public string? AddCharacter()
        {
            var material = Pbr.Materials.AddMaterial(new PbrMaterialDesc { Name = "character", BaseColorFactor = new Vector4(0.8f, 0.6f, 0.5f, 1f) });
            var (vertices, jointsWeights, indices) = StressScene.Character();
            var instance = new PbrInstance
            {
                Mesh = new PbrMesh([Pbr.UploadSkinnedPrimitive(vertices, jointsWeights, indices, material)]),
                Model = Matrix4x4.CreateTranslation(NextColumn(), -0.75f, 90f),
                // After the stress scene's own characters' palettes.
                JointOffset = Options.Skinned * StressScene.CharacterJoints,
                GiMode = PbrGiMode.Dynamic,
            };
            Scene.Instances.Add(instance);
            Characters = new Characters([instance]);
            return null;
        }

        public string? AddSpheres(PbrMaterialDesc desc)
        {
            var material = Pbr.Materials.AddMaterial(desc);
            var (vertices, indices) = StressScene.Sphere(16, 32, new Vector4(3, 2, 0, 0.15f));
            var mesh = new PbrMesh([Pbr.UploadPrimitive(vertices, indices, material)]);
            if (!desc.DoubleSided) _singleSided = mesh;
            var x = NextColumn();
            for (var i = 0; i < 4; i++)
                Scene.Instances.Add(new PbrInstance { Mesh = mesh, Model = Matrix4x4.CreateTranslation(x, 1f, 80f + 12f * i) });
            return null;
        }

        public string? AddMirrored()
        {
            if (_singleSided is null) return "no single-sided mesh to mirror";
            Scene.Instances.Add(new PbrInstance
            {
                Mesh = _singleSided,
                Model = Matrix4x4.CreateScale(-1f, 1f, 1f) * Matrix4x4.CreateTranslation(NextColumn(), 1f, 95f),
            });
            return null;
        }

        public string? AddLight(PbrLightType type)
        {
            Scene.Lights.Add(new PbrLight
            {
                Type = type,
                Position = new Vector3(NextColumn(), type == PbrLightType.Spot ? 6f : 2f, 95f),
                Direction = Vector3.UnitY,
                Color = new Vector3(1f, 0.9f, 0.8f),
                Intensity = 6f,
                Range = 14f,
                SpotOuterDegrees = 40f,
                SpotInnerDegrees = 30f,
                CastsShadows = true,
            });
            return null;
        }

        private float NextColumn() => -35f + 7f * _column++;
    }
}
