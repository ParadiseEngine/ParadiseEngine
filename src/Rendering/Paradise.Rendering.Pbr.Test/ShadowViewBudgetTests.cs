using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>How many shadow views a frame plans (#583): the host's budget, past it the least important lights left
/// whole without a shadow, counted and logged, tables that follow the views frames plan, and frames past the 384 views
/// that were the limit drawn on the CPU path and GPU-driven.</summary>
public class ShadowViewBudgetTests
{
    private const float Cell = 4f;

    private sealed class Capture : ILogger
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }

    /// <summary>A floor seen from above, cut into cells: in each a post, and over it a point light that casts shadows and
    /// reaches no further than its own cell, so a cell's pixels follow its own light alone.</summary>
    private static PbrScene Grid(PbrRenderer pbr, int columns, int rows, bool sun = false)
    {
        var (vertices, indices) = Procedural.UnitCube();
        var mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, pbr.Materials.AddDefaultMaterial(new Vector4(0.8f, 0.8f, 0.8f, 1f)))]);
        var width = columns * Cell;
        var depth = rows * Cell;
        const float fov = MathF.PI / 3f;
        var eye = new Vector3(0f, depth * 0.5f / MathF.Tan(fov * 0.5f) * 1.04f, 0f);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(eye, Vector3.Zero, -Vector3.UnitZ),
                Projection = PbrMath.Perspective(fov, width / depth, 0.5f, eye.Y + 10f),
                Position = eye,
            },
            Ambient = new PbrAmbient { Sky = new Vector3(0.03f), Flat = true },
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
            Bloom = new PbrBloom { Enabled = false },
            ClearColor = new ColorRgba(0, 0, 0, 1),
        };
        scene.Instances.Add(new PbrInstance { Mesh = mesh, Model = Matrix4x4.CreateScale(width, 0.2f, depth) * Matrix4x4.CreateTranslation(0f, -0.1f, 0f) });
        if (sun)
            scene.Lights.Add(new PbrLight { Type = PbrLightType.Directional, Direction = Vector3.Normalize(new Vector3(0.3f, 1f, 0.2f)), Intensity = 0.2f, CastsShadows = true });
        for (var row = 0; row < rows; row++)
            for (var column = 0; column < columns; column++)
            {
                var center = new Vector3((column + 0.5f) * Cell - width * 0.5f, 0f, (row + 0.5f) * Cell - depth * 0.5f);
                scene.Instances.Add(new PbrInstance { Mesh = mesh, Model = Matrix4x4.CreateScale(0.5f, 0.6f, 0.5f) * Matrix4x4.CreateTranslation(center + new Vector3(0.6f, 0.3f, 0f)) });
                scene.Lights.Add(new PbrLight
                {
                    Type = PbrLightType.Point, Position = center + new Vector3(0f, 1f, 0f), Range = 1.9f, Intensity = 6f,
                    CastsShadows = true, ShadowResolution = 512,
                });
            }
        return scene;
    }

    private static int Shadowed(ShadowFeature shadows) => shadows.Views.Select(view => view.LightIndex).Distinct().Count();

    [Test]
    public async Task views_past_the_budget_go_by_priority_each_light_whole_and_are_counted_and_logged_once()
    {
        var log = new Capture();
        using var pbr = new PbrRenderer(new ResourceTrackingRenderer(), new FeatureSwitches(), 16, 16, logger: log);
        var shadows = pbr.Pipeline.Find<ShadowFeature>()!;
        shadows.AtlasSize = 8192;
        shadows.ShareAtlas = true;
        // A sun's four cascades and a hundred point lights: 604 views. The last light matters most.
        var scene = Grid(pbr, 10, 10, sun: true);
        scene.Lights[100].ShadowPriority = 5;

        pbr.RenderFrame(scene);
        pbr.RenderFrame(scene);
        await Assert.That(shadows.ViewBudget).IsEqualTo(384);
        await Assert.That(shadows.ViewLimit).IsEqualTo(384);
        // The last light's six, the sun's four and 62 lights' 372: the next light's six would pass 384.
        await Assert.That(shadows.Views.Count).IsEqualTo(382);
        await Assert.That(shadows.LightsWithoutShadow).IsEqualTo(37);
        await Assert.That(shadows.LightsPastViewLimit).IsEqualTo(37);
        var lit = shadows.Views.Select(view => view.LightIndex).Distinct().Order().ToArray();
        await Assert.That(lit).IsEquivalentTo(Enumerable.Range(0, 63).Append(100));
        await Assert.That(shadows.Views.GroupBy(view => view.LightIndex).All(light => light.Count() == (light.Key == 0 ? 4 : 6))).IsTrue();
        await Assert.That(log.Warnings.Count).IsEqualTo(1);
        await Assert.That(log.Warnings[0]).Contains("101 lights cast shadows and 37 have none")
            .And.Contains("the views of 37 would pass the frame's limit of 384 (ShadowFeature.ViewBudget)")
            .And.Contains("at most 4096");

        shadows.ViewBudget = FrameUniformsGpu.MaxShadowViews;
        pbr.RenderFrame(scene);
        await Assert.That(shadows.Views.Count).IsEqualTo(604);
        await Assert.That(shadows.LightsWithoutShadow).IsEqualTo(0);
        await Assert.That(Shadowed(shadows)).IsEqualTo(101);
        await Assert.That(log.Warnings.Count).IsEqualTo(1);

        shadows.ViewBudget = 10;
        pbr.RenderFrame(scene);
        await Assert.That(shadows.Views.Select(view => view.LightIndex).Distinct().Order()).IsEquivalentTo(new[] { 0, 100 });
        await Assert.That(shadows.LightsWithoutShadow).IsEqualTo(99);
        await Assert.That(log.Warnings.Count).IsEqualTo(2);
    }

    /// <summary>Lights the atlas has no room for are counted apart from those past the view limit, and logged as such.</summary>
    [Test]
    public async Task lights_the_atlas_has_no_room_for_are_not_counted_as_past_the_view_limit()
    {
        var log = new Capture();
        using var pbr = new PbrRenderer(new ResourceTrackingRenderer(), new FeatureSwitches(), 16, 16, logger: log);
        var shadows = pbr.Pipeline.Find<ShadowFeature>()!;
        shadows.AtlasSize = 512;
        var scene = Grid(pbr, 5, 4);

        pbr.RenderFrame(scene);
        // Sixteen 128-texel tiles: two point lights in their turn, lowered as far as tiles go.
        await Assert.That(Shadowed(shadows)).IsEqualTo(2);
        await Assert.That(shadows.LightsWithoutShadow).IsEqualTo(18);
        await Assert.That(shadows.LightsPastViewLimit).IsEqualTo(0);
        await Assert.That(log.Warnings.Single()).Contains("20 lights cast shadows and 18 have none")
            .And.Contains("the 512-texel atlas had no room for 18");
    }

    /// <summary>GPU-driven casters list what each view keeps in one binding, which holds fewer views than the budget asks
    /// for here: the frame's limit is theirs, the lights past it go without a shadow, and the log names the cause.</summary>
    [Test]
    public async Task gpu_driven_casters_lower_the_frames_limit_and_the_log_says_so()
    {
        var log = new Capture();
        using var pbr = new PbrRenderer(new ResourceTrackingRenderer { SupportsIndirectFirstInstance = true }, new FeatureSwitches(), 16, 16, logger: log);
        var shadows = pbr.Pipeline.Find<ShadowFeature>()!;
        shadows.ViewBudget = FrameUniformsGpu.MaxShadowViews;
        shadows.ShareAtlas = true;
        var scene = Grid(pbr, 17, 10);
        var post = scene.Instances[1];
        for (var i = 0; i < 40_000; i++)
            scene.Instances.Add(new PbrInstance { Mesh = post.Mesh, Model = post.Model * Matrix4x4.CreateTranslation(0f, 0f, 0.001f * i) });
        scene.Visibility.GpuDriven = true;

        pbr.RenderFrame(scene);
        pbr.RenderFrame(scene);
        var gpu = pbr.Pipeline.Find<GpuDrivenFeature>()!;
        await Assert.That(gpu.Active).IsTrue();
        var limit = (int)(GpuShadowCasters.MaxVisibleBytes / (sizeof(uint) * (long)gpu.Scene.VisibleCapacity));
        await Assert.That(limit).IsLessThan(1020).And.IsGreaterThan(384);
        await Assert.That(shadows.ViewLimit).IsEqualTo(limit);
        await Assert.That(shadows.Views.Count).IsEqualTo(limit / 6 * 6);
        await Assert.That(shadows.LightsWithoutShadow).IsEqualTo(170 - limit / 6);
        await Assert.That(shadows.LightsPastViewLimit).IsEqualTo(shadows.LightsWithoutShadow);
        await Assert.That(log.Warnings.Single()).Contains($"would pass the frame's limit of {limit} (what the GPU-driven casters' lists and records hold)");
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    [Arguments(FrameUniformsGpu.MaxShadowViews + 1)]
    public async Task a_budget_no_frame_can_hold_is_refused(int budget)
    {
        using var pbr = new PbrRenderer(new ResourceTrackingRenderer(), new FeatureSwitches(), 16, 16);
        var shadows = pbr.Pipeline.Find<ShadowFeature>()!;
        await Assert.That(() => shadows.ViewBudget = budget).Throws<ArgumentOutOfRangeException>();
        await Assert.That(shadows.ViewBudget).IsEqualTo(ShadowFeature.DefaultViewBudget);
    }

    /// <summary>The budget only caps: a frame within the old limit plans the same views, tiles and matrices under any
    /// budget, and uploads the same lights and views.</summary>
    [Test]
    public async Task a_frame_within_384_views_is_planned_alike_under_any_budget()
    {
        (ShadowView[] Views, byte[] Lights) Plan(int budget)
        {
            var backend = new ResourceTrackingRenderer();
            using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
            var shadows = pbr.Pipeline.Find<ShadowFeature>()!;
            shadows.ViewBudget = budget;
            shadows.ShareAtlas = true;
            pbr.RenderFrame(Grid(pbr, 9, 7, sun: true));
            var lights = backend.Buffers.Single(entry => entry.Value.Name == "PbrFrameLights").Key;
            return ([.. shadows.Views], backend.BufferData[lights]);
        }

        var before = Plan(ShadowFeature.DefaultViewBudget);
        var after = Plan(FrameUniformsGpu.MaxShadowViews);
        await Assert.That(before.Views.Length).IsEqualTo(382);
        await Assert.That(after.Views.SequenceEqual(before.Views)).IsTrue();
        await Assert.That(after.Lights.AsSpan().SequenceEqual(before.Lights)).IsTrue();
    }

    /// <summary>The budget reserves nothing: every buffer is what it is under the default budget, the light and view
    /// buffer grows with the views frames plan, and a light's record names its first view wherever that falls.</summary>
    [Test]
    public async Task buffers_follow_the_views_a_frame_plans_and_not_the_budget()
    {
        (ResourceTrackingRenderer Backend, PbrRenderer Pbr, ShadowFeature Shadows) Start(int budget)
        {
            var backend = new ResourceTrackingRenderer();
            var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
            var shadows = pbr.Pipeline.Find<ShadowFeature>()!;
            shadows.ViewBudget = budget;
            shadows.ShareAtlas = true;
            pbr.RenderFrame(Grid(pbr, 2, 2));
            return (backend, pbr, shadows);
        }
        static (string?, ulong)[] Sizes(ResourceTrackingRenderer backend) =>
            [.. backend.Buffers.Values.Select(buffer => (buffer.Name, buffer.Size)).Order()];

        var byDefault = Start(ShadowFeature.DefaultViewBudget);
        using var defaultPbr = byDefault.Pbr;
        var (backend, pbr, shadows) = Start(FrameUniformsGpu.MaxShadowViews);
        using var owned = pbr;
        await Assert.That(shadows.Views.Count).IsEqualTo(24);
        await Assert.That(Sizes(backend)).IsEquivalentTo(Sizes(byDefault.Backend));

        FrameLightGpu[] Lights()
        {
            var buffer = backend.Buffers.Single(entry => entry.Value.Name == "PbrFrameLights").Key;
            return MemoryMarshal.Cast<byte, FrameLightGpu>(backend.BufferData[buffer]).ToArray();
        }
        await Assert.That(Lights().Length).IsEqualTo(32);

        // 170 point lights fill the default atlas with the smallest tiles: 1,020 views.
        pbr.RenderFrame(Grid(pbr, 17, 10));
        await Assert.That(shadows.Views.Count).IsEqualTo(1020);
        await Assert.That(shadows.LightsWithoutShadow).IsEqualTo(0);
        var records = Lights();
        var views = shadows.Views.ToList();
        await Assert.That(records.Length).IsEqualTo(2048);
        for (var light = 0; light < 170; light++)
        {
            var first = views.FindIndex(view => view.LightIndex == light);
            await Assert.That(first).IsEqualTo(light * 6);
            await Assert.That(records[light].Light.SpotAngles.Z).IsEqualTo((float)first);
            await Assert.That(records[light].Light.ShadowAtlas.Y).IsEqualTo(6f);
            await Assert.That(records[170 + first].View.ViewProj).IsEqualTo(views[first].Vp);
            await Assert.That(records[170 + first + 5].View.Rect.Z).IsEqualTo(126f / 4096f);
        }
    }

    /// <summary>A warm frame past 384 views allocates nothing: while its views keep their tiles, while a caster moves
    /// through some of them, and while every one is redrawn.</summary>
    [Test]
    public async Task frames_past_384_views_allocate_nothing_once_warm()
    {
        using var pbr = new PbrRenderer(new ResourceTrackingRenderer { KeepCommands = false }, new FeatureSwitches(), 16, 16);
        var shadows = pbr.Pipeline.Find<ShadowFeature>()!;
        shadows.ViewBudget = FrameUniformsGpu.MaxShadowViews;
        shadows.ShareAtlas = true;
        var scene = Grid(pbr, 17, 10);
        var mover = scene.Instances[1];
        var placed = mover.Model;

        long Allocated(Action frame)
        {
            var least = long.MaxValue;
            for (var window = 0; window < 3 && least != 0; window++)
            {
                for (var warm = 0; warm < 4; warm++) frame();
                var before = GC.GetAllocatedBytesForCurrentThread();
                for (var measured = 0; measured < 8; measured++) frame();
                least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
            }
            return least;
        }

        var still = Allocated(() => pbr.RenderFrame(scene));
        await Assert.That(shadows.Views.Count).IsEqualTo(1020);
        await Assert.That(shadows.CacheStatistics.KeptViews).IsEqualTo(1020);
        var step = 0;
        var moving = Allocated(() =>
        {
            mover.Model = placed * Matrix4x4.CreateTranslation(0f, 0f, (step++ & 1) * 0.1f);
            pbr.RenderFrame(scene);
        });
        await Assert.That(shadows.CacheStatistics.Casters).IsGreaterThan(0);
        await Assert.That(shadows.CacheStatistics.KeptViews).IsGreaterThan(900);
        shadows.ForceRedraw = true;
        var redrawn = Allocated(() => pbr.RenderFrame(scene));
        await Assert.That(shadows.CacheStatistics.RedrawnViews).IsEqualTo(1020);

        await Assert.That(still).IsEqualTo(0L);
        await Assert.That(moving).IsEqualTo(0L);
        await Assert.That(redrawn).IsEqualTo(0L);
    }
}
