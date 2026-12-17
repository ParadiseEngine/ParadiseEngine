using System.Numerics;
using Microsoft.Extensions.Logging.Abstractions;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Trace hierarchies build on workers and reach the frame thread at one point in a frame (#540): what a
/// frame traces while they build, and a mesh released, a mesh uploaded and the renderer disposed while one runs.</summary>
public class TraceBuildTests
{
    /// <summary>Holds builds at their start until opened, and counts those that started.</summary>
    private sealed class Gate : IDisposable
    {
        private readonly ManualResetEventSlim _open = new();
        private readonly SemaphoreSlim _started = new(0);
        private int _count;

        public Func<TraceMeshBuild, bool> Holds { get; init; } = _ => true;
        public int Started => Volatile.Read(ref _count);

        public void Hold(TraceMeshBuild build)
        {
            Interlocked.Increment(ref _count);
            _started.Release();
            if (Holds(build)) _open.Wait();
        }

        /// <summary>Blocks until a build has started, which a held build then stays in.</summary>
        public void WaitForStart() => _started.Wait();

        public void Open() => _open.Set();

        public void Dispose()
        {
            _open.Set();
            _open.Dispose();
            _started.Dispose();
        }
    }

    /// <summary>A unit cube's stream with its positions scaled: a mesh of its own, with the cube's 12 triangles.</summary>
    private static (float[] Vertices, uint[] Indices) Box(Vector3 size)
    {
        var (vertices, indices) = Procedural.UnitCube();
        for (var v = 0; v < vertices.Length; v += 12)
        {
            vertices[v] *= size.X;
            vertices[v + 1] *= size.Y;
            vertices[v + 2] *= size.Z;
        }
        return (vertices, indices);
    }

    private static PbrPrimitive Upload(PbrRenderer pbr, Vector3 size)
    {
        var (vertices, indices) = Box(size);
        return pbr.UploadPrimitive(vertices, indices, pbr.Materials.AddDefaultMaterial(Vector4.One));
    }

    private static PbrScene GiScene(PbrRenderer pbr, params PbrPrimitive[] primitives)
    {
        pbr.Pipeline.Find<ProbeGiFeature>()!.Settings = new PbrGi
        {
            Enabled = true, RaysPerProbe = 8,
            Volume = new PbrProbeVolume(new Vector3(-2), new Vector3(2), 3, 3, 3),
        };
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(new Vector3(0, 1, 6), Vector3.Zero, Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 3f, 1f, 0.1f, 100f),
                Position = new Vector3(0, 1, 6),
            },
        };
        foreach (var primitive in primitives) scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([primitive]) });
        return scene;
    }

    [Test]
    public async Task a_host_that_never_traces_builds_no_hierarchy()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        using var gate = new Gate();
        pbr.TraceForTest.BeforeBuildForTest = gate.Hold;
        var scene = GiScene(pbr, Upload(pbr, Vector3.One), Upload(pbr, new Vector3(2, 1, 1)));
        pbr.Pipeline.Find<ProbeGiFeature>()!.Settings = new PbrGi();

        for (var i = 0; i < 3; i++) pbr.RenderFrame(scene);

        await Assert.That(pbr.PendingTraceHierarchies).IsEqualTo(0);
        await Assert.That(pbr.TraceForTest.BuiltMeshCount).IsEqualTo(0);
        await Assert.That(gate.Started).IsEqualTo(0);
    }

    [Test]
    public async Task the_load_time_call_has_every_mesh_traced_in_the_first_frame()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var scene = GiScene(pbr, Upload(pbr, Vector3.One), Upload(pbr, new Vector3(2, 1, 1)), Upload(pbr, new Vector3(1, 3, 1)));

        pbr.BuildTraceGeometry();
        await Assert.That(pbr.PendingTraceHierarchies).IsEqualTo(0);
        await Assert.That(pbr.TraceForTest.BuiltMeshCount).IsEqualTo(3);
        pbr.RenderFrame(scene);

        await Assert.That(pbr.TraceForTest.GiInstanceCount).IsEqualTo(3);
    }

    /// <summary>A frame traces what has joined; the probe volume is fitted to the rest already, so it does not
    /// change, and reset its history, as they join.</summary>
    [Test]
    public async Task a_frame_traces_the_meshes_that_joined_and_fits_the_volume_to_all_of_them()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        using var gate = new Gate();
        var trace = pbr.TraceForTest;
        trace.BeforeBuildForTest = gate.Hold;
        // Both join in one frame, however long the first one's copy took on a busy machine.
        trace.JoinTimeBudget = double.PositiveInfinity;
        var near = Upload(pbr, Vector3.One);
        var far = Upload(pbr, Vector3.One);
        var scene = GiScene(pbr, near, far);
        scene.Instances[1].Model = Matrix4x4.CreateTranslation(10, 0, 0);
        pbr.Pipeline.Find<ProbeGiFeature>()!.Settings = new PbrGi { Enabled = true, RaysPerProbe = 8, MaxProbes = 64 };
        var gi = pbr.Pipeline.Find<ProbeGiFeature>()!;

        pbr.RenderFrame(scene);
        await Assert.That(trace.GiInstanceCount).IsEqualTo(0);
        var volume = gi.ActiveVolume;
        await Assert.That(volume).IsNotNull();

        gate.Open();
        trace.WaitForBuildsForTest();
        pbr.RenderFrame(scene);
        // Joined, with the instance hierarchy over them building on a worker: the volume still fits them.
        await Assert.That(trace.BuiltMeshCount).IsEqualTo(2);
        await Assert.That(gi.ActiveVolume).IsEqualTo(volume);
        await Assert.That(trace.SceneBounds.Max).IsEqualTo(new Vector3(10.5f, 0.5f, 0.5f));

        trace.WaitForHierarchiesForTest();
        pbr.RenderFrame(scene);

        await Assert.That(trace.GiInstanceCount).IsEqualTo(2);
        await Assert.That(gi.ActiveVolume).IsEqualTo(volume);
        await Assert.That(trace.SceneBounds.Min).IsEqualTo(new Vector3(-0.5f));
        await Assert.That(trace.SceneBounds.Max).IsEqualTo(new Vector3(10.5f, 0.5f, 0.5f));
    }

    /// <summary>Probes relocated and classified against a partial scene keep that state once the rest joins (#540), so
    /// they start over once, in the first frame that traces all of it (#548): not while any of it is still building
    /// or waiting for its instance hierarchy, when the probes would only settle against a partial scene again, and never
    /// after the load-time call.</summary>
    [Test]
    public async Task probes_start_over_once_the_frame_traces_all_that_joined()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var early = Upload(pbr, Vector3.One);
        var late = Upload(pbr, Vector3.One);
        using var gate = new Gate { Holds = build => build.MeshId == late.TraceMesh };
        var trace = pbr.TraceForTest;
        trace.BeforeBuildForTest = gate.Hold;
        var scene = GiScene(pbr, early, late);
        scene.Instances[1].Model = Matrix4x4.CreateTranslation(1.5f, 0, 0);
        var gi = pbr.Pipeline.Find<ProbeGiFeature>()!;

        pbr.RenderFrame(scene);
        await Assert.That(SpinWait.SpinUntil(() => trace.PendingMeshCount == 1, TimeSpan.FromSeconds(30))).IsTrue();
        pbr.RenderFrame(scene);
        trace.WaitForHierarchiesForTest();
        pbr.RenderFrame(scene);
        // The early box is traced; the late one still builds.
        await Assert.That(trace.GiInstanceCount).IsEqualTo(1);
        await Assert.That(trace.GiStartOver).IsFalse();
        await Assert.That(gi.StartsOverForTest).IsEqualTo(0);

        gate.Open();
        trace.WaitForBuildsForTest();
        pbr.RenderFrame(scene);
        // Joined, but the instance hierarchy over it is still building.
        await Assert.That(trace.BuiltMeshCount).IsEqualTo(2);
        await Assert.That(trace.GiInstanceCount).IsEqualTo(1);
        await Assert.That(gi.StartsOverForTest).IsEqualTo(0);

        trace.WaitForHierarchiesForTest();
        pbr.RenderFrame(scene);
        await Assert.That(trace.GiInstanceCount).IsEqualTo(2);
        // The probes started over in this frame, as a new volume does: the volume took the start over. They owe an
        // update for each of the four frames before it, and make up one a frame from this one.
        await Assert.That(gi.StartsOverForTest).IsEqualTo(1);
        await Assert.That(gi.FramesSinceResetForTest).IsEqualTo(2);
        await Assert.That(gi.BehindForTest).IsEqualTo(3);
        await Assert.That(trace.GiStartOver).IsFalse();
        await Assert.That(gi.InvalidatedProbesForTest).IsEqualTo(0);

        pbr.RenderFrame(scene);
        await Assert.That(gi.StartsOverForTest).IsEqualTo(1);
        for (var frame = 0; frame < 2; frame++) pbr.RenderFrame(scene);
        // Caught up after as many frames as it owed: an update for each of the eight frames, as at load.
        await Assert.That(gi.BehindForTest).IsEqualTo(0);
        await Assert.That(gi.FramesSinceResetForTest).IsEqualTo(8);
        pbr.RenderFrame(scene);
        await Assert.That(gi.FramesSinceResetForTest).IsEqualTo(9);
    }

    /// <summary>An authored volume updates over an empty scene too, as while a host shows a menu; a start over owes only
    /// the frames that had GI geometry, traced or building, as the load-time path's frame count starts with its
    /// geometry (#549 review).</summary>
    [Test]
    public async Task a_start_over_owes_only_the_frames_that_had_gi_geometry()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var trace = pbr.TraceForTest;
        var late = Upload(pbr, Vector3.One);
        var scene = GiScene(pbr, Upload(pbr, Vector3.One), late);
        scene.Instances[1].Model = Matrix4x4.CreateTranslation(1.5f, 0, 0);
        var instances = scene.Instances.ToList();
        scene.Instances.Clear();
        var gi = pbr.Pipeline.Find<ProbeGiFeature>()!;
        // The uploaded meshes build from the first frame that traces, the late one held back from joining.
        var joinLate = false;
        trace.CanJoinForTest = mesh => mesh != late.TraceMesh || joinLate;

        for (var frame = 0; frame < 20; frame++) pbr.RenderFrame(scene);
        await Assert.That(gi.FramesSinceResetForTest).IsEqualTo(20);

        scene.Instances.AddRange(instances);
        var withGeometry = 0;
        for (; withGeometry < 3; withGeometry++)
        {
            pbr.RenderFrame(scene);
            trace.WaitForBuildsForTest();
            trace.WaitForHierarchiesForTest();
        }
        await Assert.That(gi.StartsOverForTest).IsEqualTo(0);
        joinLate = true;
        for (var frame = 0; frame < 10 && gi.StartsOverForTest == 0; frame++)
        {
            trace.WaitForBuildsForTest();
            pbr.RenderFrame(scene);
            withGeometry++;
            trace.WaitForHierarchiesForTest();
        }
        await Assert.That(gi.StartsOverForTest).IsEqualTo(1);

        // Owed: the frames with geometry before the start over, less the one the start over's frame made up.
        await Assert.That(gi.BehindForTest).IsEqualTo(withGeometry - 2);
        for (var frame = 0; frame < withGeometry && gi.BehindForTest > 0; frame++) pbr.RenderFrame(scene);
        await Assert.That(gi.BehindForTest).IsEqualTo(0);
        await Assert.That(gi.FramesSinceResetForTest).IsEqualTo(2 * withGeometry - 2);
    }

    /// <summary>A mesh that joins once the probes have settled against the whole scene streams into it: the probes its
    /// rays could reach are reset, the rest keep their history, and nothing starts over.</summary>
    [Test]
    public async Task a_mesh_streamed_in_after_the_scene_was_whole_resets_the_probes_its_rays_reach()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var trace = pbr.TraceForTest;
        var scene = GiScene(pbr, Upload(pbr, new Vector3(0.2f)));
        scene.Instances[0].Model = Matrix4x4.CreateTranslation(-2f, -2f, -2f);
        var gi = pbr.Pipeline.Find<ProbeGiFeature>()!;
        gi.Settings = gi.Settings with { Volume = new PbrProbeVolume(new Vector3(-2), new Vector3(1), 9, 9, 9), MaxProbes = 729 };

        pbr.BuildTraceGeometry();
        for (var i = 0; i < 3; i++) pbr.RenderFrame(scene);
        var streamed = Upload(pbr, new Vector3(0.2f));
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([streamed]), Model = Matrix4x4.CreateTranslation(6f, 6f, 6f) });
        trace.WaitForBuildsForTest();
        pbr.RenderFrame(scene);
        trace.WaitForHierarchiesForTest();
        pbr.RenderFrame(scene);

        await Assert.That(trace.GiInstanceCount).IsEqualTo(2);
        await Assert.That(gi.StartsOverForTest).IsEqualTo(0);
        // A 0.2 m box on the volume's far corner probe, with probes 1 m apart from -2 to 6: rays reach 1.5 × √3 m and
        // relocation moves a probe up to 0.45 m, so with the cell interpolation adds, every probe within 4.05 m of the
        // box on each axis, those from 2 to 6, is reset; the 9³ - 5³ others are not.
        await Assert.That(gi.InvalidatedProbesForTest).IsEqualTo(5 * 5 * 5);
        await Assert.That(gi.FramesSinceResetForTest).IsGreaterThan(3);
    }

    /// <summary>A frame with GI off when the joining ends does not lose the start over: it waits for the next frame with
    /// a probe volume (#543 review).</summary>
    [Test]
    public async Task the_start_over_waits_for_a_frame_with_a_probe_volume()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var early = Upload(pbr, Vector3.One);
        var late = Upload(pbr, Vector3.One);
        using var gate = new Gate { Holds = build => build.MeshId == late.TraceMesh };
        var trace = pbr.TraceForTest;
        trace.BeforeBuildForTest = gate.Hold;
        var scene = GiScene(pbr, early, late);
        scene.Instances[1].Model = Matrix4x4.CreateTranslation(1.5f, 0, 0);
        var gi = pbr.Pipeline.Find<ProbeGiFeature>()!;
        var settings = gi.Settings;
        // Ray-traced AO keeps the frames tracing while GI is off.
        scene.RayTracedAo = new PbrRayTracedAo { Enabled = true };

        pbr.RenderFrame(scene);
        gate.Open();
        trace.WaitForBuildsForTest();
        pbr.RenderFrame(scene);
        trace.WaitForHierarchiesForTest();
        gi.Settings = settings with { Enabled = false };
        pbr.RenderFrame(scene);
        await Assert.That(trace.GiInstanceCount).IsEqualTo(2);
        await Assert.That(trace.GiStartOver).IsTrue();
        await Assert.That(gi.StartsOverForTest).IsEqualTo(0);

        gi.Settings = settings;
        pbr.RenderFrame(scene);
        await Assert.That(gi.StartsOverForTest).IsEqualTo(1);
        await Assert.That(trace.GiStartOver).IsFalse();
    }

    /// <summary>The hierarchy traced while meshes join can still hold an instance the host removed, and the host may
    /// have released its material too: the frame traces it unlit rather than failing on the material (#543 review).</summary>
    [Test]
    public async Task a_material_released_while_a_joining_hierarchy_holds_it_does_not_fail_a_frame()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var removed = Upload(pbr, Vector3.One);
        var kept = Upload(pbr, new Vector3(1, 2, 1));
        var late = Upload(pbr, new Vector3(2, 1, 1));
        using var gate = new Gate { Holds = build => build.MeshId == late.TraceMesh };
        var trace = pbr.TraceForTest;
        trace.BeforeBuildForTest = gate.Hold;
        // The removed and the kept box join in one frame, however long the first one's copy took on a busy machine.
        trace.JoinTimeBudget = double.PositiveInfinity;
        var scene = GiScene(pbr, removed, kept, late);

        pbr.RenderFrame(scene);
        await Assert.That(SpinWait.SpinUntil(() => trace.PendingMeshCount == 1, TimeSpan.FromSeconds(30))).IsTrue();
        pbr.RenderFrame(scene);
        trace.WaitForHierarchiesForTest();
        pbr.RenderFrame(scene);
        await Assert.That(trace.GiInstanceCount).IsEqualTo(2);

        scene.Instances.RemoveAt(0);
        await Assert.That(pbr.Materials.ReleaseMaterial(removed.MaterialId)).IsTrue();
        // Still joining: the hierarchy holding the removed instance stays traced until the next one applies.
        pbr.RenderFrame(scene);
        await Assert.That(trace.GiInstanceCount).IsEqualTo(2);

        gate.Open();
        trace.WaitForBuildsForTest();
        pbr.RenderFrame(scene);
        trace.WaitForHierarchiesForTest();
        pbr.RenderFrame(scene);
        trace.WaitForHierarchiesForTest();
        pbr.RenderFrame(scene);
        await Assert.That(trace.GiInstanceCount).IsEqualTo(2);
        await Assert.That(trace.BuiltMeshCount).IsEqualTo(3);
        await Assert.That(trace.PendingHierarchyCount).IsEqualTo(0);
    }

    [Test]
    public async Task the_load_time_call_invalidates_no_probe()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var scene = GiScene(pbr, Upload(pbr, Vector3.One), Upload(pbr, new Vector3(2, 1, 1)));
        var gi = pbr.Pipeline.Find<ProbeGiFeature>()!;

        pbr.BuildTraceGeometry();
        for (var i = 0; i < 3; i++)
        {
            pbr.RenderFrame(scene);
            await Assert.That(pbr.TraceForTest.JoinedGiBounds.IsEmpty).IsTrue();
            await Assert.That(pbr.TraceForTest.GiStartOver).IsFalse();
            await Assert.That(gi.InvalidatedProbesForTest).IsEqualTo(0);
            await Assert.That(gi.StartsOverForTest).IsEqualTo(0);
        }
    }

    [Test]
    public async Task a_primitive_released_while_its_hierarchy_builds_never_joins()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        using var gate = new Gate();
        var trace = pbr.TraceForTest;
        trace.BeforeBuildForTest = gate.Hold;
        var kept = Upload(pbr, Vector3.One);
        var released = Upload(pbr, new Vector3(2, 1, 1));
        var scene = GiScene(pbr, kept, released);

        pbr.RenderFrame(scene);
        gate.WaitForStart();
        scene.Instances.RemoveAt(1);
        await Assert.That(pbr.ReleasePrimitive(released)).IsTrue();
        gate.Open();
        trace.WaitForBuildsForTest();
        pbr.RenderFrame(scene);
        trace.WaitForHierarchiesForTest();
        pbr.RenderFrame(scene);

        await Assert.That(trace.MeshCount).IsEqualTo(1);
        await Assert.That(trace.BuiltMeshCount).IsEqualTo(1);
        await Assert.That(trace.GiInstanceCount).IsEqualTo(1);
        await Assert.That(pbr.PendingTraceHierarchies).IsEqualTo(0);
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([released]) });
        await Assert.That(() => pbr.RenderFrame(scene)).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task a_primitive_uploaded_while_hierarchies_build_starts_building_and_joins()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        using var gate = new Gate();
        var trace = pbr.TraceForTest;
        trace.BeforeBuildForTest = gate.Hold;
        // Both join in one frame, however long the first one's copy took on a busy machine.
        trace.JoinTimeBudget = double.PositiveInfinity;
        var scene = GiScene(pbr, Upload(pbr, Vector3.One));

        pbr.RenderFrame(scene);
        gate.WaitForStart();
        var added = Upload(pbr, new Vector3(1, 2, 1));
        await Assert.That(pbr.PendingTraceHierarchies).IsEqualTo(2);
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([added]) });
        gate.Open();
        trace.WaitForBuildsForTest();
        pbr.RenderFrame(scene);
        trace.WaitForHierarchiesForTest();
        pbr.RenderFrame(scene);

        await Assert.That(gate.Started).IsEqualTo(2);
        await Assert.That(trace.BuiltMeshCount).IsEqualTo(2);
        await Assert.That(trace.GiInstanceCount).IsEqualTo(2);
    }

    /// <summary>A build runs on to its end after the renderer is disposed, touching nothing the renderer owned.</summary>
    [Test]
    public async Task disposing_the_renderer_while_a_hierarchy_builds_is_safe()
    {
        var backend = new ResourceTrackingRenderer();
        var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        using var gate = new Gate();
        var trace = pbr.TraceForTest;
        trace.BeforeBuildForTest = gate.Hold;
        var scene = GiScene(pbr, Upload(pbr, Vector3.One), Upload(pbr, new Vector3(2, 1, 1)));

        pbr.RenderFrame(scene);
        gate.WaitForStart();
        pbr.Dispose();
        var resources = backend.ResourceCount;
        var destroyed = backend.DestroyedBuffers.Count;
        gate.Open();
        trace.WaitForWorkersForTest();

        await Assert.That(backend.ResourceCount).IsEqualTo(resources);
        await Assert.That(backend.DestroyedBuffers.Count).IsEqualTo(destroyed);
        await Assert.That(backend.Buffers.Values.Any(buffer => buffer.Name?.StartsWith("PbrTrace", StringComparison.Ordinal) == true)).IsFalse();
        await Assert.That(trace.PendingMeshCount).IsEqualTo(0);
        await Assert.That(() => pbr.BuildTraceGeometry()).Throws<ObjectDisposedException>();
    }

    /// <summary>A frame joins finished builds up to its triangle budget, in mesh order, and traces them once the
    /// instance hierarchy rebuilt on a worker over them is applied, the frame after; what they lay out is what the
    /// load-time call lays out, byte for byte.</summary>
    [Test]
    public async Task a_frame_joins_finished_builds_within_its_budget_and_lays_them_out_as_the_load_time_call()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        using var trace = new TraceScene(backend, NullLogger.Instance);
        using var reference = new TraceScene(backend, NullLogger.Instance);
        var material = pbr.Materials.AddDefaultMaterial(Vector4.One);
        var draws = new List<FrameDraw>();
        var referenceDraws = new List<FrameDraw>();
        foreach (var size in new[] { Vector3.One, new Vector3(2, 1, 1), new Vector3(1, 3, 1) })
        {
            var (vertices, indices) = Box(size);
            var primitive = new PbrPrimitive(default, default, (uint)indices.Length, 0, 0, material, TraceMesh: trace.AddMesh(vertices, 12, indices));
            draws.Add((new PbrInstance { Mesh = new PbrMesh([primitive]) }, primitive, 0));
            var referencePrimitive = primitive with { TraceMesh = reference.AddMesh(vertices, 12, indices) };
            referenceDraws.Add((draws[^1].Instance, referencePrimitive, 0));
        }
        // One box's 12 triangles: every frame joins one mesh.
        trace.JoinTriangleBudget = 12;
        trace.StartBuilds();
        trace.WaitForBuildsForTest();
        for (var frame = 1; frame <= 3; frame++)
        {
            trace.BuildFrame(draws, pbr.Materials);
            await Assert.That(trace.BuiltMeshCount).IsEqualTo(frame);
            await Assert.That(trace.InstanceCount).IsEqualTo(frame - 1);
            trace.WaitForHierarchiesForTest();
        }
        trace.BuildFrame(draws, pbr.Materials);
        await Assert.That(trace.InstanceCount).IsEqualTo(3);
        await Assert.That(trace.PendingHierarchyCount).IsEqualTo(0);
        reference.CompleteBuilds();
        reference.BuildFrame(referenceDraws, pbr.Materials);

        await Assert.That(trace.TlasRoot).IsEqualTo(reference.TlasRoot);
        var (cubeVertices, cubeIndices) = Procedural.UnitCube();
        var lengths = new[] { (int)trace.TlasRoot * 96, cubeIndices.Length / 3 * 3 * 16, cubeVertices.Length / 12 * 3 * 32 };
        for (var slot = 0; slot < 3; slot++)
        {
            var actual = backend.BufferData[trace.Bindings()[slot].Raw.Buffer].AsSpan(0, lengths[slot]);
            var expected = backend.BufferData[reference.Bindings()[slot].Raw.Buffer].AsSpan(0, lengths[slot]);
            await Assert.That(actual.SequenceEqual(expected)).IsTrue();
        }
    }

    [Test]
    public async Task a_build_that_fails_is_reported_on_the_frame_thread_and_leaves_its_mesh_out()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        using var trace = new TraceScene(backend, NullLogger.Instance)
        {
            BeforeBuildForTest = _ => throw new InvalidOperationException("Injected build failure."),
        };
        var (vertices, indices) = Procedural.UnitCube();
        var primitive = new PbrPrimitive(default, default, (uint)indices.Length, 0, 0,
            pbr.Materials.AddDefaultMaterial(Vector4.One), TraceMesh: trace.AddMesh(vertices, 12, indices));
        var draws = new List<FrameDraw> { (new PbrInstance { Mesh = new PbrMesh([primitive]) }, primitive, 0) };
        trace.StartBuilds();
        trace.WaitForBuildsForTest();

        await Assert.That(() => trace.BuildFrame(draws, pbr.Materials)).Throws<InvalidOperationException>()
            .WithMessageContaining("Injected build failure");
        trace.BuildFrame(draws, pbr.Materials);
        await Assert.That(trace.BuiltMeshCount).IsEqualTo(1);
        await Assert.That(trace.InstanceCount).IsEqualTo(0);
    }

    /// <summary>Meshes that join out of order, over several frames, trace the image the load-time call does.</summary>
    [Test]
    [NotInParallel]
    public async Task meshes_joined_out_of_order_over_frames_trace_what_the_load_time_call_traces()
    {
        IReadbackRenderer backend;
        try
        {
            backend = TestBackend.CreateHeadless(64, 64);
        }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip(error.Message);
            return;
        }
        using var lifetime = backend;
        const int Frames = 4;

        byte[] complete;
        using (var pbr = new PbrRenderer(backend, new FeatureSwitches(), 64, 64))
        {
            var (scene, _) = AoScene(pbr);
            pbr.BuildTraceGeometry();
            for (var i = 0; i < Frames; i++) pbr.RenderFrame(scene);
            complete = (byte[])backend.ReadbackColor(out _, out _).Clone();
        }

        byte[] joined;
        using (var pbr = new PbrRenderer(backend, new FeatureSwitches(), 64, 64))
        {
            var (scene, floor) = AoScene(pbr);
            var trace = pbr.TraceForTest;
            // The floor, the first mesh uploaded, is held until the others have joined, so it is laid out last.
            using var gate = new Gate { Holds = build => build.MeshId == floor.TraceMesh };
            trace.BeforeBuildForTest = gate.Hold;
            // The wall and the post join in one frame, however long the first one's copy took on a busy machine.
            trace.JoinTimeBudget = double.PositiveInfinity;
            pbr.RenderFrame(scene);
            await Assert.That(SpinWait.SpinUntil(() => trace.PendingMeshCount == 1, TimeSpan.FromSeconds(30))).IsTrue();
            pbr.RenderFrame(scene);
            await Assert.That(trace.BuiltMeshCount).IsEqualTo(trace.MeshCount - 1);
            gate.Open();
            trace.WaitForBuildsForTest();
            pbr.RenderFrame(scene);
            await Assert.That(trace.BuiltMeshCount).IsEqualTo(trace.MeshCount);
            // The next frame applies the instance hierarchy over every mesh.
            trace.WaitForHierarchiesForTest();
            for (var i = 3; i < Frames; i++) pbr.RenderFrame(scene);
            await Assert.That(trace.InstanceCount).IsEqualTo(3);
            joined = (byte[])backend.ReadbackColor(out _, out _).Clone();
        }

        await Assert.That(joined.SequenceEqual(complete)).IsTrue();
    }

    /// <summary>A floor, a wall and a post of three meshes, lit by a flat sky through ray-traced AO alone.</summary>
    private static (PbrScene Scene, PbrPrimitive Floor) AoScene(PbrRenderer pbr)
    {
        var floor = Upload(pbr, new Vector3(6, 0.1f, 6));
        var wall = Upload(pbr, new Vector3(6, 2, 0.2f));
        var post = Upload(pbr, new Vector3(0.3f, 1.5f, 0.3f));
        var eye = new Vector3(0, 2.5f, 3.5f);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(eye, Vector3.Zero, Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 3f, 1f, 0.1f, 100f),
                Position = eye,
            },
            Ambient = new PbrAmbient { Sky = Vector3.One, Equator = Vector3.One, Ground = Vector3.One, Flat = true },
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
            RayTracedAo = new PbrRayTracedAo { Enabled = true, RaysPerPixel = 16, MaxDistance = 2f },
        };
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([floor]), Model = Matrix4x4.CreateTranslation(0, -0.05f, 0) });
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([wall]), Model = Matrix4x4.CreateTranslation(0, 1, -1) });
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([post]), Model = Matrix4x4.CreateTranslation(0.8f, 0.75f, 0.2f) });
        return (scene, floor);
    }
}
