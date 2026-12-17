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

    /// <summary>A dropped frame while the probes catch up with the frames they missed (#548) made up none of them:
    /// the next frame owes as many, and runs both updates again.</summary>
    [Test]
    public async Task a_dropped_catch_up_frame_still_owes_its_update()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var scene = Scene(pbr);
        var (vertices, indices) = Procedural.UnitCube();
        var late = pbr.UploadPrimitive(vertices, indices, pbr.Materials.AddDefaultMaterial(Vector4.One));
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([late]), Model = Matrix4x4.CreateTranslation(1.5f, 0, 0) });
        var gi = EnableGi(pbr);
        var trace = pbr.TraceForTest;
        var joinLate = false;
        trace.CanJoinForTest = mesh => mesh != late.TraceMesh || joinLate;

        for (var frame = 0; frame < 3; frame++)
        {
            pbr.RenderFrame(scene);
            trace.WaitForBuildsForTest();
            trace.WaitForHierarchiesForTest();
        }
        await Assert.That(gi.StartsOverForTest).IsEqualTo(0);
        joinLate = true;
        while (gi.StartsOverForTest == 0)
        {
            pbr.RenderFrame(scene);
            trace.WaitForHierarchiesForTest();
        }
        var behind = gi.BehindForTest;
        var updates = gi.FramesSinceResetForTest;
        var atlas = gi.CurrentAtlasForTest;
        await Assert.That(behind).IsGreaterThan(1);

        backend.SubmissionsToDrop = 1;
        pbr.RenderFrame(scene);
        await Assert.That(pbr.LastPassNames).Contains("Gi.CatchUp.Trace");
        await Assert.That(gi.BehindForTest).IsEqualTo(behind);
        await Assert.That(gi.FramesSinceResetForTest).IsEqualTo(updates);
        await Assert.That(gi.CurrentAtlasForTest).IsEqualTo(atlas);

        pbr.RenderFrame(scene);
        await Assert.That(gi.BehindForTest).IsEqualTo(behind - 1);
        await Assert.That(gi.FramesSinceResetForTest).IsEqualTo(updates + 2);
        await Assert.That(gi.CurrentAtlasForTest).IsEqualTo(1 - atlas);

        // Caught up, a frame runs its own update alone again.
        while (gi.BehindForTest > 0) pbr.RenderFrame(scene);
        pbr.RenderFrame(scene);
        await Assert.That(pbr.LastPassNames).DoesNotContain("Gi.CatchUp.Trace");
        await Assert.That(pbr.LastPassNames).Contains("Gi.Trace");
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

    /// <summary>A frame that catches up selects twice (#548); rolling it back offers both selections again.</summary>
    [Test]
    public async Task a_rolled_back_frame_of_two_selections_offers_both_again()
    {
        var scheduler = new ProbeUpdateScheduler();
        scheduler.Reset(8);
        var grid = new ProbeGrid();
        int[] Selected(int count) => [.. Enumerable.Range(0, count).Select(slot => scheduler.Updates[slot].Probe)];

        var first = Selected(scheduler.Select(grid, 3, focus: null));
        var second = Selected(scheduler.Select(grid, 3, focus: null, continuesFrame: true));
        scheduler.Rollback();
        var firstAgain = Selected(scheduler.Select(grid, 3, focus: null));
        var secondAgain = Selected(scheduler.Select(grid, 3, focus: null, continuesFrame: true));

        await Assert.That(second.Intersect(first)).IsEmpty();
        await Assert.That(firstAgain).IsEquivalentTo(first, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(secondAgain).IsEquivalentTo(second, TUnit.Assertions.Enums.CollectionOrdering.Matching);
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
