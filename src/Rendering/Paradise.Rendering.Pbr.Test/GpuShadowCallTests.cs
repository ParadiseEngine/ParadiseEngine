using System.Numerics;
using Microsoft.Extensions.Logging;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>The indirect calls GPU-driven shadow casters make (#632, #627): their records lie by the buffers they bind,
/// a run reaches the backend with nothing between its draws, and a pass that would hold too many leaves lights out.</summary>
public class GpuShadowCallTests
{
    private const uint Size = 96;

    private sealed class Warnings : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) Messages.Add(formatter(state, exception));
        }
    }

    /// <summary>Two cubes in buffers of their own, each in three materials, so draw order goes back and forth between the
    /// buffers and a shadow view need not.</summary>
    /// <remarks>Each cube is followed by enough vertices no index names that a pool page holds only one.</remarks>
    private static PbrScene Scene(PbrRenderer pbr, int lights = 1)
    {
        var (cube, indices) = Procedural.UnitCube();
        var vertices = new float[(GeometryPool.PageVertices / 2 + 1) * 12];
        cube.CopyTo(vertices, 0);
        var materials = Enumerable.Range(0, 3).Select(i => pbr.Materials.AddDefaultMaterial(new Vector4(0.3f + i * 0.3f, 0.8f - i * 0.2f, 0.5f, 1f))).ToArray();
        var geometry = new[] { pbr.UploadPrimitive(vertices, indices, materials[0]), pbr.UploadPrimitive(vertices, indices, materials[0]) };
        var eye = new Vector3(0, 5, 7);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(eye, new Vector3(0, 0, -1), Vector3.UnitY), Position = eye,
                Projection = PbrMath.Perspective(1f, 1f, 0.1f, 40f),
            },
            Ambient = new PbrAmbient { Sky = new Vector3(0.05f), Flat = true },
            Bloom = new PbrBloom { Enabled = false },
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
            ClearColor = new ColorRgba(0, 0, 0, 1),
        };
        scene.Visibility.GpuDriven = true;
        for (var i = 0; i < 6; i++)
            scene.Instances.Add(new PbrInstance
            {
                Mesh = new PbrMesh([geometry[i % 2] with { MaterialId = materials[i / 2] }]),
                Model = Matrix4x4.CreateRotationY(i * 0.5f) * Matrix4x4.CreateScale(0.8f, 1f + i * 0.1f, 0.8f) * Matrix4x4.CreateTranslation((i % 3 - 1) * 2f, 0.5f, i / 3 * -2.5f),
            });
        scene.Instances.Add(new PbrInstance
        {
            Mesh = scene.Instances[0].Mesh, Model = Matrix4x4.CreateScale(12f, 0.2f, 12f) * Matrix4x4.CreateTranslation(0, -0.2f, 0),
        });
        for (var i = 0; i < lights; i++)
            scene.Lights.Add(new PbrLight
            {
                Type = PbrLightType.Point, Position = new Vector3(i * 0.1f, 3.5f, 1f), Range = 14f, Intensity = 20f, CastsShadows = true, ShadowResolution = 128,
            });
        return scene;
    }

    /// <param name="baseline">Without the backend's multi-draw, where each group is an indirect draw of its own.</param>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task shadow_records_lie_by_buffers_and_draw_what_the_cpu_path_draws(bool baseline)
    {
        IReadbackRenderer backend;
        try { backend = baseline ? TestBackend.CreateHeadlessBaseline(Size, Size) : TestBackend.CreateHeadless(Size, Size); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter: {error.Message}");
            return;
        }
        using var lifetime = backend;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Scene(pbr);
        for (var frame = 0; frame < 2; frame++) GpuDrivenTests.Render(backend, pbr, scene);
        var feature = pbr.Pipeline.Find<GpuDrivenFeature>()!;
        if (!feature.Active)
        {
            Skip.Test("The backend has no indirect first instance: the frame stays on the CPU path.");
            return;
        }
        var actual = backend.ReadbackColor(out _, out _).ToArray();
        var store = feature.Scene;
        await Assert.That(store.GroupCount).IsEqualTo(6);
        await Assert.That(store.ShadowRuns).IsEqualTo(2);
        await Assert.That(store.ShadowOrder.ToArray().Select(group => group.Index)).IsNotEquivalentTo(Enumerable.Range(0, 6), TUnit.Assertions.Enums.CollectionOrdering.Matching);

        var shadows = pbr.Pipeline.Find<ShadowFeature>()!;
        await Assert.That(shadows.Views.Count).IsEqualTo(6);
        var items = pbr.FrameForTest.GpuInstances.ToArray();
        await GpuDrivenTests.AssertShadowLists(backend, shadows, store, items, _ => 0).ConfigureAwait(false);

        scene.Lights[0].CastsShadows = false;
        GpuDrivenTests.Render(backend, pbr, scene);
        var unshadowed = backend.ReadbackColor(out _, out _).ToArray();
        await Assert.That(actual.Zip(unshadowed).Count(pair => Math.Abs(pair.First - pair.Second) > 16)).IsGreaterThan(200);
        scene.Lights[0].CastsShadows = true;
        scene.Visibility.GpuDriven = false;
        GpuDrivenTests.Render(backend, pbr, scene);
        GpuDrivenTests.AssertNearlySame(backend.ReadbackColor(out _, out _).ToArray(), actual);
    }

    /// <summary>What Dawn on Direct3D 12 joins into one call: draws that follow one another, their records end to end.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task a_backend_that_merges_draws_gets_each_run_with_nothing_between_its_draws(bool merges)
    {
        var backend = new ResourceTrackingRenderer { SupportsIndirectFirstInstance = true, MergesIndirectDraws = merges };
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var (vertices, indices) = Procedural.UnitCube();
        var scene = Scene(pbr);
        // Five small primitives more: one page's where geometry is pooled, five buffers where it is not.
        for (var i = 0; i < 5; i++)
            scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, scene.Instances[i].Mesh.Primitives[0].MaterialId)]) });
        pbr.RenderFrame(scene);

        var store = pbr.Pipeline.Find<GpuDrivenFeature>()!.Scene;
        var shadows = pbr.Pipeline.Find<ShadowFeature>()!;
        await Assert.That(store.GroupCount).IsEqualTo(11);
        await Assert.That(store.ShadowRuns).IsEqualTo(merges ? 2 : 7);
        var draws = 0;
        var calls = 0;
        DrawIndexedIndirectCommand? last = null;
        foreach (var command in backend.LastCommands)
        {
            if (command.Kind != RenderCommandKind.DrawIndexedIndirect || command.DrawIndexedIndirect.Buffer != shadows.GpuArgumentBuffer)
            {
                last = null;
                continue;
            }
            var draw = command.DrawIndexedIndirect;
            draws++;
            if (last is not { } previous || draw.Offset != previous.Offset + OcclusionCullingFeature.IndirectStride) calls++;
            last = draw;
        }
        await Assert.That(draws).IsEqualTo(6 * store.GroupCount);
        await Assert.That(calls).IsEqualTo(6 * store.ShadowRuns);
    }

    /// <summary>A pass that would hold more calls than the backend allows has as many views as fit; the other lights go
    /// without a shadow, each whole, and the log says why.</summary>
    [Test]
    [Arguments(false, false, 40, 6)]
    [Arguments(true, false, 40, 20)]
    [Arguments(false, true, 40, 20)]
    [Arguments(false, true, 256, 128)]
    public async Task a_pass_holds_no_more_calls_than_the_backend_allows(bool merges, bool multiDraw, int most, int limit)
    {
        var log = new Warnings();
        var backend = new ResourceTrackingRenderer
        {
            SupportsIndirectFirstInstance = true, MergesIndirectDraws = merges, SupportsMultiDrawIndirect = multiDraw, MaxIndirectCallsPerPass = most,
        };
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16, logger: log);
        var shadows = pbr.Pipeline.Find<ShadowFeature>()!;
        shadows.ShareAtlas = true;
        pbr.RenderFrame(Scene(pbr, lights: 10));

        var admitted = Math.Min(10, limit / 6);
        await Assert.That(shadows.ViewLimit).IsEqualTo(limit);
        await Assert.That(shadows.Views.Count).IsEqualTo(admitted * 6);
        await Assert.That(shadows.LightsWithoutShadow).IsEqualTo(10 - admitted);
        await Assert.That(shadows.LightsPastViewLimit).IsEqualTo(10 - admitted);
        await Assert.That(shadows.DrawCalls).IsLessThanOrEqualTo(merges ? admitted * 6 * 6 : most);
        if (admitted == 10) await Assert.That(log.Messages).IsEmpty();
        else await Assert.That(log.Messages.Single()).Contains($"would pass the frame's limit of {limit} (the indirect draws one pass of GPU-driven casters may hold)");
    }
}
