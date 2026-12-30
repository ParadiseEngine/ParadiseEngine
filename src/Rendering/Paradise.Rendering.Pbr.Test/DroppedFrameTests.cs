using System.Numerics;
using System.Runtime.CompilerServices;
using Paradise.Features;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>A frame the backend drops, as on a lost or outdated surface, never ran: state carried into the next
/// frame stays as the last submitted frame left it (#349).</summary>
public class DroppedFrameTests
{
    private static PbrScene Scene(PbrRenderer pbr)
    {
        var (vertices, indices) = Procedural.UnitCube();
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(new Vector3(0, 1, 6), Vector3.Zero, Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 3f, 1f, 0.1f, 100f),
                Position = new Vector3(0, 1, 6),
            },
        };
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, pbr.Materials.AddDefaultMaterial(Vector4.One))]) });
        return scene;
    }

    private static ProbeGiFeature EnableGi(PbrRenderer pbr)
    {
        var gi = pbr.Pipeline.Find<ProbeGiFeature>()!;
        gi.Settings = new PbrGi
        {
            Enabled = true,
            RaysPerProbe = 32,
            ProbesPerFrame = 4,
            Volume = new PbrProbeVolume(new Vector3(-2, -0.5f, -2), new Vector3(2), 3, 2, 3),
        };
        return gi;
    }

    private static FrameUniformsGpu s_layout;

    private static float TemporalSample(ResourceTrackingRenderer backend)
    {
        var buffer = backend.Buffers.Single(entry => entry.Value.Name == "PbrFrameUniforms").Key;
        var time = (int)Unsafe.ByteOffset(ref Unsafe.As<FrameUniformsGpu, byte>(ref s_layout), ref Unsafe.As<Vector4, byte>(ref s_layout.Time));
        return BitConverter.ToSingle(backend.BufferData[buffer], time + sizeof(float));
    }

    [Test]
    public async Task a_dropped_frame_does_not_advance_the_taa_sample_or_its_history()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var scene = Scene(pbr);
        scene.Taa = new PbrTaa { Enabled = true };
        var taa = pbr.Pipeline.Find<TemporalAntiAliasingFeature>()!;
        var samples = new List<float>();
        var ready = new List<bool>();
        void Frame(bool drop)
        {
            backend.SubmissionsToDrop = drop ? 1 : 0;
            pbr.RenderFrame(scene);
            samples.Add(TemporalSample(backend));
            ready.Add(taa.HistoryReady);
        }

        Frame(drop: true);
        Frame(drop: false);
        Frame(drop: false);
        Frame(drop: true);
        Frame(drop: false);

        // Each dropped frame's sample is drawn again by the next submitted frame, which has no more
        // history than the last submitted frame wrote.
        await Assert.That(samples).IsEquivalentTo(new[] { 1f, 1f, 2f, 3f, 3f }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(ready).IsEquivalentTo(new[] { false, false, true, true, true }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(taa.JitterPixels).IsEqualTo(AntiAliasingMath.Jitter(2));
    }

    [Test]
    public async Task a_dropped_frame_does_not_flip_the_gi_atlases_or_advance_their_warm_up()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var scene = Scene(pbr);
        var gi = EnableGi(pbr);
        // Every mesh traced from the first frame: one joining later starts the probes over (#548), which this test
        // is not about.
        pbr.BuildTraceGeometry();

        pbr.RenderFrame(scene);
        var atlas = gi.CurrentAtlasForTest;
        var frames = gi.FramesSinceResetForTest;

        backend.SubmissionsToDrop = 1;
        pbr.RenderFrame(scene);
        await Assert.That(gi.CurrentAtlasForTest).IsEqualTo(atlas);
        await Assert.That(gi.FramesSinceResetForTest).IsEqualTo(frames);

        pbr.RenderFrame(scene);
        await Assert.That(gi.CurrentAtlasForTest).IsEqualTo(1 - atlas);
        await Assert.That(gi.FramesSinceResetForTest).IsEqualTo(frames + 1);
    }

    /// <summary>A frame without froxels frees the grids during setup, so even when it is dropped the
    /// next froxel frame starts without history rather than blending in the fresh, empty grids.</summary>
    [Test]
    public async Task a_dropped_frame_that_freed_the_froxel_grids_leaves_no_history_behind()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var scene = Scene(pbr);
        scene.Fog = new PbrFog { Enabled = true };
        var froxels = pbr.Pipeline.Find<FroxelFogFeature>()!;
        pbr.RenderFrame(scene);
        pbr.RenderFrame(scene);
        await Assert.That(froxels.HistoryReady).IsTrue();

        foreach (var freeing in new[] { scene.Fog with { Integration = PbrFogIntegration.RayMarch }, scene.Fog with { Enabled = false } })
        {
            var froxelFog = scene.Fog;
            scene.Fog = freeing;
            backend.SubmissionsToDrop = 1;
            pbr.RenderFrame(scene);
            scene.Fog = froxelFog;
            pbr.RenderFrame(scene);
            await Assert.That(froxels.HistoryReady).IsFalse();
            pbr.RenderFrame(scene);
            await Assert.That(froxels.HistoryReady).IsTrue();
        }
    }

    [Test]
    public async Task a_frame_that_throws_before_submitting_leaves_the_gi_atlases_as_they_were()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var scene = Scene(pbr);
        var gi = EnableGi(pbr);
        // Every mesh traced from the first frame: one joining later starts the probes over (#548), which this test
        // is not about.
        pbr.BuildTraceGeometry();
        pbr.RenderFrame(scene);
        var atlas = gi.CurrentAtlasForTest;
        var failing = new FailingSetupFeature();
        pbr.Pipeline.Add(failing);

        await Assert.That(() => pbr.RenderFrame(scene)).Throws<InvalidOperationException>();

        await Assert.That(gi.CurrentAtlasForTest).IsEqualTo(atlas);
        failing.Fail = false;
        pbr.RenderFrame(scene);
        await Assert.That(gi.CurrentAtlasForTest).IsEqualTo(1 - atlas);
    }

    /// <summary>A browser holds back the frames that bind pipelines it is still building (#651): the frame that goes out
    /// at last draws what it would have drawn at once, with every effect on, on both paths, and so do the frames after it.</summary>
    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task a_frame_drawn_after_dropped_attempts_is_the_frame_drawn_at_once(bool gpuDriven)
    {
        const uint size = 96;
        IReadbackRenderer first, second;
        try
        {
            first = TestBackend.CreateHeadless(size, size);
            second = TestBackend.CreateHeadless(size, size);
        }
        catch (Exception error) when (error is WebGPU.AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No GPU adapter: {error.Message}");
            return;
        }
        using var atOnceBackend = first;
        using var droppingBackend = second;
        var dropping = new Baseline.RecordingRenderer(droppingBackend);
        using var atOnce = new EngineProgramReloadTests.Stage(new Baseline.RecordingRenderer(atOnceBackend));
        using var dropped = new EngineProgramReloadTests.Stage(dropping);

        foreach (var drops in new[] { 3, 0, 2, 0 })
        {
            atOnce.Render(gpuDriven);
            dropping.SubmissionsToDrop = drops;
            dropped.Render(gpuDriven, attempts: drops + 1);
            await Assert.That(dropped.Pbr.LastFrameSubmitted).IsTrue();

            var expected = (byte[])atOnceBackend.ReadbackColor(out _, out _).Clone();
            var actual = (byte[])droppingBackend.ReadbackColor(out _, out _).Clone();
            await Assert.That(actual.AsSpan().SequenceEqual(expected)).IsTrue();
        }
    }

    private static byte[] ProbeUpdates(ResourceTrackingRenderer backend) =>
        [.. backend.BufferData[backend.Buffers.Single(entry => entry.Value.Name == "PbrProbeUpdates").Key]];

    /// <summary>GI setup that fails after choosing its probes gives them back: the next frame updates the
    /// probes the failed frame chose, as a frame that never failed would have (#439 review).</summary>
    [Test]
    public async Task gi_setup_that_throws_after_selecting_probes_offers_them_again()
    {
        var cleanBackend = new ResourceTrackingRenderer();
        using var clean = new PbrRenderer(cleanBackend, new FeatureSwitches(), 16, 16);
        var cleanScene = Scene(clean);
        EnableGi(clean);
        // Every mesh traced from the first frame: one joining later starts the probes over (#548), and the next
        // frame's selection starts over with them.
        clean.BuildTraceGeometry();
        clean.RenderFrame(cleanScene);
        var firstSelection = ProbeUpdates(cleanBackend);
        clean.RenderFrame(cleanScene);
        var expected = ProbeUpdates(cleanBackend);

        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var scene = Scene(pbr);
        var gi = EnableGi(pbr);
        pbr.BuildTraceGeometry();
        pbr.RenderFrame(scene);
        var atlas = gi.CurrentAtlasForTest;
        backend.FailNextUpdateOf = "PbrProbeUpdates";
        await Assert.That(() => pbr.RenderFrame(scene)).Throws<InvalidOperationException>();
        pbr.RenderFrame(scene);

        await Assert.That(expected).IsNotEquivalentTo(firstSelection, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(ProbeUpdates(backend)).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(gi.CurrentAtlasForTest).IsEqualTo(1 - atlas);
    }

    /// <summary>The atlas and state passes write the next frame's history: they run even when nothing in this
    /// frame reads the GI result, or the next frame would read an atlas the culled blend never wrote.</summary>
    [Test]
    public async Task gi_atlas_work_runs_when_nothing_this_frame_reads_the_atlases()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var scene = Scene(pbr);
        EnableGi(pbr);
        pbr.Switches.Set(PbrFeatures.Scene.Id, false);
        // Every mesh traced from the first frame: one joining later starts the probes over (#548), and the frame that
        // does has nothing to carry (#587).
        pbr.BuildTraceGeometry();

        pbr.RenderFrame(scene);
        var first = pbr.LastPassNames.ToArray();
        pbr.RenderFrame(scene);
        var second = pbr.LastPassNames.ToArray();

        await Assert.That(first).Contains("Gi.Trace");
        await Assert.That(first).Contains("Gi.Blend");
        await Assert.That(first).Contains("Gi.Update");
        await Assert.That(second).Contains("Gi.Carry");
        await Assert.That(second).Contains("Gi.Blend");
    }

    /// <summary>The frame the probes start over in (#548) has no history to carry, but writes the next frame's as
    /// any other does: the frame after it carries again (#587).</summary>
    [Test]
    public async Task gi_atlas_work_runs_without_a_carry_in_the_frame_the_probes_start_over()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var scene = Scene(pbr);
        var gi = EnableGi(pbr);
        pbr.Switches.Set(PbrFeatures.Scene.Id, false);
        var trace = pbr.TraceForTest;

        // The first frame joins the mesh and the second traces it: the order a busy machine can give.
        pbr.StartTraceGeometry();
        trace.WaitForBuildsForTest();
        pbr.RenderFrame(scene);
        await Assert.That(trace.BuiltMeshCount).IsEqualTo(1);
        await Assert.That(gi.StartsOverForTest).IsEqualTo(0);

        trace.WaitForHierarchiesForTest();
        pbr.RenderFrame(scene);
        var startingOver = pbr.LastPassNames.ToArray();
        await Assert.That(gi.StartsOverForTest).IsEqualTo(1);
        await Assert.That(startingOver).DoesNotContain("Gi.Carry");
        await Assert.That(startingOver).Contains("Gi.Trace");
        await Assert.That(startingOver).Contains("Gi.Blend");
        await Assert.That(startingOver).Contains("Gi.Update");

        pbr.RenderFrame(scene);
        await Assert.That(gi.StartsOverForTest).IsEqualTo(1);
        await Assert.That(pbr.LastPassNames.ToArray()).Contains("Gi.Carry");
    }

    [Test]
    public async Task a_rolled_back_selection_is_offered_again()
    {
        var scheduler = new ProbeUpdateScheduler();
        scheduler.Reset(8);
        var grid = new ProbeGrid();
        int[] Selected(int count) => [.. Enumerable.Range(0, count).Select(slot => scheduler.Updates[slot].Probe)];

        var first = Selected(scheduler.Select(grid, 3, focus: null));
        scheduler.Rollback();
        var again = Selected(scheduler.Select(grid, 3, focus: null));
        var next = Selected(scheduler.Select(grid, 3, focus: null));

        await Assert.That(again).IsEquivalentTo(first, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(next.Intersect(first)).IsEmpty();
    }

    private sealed class FailingSetupFeature : Graph.IRenderFeature
    {
        public bool Fail { get; set; } = true;
        public FeatureDefinition Definition { get; } = new(new FeatureId("Test.FailingSetup"), EnabledByDefault: true, "Throws during setup.");
        public Graph.FrameRequirements Requires => Graph.FrameRequirements.None;
        public void Resize(uint width, uint height) { }

        public void Setup(in Graph.FrameContext frame)
        {
            if (Fail) throw new InvalidOperationException("Injected setup failure.");
        }

        public void Dispose() { }
    }
}
