using System.Numerics;
using System.Runtime.CompilerServices;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Where shadow casters' instances and draws are staged (#583): pages that follow what a frame draws, none past
/// a storage binding's limit, and the same picture however many it takes.</summary>
public class ShadowPagesTests
{
    private const uint Size = 96;

    private static readonly BindGroupLayoutDesc s_layout = new(0, [new BindGroupLayoutEntryDesc(0, ShaderStage.Vertex, BindingResourceType.ReadonlyStorageBuffer, 0)]);

    [Test]
    public async Task rows_of_a_batch_share_a_page_and_pages_double_up_to_the_limit()
    {
        var renderer = new ResourceTrackingRenderer();
        using var pages = new InstancePages<Vector4>(renderer, "Rows") { PageBytes = 10_000 * 16 };
        int Take(int count, out int first) => pages.Take(count, out first).Length;

        await Assert.That(Take(4000, out var first)).IsEqualTo(4000);
        var page0 = pages.Group(s_layout);
        await Assert.That(first).IsEqualTo(0);
        // 96 rows are left in the first page: a batch of 97 starts the next, twice its size.
        await Assert.That(Take(97, out first)).IsEqualTo(97);
        await Assert.That(first).IsEqualTo(0);
        await Assert.That(pages.Group(s_layout)).IsNotEqualTo(page0);
        await Assert.That(Take(3, out first)).IsEqualTo(3);
        await Assert.That(first).IsEqualTo(97);
        // Longer than any page may be: as much as one holds, and the rest when asked again.
        await Assert.That(Take(12_000, out first)).IsEqualTo(10_000);
        await Assert.That(Take(2_000, out first)).IsEqualTo(2_000);
        await Assert.That(pages.PageCount).IsEqualTo(4);
        await Assert.That(renderer.Buffers.Values.Select(buffer => (int)buffer.Size / 16)).IsEquivalentTo(new[] { 4096, 8192, 10_000, 10_000 });

        pages.Clear();
        await Assert.That(Take(10, out first)).IsEqualTo(10);
        await Assert.That(first).IsEqualTo(0);
        await Assert.That(pages.Group(s_layout)).IsEqualTo(page0);
        await Assert.That(pages.PageCount).IsEqualTo(4);
    }

    [Test]
    public async Task warm_pages_allocate_nothing()
    {
        using var pages = new InstancePages<Vector4>(new ResourceTrackingRenderer(), "Rows");
        void Frame()
        {
            pages.Clear();
            for (var batch = 0; batch < 50; batch++)
            {
                pages.Take(300, out _).Clear();
                pages.Group(s_layout);
            }
        }
        Frame();
        Frame();
        var before = GC.GetAllocatedBytesForCurrentThread();
        Frame();
        await Assert.That(GC.GetAllocatedBytesForCurrentThread() - before).IsEqualTo(0L);
    }

    private static PbrScene Scene(PbrRenderer pbr, int casters, int lights, float spread)
    {
        var (vertices, indices) = Procedural.UnitCube();
        var material = pbr.Materials.AddDefaultMaterial(new Vector4(0.8f, 0.8f, 0.8f, 1f));
        var mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]);
        var eye = new Vector3(0f, 6f, 7f);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(eye, Vector3.Zero, Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 3f, 1f, 0.1f, 100f),
                Position = eye,
            },
            Ambient = new PbrAmbient { Sky = new Vector3(0.05f), Flat = true },
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
        };
        scene.Instances.Add(new PbrInstance { Mesh = mesh, Model = Matrix4x4.CreateScale(12f, 0.1f, 12f) });
        for (var i = 0; i < casters; i++)
            scene.Instances.Add(new PbrInstance
            {
                Mesh = mesh,
                Model = Matrix4x4.CreateScale(0.3f, 0.5f + i % 3 * 0.3f, 0.3f)
                    * Matrix4x4.CreateTranslation((i % 7 - 3) * spread, 0.4f, (i / 7 % 7 - 3) * spread - i / 49 * spread * 7),
            });
        scene.Lights.Add(new PbrLight { Type = PbrLightType.Directional, Direction = Vector3.Normalize(new Vector3(0.5f, 1f, 0.3f)), Intensity = 0.6f, CastsShadows = true });
        for (var i = 0; i < lights; i++)
            scene.Lights.Add(new PbrLight
            {
                Type = PbrLightType.Point, Position = new Vector3(i % 4 * 2f - 3f, 2.5f, i / 4 * 2f - 2f), Range = 8f, Intensity = 3f / lights,
                CastsShadows = true, ShadowResolution = 128,
            });
        return scene;
    }

    /// <summary>A few rows a page, so every view spills into others and batches split: the picture is the one drawn
    /// from a single page, instanced or one draw at a time.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task casters_split_over_pages_cast_the_same_shadows(bool instancing)
    {
        IReadbackRenderer backend;
        try { backend = TestBackend.CreateHeadless(Size, Size); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter available: {error.Message}");
            return;
        }
        using var lifetime = backend;
        (byte[] Pixels, int Pages) Render(int pageLimit, bool shadows = true)
        {
            using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            var feature = pbr.Pipeline.Find<ShadowFeature>()!;
            if (pageLimit > 0) feature.PageLimitForTest = pageLimit;
            var scene = Scene(pbr, casters: 40, lights: 3, spread: 1.4f);
            scene.Instancing.Enabled = instancing;
            if (!shadows) foreach (var light in scene.Lights) light.CastsShadows = false;
            pbr.RenderFrame(scene);
            pbr.RenderFrame(scene);
            return (backend.ReadbackColor(out _, out _).ToArray(), feature.PageCountForTest);
        }

        var whole = Render(0);
        var split = Render(7);
        await Assert.That(whole.Pages).IsEqualTo(1);
        await Assert.That(split.Pages).IsGreaterThan(20);
        await Assert.That(split.Pixels.AsSpan().SequenceEqual(whole.Pixels)).IsTrue();
        await Assert.That(whole.Pixels.AsSpan().SequenceEqual(Render(0, shadows: false).Pixels)).IsFalse();
    }

    /// <summary>12,000 casters and 100 views were 1.2 million reserved instances, 160 MiB in one binding: a frame Dawn
    /// refused. No buffer the shadows make passes the limit, nor comes near it for what this frame draws.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task many_casters_and_views_reserve_what_they_draw(bool instancing)
    {
        var renderer = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(renderer, new FeatureSwitches(), Size, Size);
        var scene = Scene(pbr, casters: 12_000, lights: 16, spread: 1.4f);
        scene.Instancing.Enabled = instancing;
        pbr.RenderFrame(scene);

        await Assert.That(pbr.Pipeline.Find<ShadowFeature>()!.Views.Count).IsEqualTo(100);
        var shadow = renderer.Buffers.Values.Where(buffer => buffer.Name!.StartsWith("PbrShadow", StringComparison.Ordinal)).ToArray();
        await Assert.That(shadow.Length).IsGreaterThan(0);
        await Assert.That(shadow.Max(buffer => (long)buffer.Size)).IsLessThanOrEqualTo(32L << 20);
    }

    /// <summary>The GPU-driven casters' lists are bound whole, so the views stop where they would pass the binding; their
    /// records are reset in one dispatch, so the views stop where it would need more workgroups than a dimension has.</summary>
    [Test]
    public async Task gpu_driven_views_stop_where_their_lists_fill_a_binding_or_their_records_a_dispatch()
    {
        await Assert.That(GpuShadowCasters.MaxViews(default)).IsEqualTo(int.MaxValue);
        var gpu = default(GpuDrivenFrameData) with { ArgumentBuffer = new BufferHandle(1, 1), VisibleCapacity = 150_000 };
        var most = GpuShadowCasters.MaxViews(gpu);
        await Assert.That(most).IsEqualTo(223);
        await Assert.That((long)most * gpu.VisibleCapacity * sizeof(uint)).IsLessThanOrEqualTo(GpuShadowCasters.MaxVisibleBytes);
        await Assert.That(GpuShadowCasters.MaxViews(gpu with { VisibleCapacity = int.MaxValue })).IsEqualTo(1);

        // 600 groups, the benchmark's 200 meshes at three levels: more views than any budget. 2,000 groups: fewer.
        var few = gpu with { VisibleCapacity = 1000, GroupCount = 600, MultiDraw = true, ShadowRuns = 4 };
        await Assert.That(GpuShadowCasters.MaxViews(few)).IsGreaterThan(FrameUniformsGpu.MaxShadowViews);
        var many = few with { GroupCount = 2000 };
        most = GpuShadowCasters.MaxViews(many);
        await Assert.That(most).IsEqualTo(2097);
        await Assert.That(((long)most * many.GroupCount + 63) / 64).IsLessThanOrEqualTo(65535L);
        await Assert.That(((long)(most + 1) * many.GroupCount + 63) / 64).IsGreaterThan(65535L);
        await Assert.That((long)most * many.GroupCount * OcclusionCullingFeature.IndirectStride).IsLessThanOrEqualTo(GpuShadowCasters.MaxVisibleBytes);
    }

    /// <summary>The draws of one pass stop the views too (#632, #627): those recorded, one a group unless a multi-draw
    /// takes a run, and the native calls the backend allows, one a run where it merges or multi-draws.</summary>
    [Test]
    public async Task gpu_driven_views_stop_where_their_draws_fill_a_pass()
    {
        // The issues' scenes: 600 groups in 4 runs, and 11,449 groups in 61.
        var stock = default(GpuDrivenFrameData) with
        {
            ArgumentBuffer = new BufferHandle(1, 1), VisibleCapacity = 37_500, GroupCount = 600, ShadowRuns = 4,
            MergedDraws = true, MaxCallsPerPass = 16_384,
        };
        await Assert.That(GpuShadowCasters.MaxViews(stock)).IsEqualTo((int)(GpuShadowCasters.MaxDraws / 600));
        await Assert.That(GpuShadowCasters.MaxViews(stock)).IsGreaterThan(ShadowFeature.DefaultViewBudget);

        var many = stock with { GroupCount = 11_449, ShadowRuns = 61 };
        await Assert.That(GpuShadowCasters.MaxViews(many)).IsEqualTo((int)(GpuShadowCasters.MaxDraws / 11_449));
        await Assert.That(GpuShadowCasters.MaxViews(many with { MultiDraw = true }, out var holds)).IsEqualTo(16_384 / 61);
        await Assert.That(holds).Contains("indirect draws");

        // A backend that neither merges nor multi-draws makes a call of every group, and one without a limit holds only the draws.
        await Assert.That(GpuShadowCasters.MaxViews(stock with { MergedDraws = false })).IsEqualTo(16_384 / 600);
        await Assert.That(GpuShadowCasters.MaxViews(stock with { MergedDraws = false, MaxCallsPerPass = int.MaxValue }))
            .IsEqualTo((int)(GpuShadowCasters.MaxDraws / 600));
        await Assert.That(GpuShadowCasters.MaxViews(stock with { GroupCount = int.MaxValue, ShadowRuns = int.MaxValue })).IsEqualTo(1);
    }
}
