using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Paradise.Rendering.WebGPU;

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
        public List<string> Errors { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error) lock (Errors) Errors.Add(formatter(state, exception));
            else if (logLevel == LogLevel.Warning) lock (Warnings) Warnings.Add(formatter(state, exception));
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
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16, logger: log);
        var shadows = pbr.Pipeline.Find<ShadowFeature>()!;
        shadows.AtlasSize = 8192;
        shadows.ShareAtlas = true;
        // What lighting.slang's shadowViewCount() returns to a shader: the views the frame planned.
        var uniforms = backend.Buffers.Single(static buffer => buffer.Value.Name == "PbrFrameUniforms").Key;
        int Counted() => (int)MemoryMarshal.Read<FrameUniformsGpu>(backend.BufferData[uniforms]).ShadowFilter.W;
        // A sun's four cascades and a hundred point lights: 604 views. The last light matters most.
        var scene = Grid(pbr, 10, 10, sun: true);
        scene.Lights[100].ShadowPriority = 5;

        pbr.RenderFrame(scene);
        pbr.RenderFrame(scene);
        await Assert.That(shadows.ViewBudget).IsEqualTo(384);
        await Assert.That(shadows.ViewLimit).IsEqualTo(384);
        // The last light's six, the sun's four and 62 lights' 372: the next light's six would pass 384.
        await Assert.That(shadows.Views.Count).IsEqualTo(382);
        await Assert.That(Counted()).IsEqualTo(382);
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
        await Assert.That(Counted()).IsEqualTo(604);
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

    /// <summary>Where the main pass reads materials from their records (#604), the shadow casters are planned as without:
    /// the same views, limit and draws, and the records' indices cover the camera's views, not the shadow views.</summary>
    [Test]
    public async Task material_records_leave_the_shadow_views_and_their_limit_as_they_are()
    {
        (int Views, int Limit, int Draws, bool Records, int VisibleCapacity, long RecordIndexBytes) Plan(bool records)
        {
            var backend = new ResourceTrackingRenderer { SupportsIndirectFirstInstance = true, SupportsBindless = true };
            using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
            var shadows = pbr.Pipeline.Find<ShadowFeature>()!;
            shadows.ViewBudget = FrameUniformsGpu.MaxShadowViews;
            shadows.ShareAtlas = true;
            var scene = Grid(pbr, 17, 10);
            scene.Visibility.GpuDriven = true;
            scene.Visibility.MaterialRecords = records ? PbrMaterialRecords.On : PbrMaterialRecords.Off;
            pbr.RenderFrame(scene);
            pbr.RenderFrame(scene);
            var gpu = pbr.Pipeline.Find<GpuDrivenFeature>()!;
            var indices = backend.Buffers.Values.Where(buffer => buffer.Name == "PbrGpuRecordIndices").Sum(buffer => (long)buffer.Size);
            return (shadows.Views.Count, shadows.ViewLimit, shadows.DrawCalls, gpu.Active && gpu.Scene.UsesRecords, gpu.Scene.VisibleCapacity, indices);
        }

        var bound = Plan(records: false);
        var fromRecords = Plan(records: true);
        await Assert.That(bound.Records).IsFalse();
        await Assert.That(fromRecords.Records).IsTrue();
        await Assert.That(bound.RecordIndexBytes).IsEqualTo(0L);
        await Assert.That(fromRecords.Views).IsEqualTo(1020);
        await Assert.That((fromRecords.Views, fromRecords.Limit, fromRecords.Draws)).IsEqualTo((bound.Views, bound.Limit, bound.Draws));
        await Assert.That(fromRecords.RecordIndexBytes).IsGreaterThan(0L)
            .And.IsLessThanOrEqualTo(GpuDrivenFrameData.OcclusionViewCount * (long)fromRecords.VisibleCapacity * sizeof(uint) + 16);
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

    /// <summary>12,000 casters in 1,020 views, every view drawn: sized for every caster in every view, as before #584,
    /// their instances were 12 million, some 930 MiB. The pages hold what the frame draws, far below a binding's limit.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task many_casters_in_1020_views_reserve_what_they_draw(bool instancing)
    {
        var renderer = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(renderer, new FeatureSwitches(), 16, 16);
        var shadows = pbr.Pipeline.Find<ShadowFeature>()!;
        shadows.ViewBudget = FrameUniformsGpu.MaxShadowViews;
        shadows.ShareAtlas = true;
        shadows.ForceRedraw = true;
        var scene = Grid(pbr, 17, 10);
        var post = scene.Instances[1];
        for (var i = 0; i < 12_000; i++)
            scene.Instances.Add(new PbrInstance
            {
                Mesh = post.Mesh,
                Model = Matrix4x4.CreateScale(0.1f) * Matrix4x4.CreateTranslation((i % 120 - 59.5f) * 0.56f, 0.05f, (i / 120 - 49.5f) * 0.39f),
            });
        scene.Instancing.Enabled = instancing;
        pbr.RenderFrame(scene);

        await Assert.That(shadows.Views.Count).IsEqualTo(1020);
        await Assert.That(shadows.CacheStatistics.RedrawnViews).IsEqualTo(1020);
        // Most casters stand in a light's reach, and in more than one of its faces.
        await Assert.That(shadows.DrawCalls + shadows.SavedDrawCalls).IsGreaterThan(12_000);
        var shadow = renderer.Buffers.Values.Where(buffer => buffer.Name!.StartsWith("PbrShadow", StringComparison.Ordinal)).ToArray();
        await Assert.That(shadow.Length).IsGreaterThan(0);
        await Assert.That(shadow.Max(buffer => (long)buffer.Size)).IsLessThanOrEqualTo(32L << 20);
    }

    // A cell is this many pixels a side in the frames drawn on a GPU, its post's shadow a dozen or more of them.
    private const int CellPixels = 24;
    // A shadowed texel of the lit floor is darker by far more than this, and a light drawn the same differs by far less.
    private const int ShadowStep = 16;
    private const int MinShadowPixels = 4;

    private static int Difference(byte[] a, byte[] b, int pixel)
    {
        var most = 0;
        for (var channel = 0; channel < 3; channel++) most = Math.Max(most, Math.Abs(a[pixel * 4 + channel] - b[pixel * 4 + channel]));
        return most;
    }

    /// <summary>In each cell of the grid, the pixels where two frames differ by more than a shadow's step.</summary>
    /// <remarks>The camera stands 4% higher than the grid needs, so the grid is the frame but for a margin; it is
    /// symmetric, so the count holds whichever way up a backend hands the image back.</remarks>
    private static int[] ShadowPixels(byte[] a, byte[] b, int columns, int rows)
    {
        var width = columns * CellPixels;
        var height = rows * CellPixels;
        var counts = new int[columns * rows];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var u = ((x + 0.5f) / width - 0.5f) * 1.04f + 0.5f;
                var v = ((y + 0.5f) / height - 0.5f) * 1.04f + 0.5f;
                if (u < 0f || u >= 1f || v < 0f || v >= 1f) continue;
                if (Difference(a, b, y * width + x) > ShadowStep) counts[(int)(v * rows) * columns + (int)(u * columns)]++;
            }
        return counts;
    }

    /// <summary>Frames past 384 views on a GPU, the atlas shared: 65 point lights' 390 views, and 170 lights' 1,020,
    /// which fill the default atlas with the smallest tiles. Every light's post casts its shadow; a light whose views
    /// lie past 384 draws its cell as it does alone, where its views are the first; and under the default budget the
    /// frame still draws, the lights past it without a shadow.</summary>
    [Test]
    [Arguments(13, 5, false)]
    [Arguments(13, 5, true)]
    [Arguments(17, 10, false)]
    [Arguments(17, 10, true)]
    public async Task a_frame_past_384_views_draws_every_lights_shadow(int columns, int rows, bool gpuDriven)
    {
        var width = (uint)(columns * CellPixels);
        var height = (uint)(rows * CellPixels);
        var log = new Capture();
        IReadbackRenderer backend;
        try { backend = TestBackend.CreateHeadless(width, height, log); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter available: {error.Message}");
            return;
        }
        using var lifetime = backend;
        var lights = columns * rows;
        var onGpuPath = true;

        (byte[] Pixels, int Views, int Without, uint SmallestTile, uint LargestTile) Render(int budget, bool shadows = true, int only = -1)
        {
            using var pbr = new PbrRenderer(backend, new FeatureSwitches(), width, height, logger: log);
            var feature = pbr.Pipeline.Find<ShadowFeature>()!;
            feature.ViewBudget = budget;
            feature.ShareAtlas = true;
            var scene = Grid(pbr, columns, rows);
            scene.Visibility.GpuDriven = gpuDriven;
            for (var light = 0; light < lights; light++)
            {
                scene.Lights[light].CastsShadows = shadows && (only < 0 || light == only);
                // Alone, a light is given what it asks for: the tile the shared atlas leaves it.
                if (only >= 0) scene.Lights[light].ShadowResolution = 128;
            }
            for (var frame = 0; frame < 3; frame++) GpuDrivenTests.Render(backend, pbr, scene);
            onGpuPath &= pbr.Pipeline.Find<GpuDrivenFeature>()!.Active;
            var pixels = backend.ReadbackColor(out var readWidth, out var readHeight).ToArray();
            if (readWidth != width || readHeight != height) throw new InvalidOperationException($"Read back {readWidth}x{readHeight}.");
            var sizes = feature.Views.Select(view => view.Tile.Size).DefaultIfEmpty(0u).ToArray();
            return (pixels, feature.Views.Count, feature.LightsWithoutShadow, sizes.Min(), sizes.Max());
        }

        var none = Render(FrameUniformsGpu.MaxShadowViews, shadows: false);
        if (gpuDriven && !onGpuPath)
        {
            Skip.Test("The backend has no indirect first instance: the frame stays on the CPU path.");
            return;
        }
        var all = Render(FrameUniformsGpu.MaxShadowViews);
        await Assert.That(none.Views).IsEqualTo(0);
        await Assert.That(all.Views).IsEqualTo(lights * 6);
        await Assert.That(all.Views).IsGreaterThan(384);
        await Assert.That(all.Without).IsEqualTo(0);
        await Assert.That((all.SmallestTile, all.LargestTile)).IsEqualTo((128u, 128u));

        var shadowed = ShadowPixels(all.Pixels, none.Pixels, columns, rows);
        var missing = Enumerable.Range(0, lights).Where(cell => shadowed[cell] < MinShadowPixels).ToArray();
        if (missing.Length > 0)
            Assert.Fail($"{missing.Length} of {lights} cells show no shadow (pixels changed per cell: {string.Join(" ", shadowed)}).");

        // The first light's views are 0 to 5 either way; the last light's are the frame's last six, past 384.
        foreach (var light in new[] { 0, lights - 1 })
        {
            var alone = Render(FrameUniformsGpu.MaxShadowViews, only: light);
            await Assert.That(alone.Views).IsEqualTo(6);
            await Assert.That((alone.SmallestTile, alone.LargestTile)).IsEqualTo((128u, 128u));
            var cells = ShadowPixels(alone.Pixels, none.Pixels, columns, rows);
            await Assert.That(cells.Count(count => count > 0)).IsEqualTo(1);
            var compared = 0;
            var worst = 0;
            for (var pixel = 0; pixel < width * height; pixel++)
            {
                if (Difference(alone.Pixels, none.Pixels, pixel) <= ShadowStep) continue;
                compared++;
                worst = Math.Max(worst, Difference(all.Pixels, alone.Pixels, pixel));
            }
            await Assert.That(compared).IsGreaterThanOrEqualTo(MinShadowPixels);
            await Assert.That(worst).IsLessThanOrEqualTo(2);
        }

        // 64 point lights' faces are the default budget: the frame draws, the lights past it lit and unshadowed.
        var budgeted = Render(ShadowFeature.DefaultViewBudget);
        await Assert.That(budgeted.Views).IsEqualTo(384);
        await Assert.That(budgeted.Without).IsEqualTo(lights - 64);
        var underBudget = ShadowPixels(budgeted.Pixels, none.Pixels, columns, rows);
        await Assert.That(underBudget.Count(count => count >= MinShadowPixels)).IsEqualTo(64);
        await Assert.That(underBudget.Count(count => count == 0)).IsEqualTo(lights - 64);
        await Assert.That(string.Join("\n", log.Errors)).IsEqualTo(string.Empty);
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
