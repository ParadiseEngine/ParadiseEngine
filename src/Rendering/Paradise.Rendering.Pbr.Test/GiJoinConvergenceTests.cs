using System.Numerics;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Probe GI over meshes that join over the first frames converges to what the load-time path gives (#548):
/// nothing the probes settle into while the scene is partial outlives the joining, whatever order the meshes join
/// in.</summary>
public class GiJoinConvergenceTests
{
    private const int Size = 96;
    private const int Boxes = 160;

    // Frames after the probes start over against the whole scene: past the hysteresis warm-up, long enough for
    // relocation and classification to settle.
    private const int SettledFrames = 90;

    /// <summary>The order meshes join in: each frame lets the next batch of mesh ids join, after a few frames that
    /// join none. A budget updates that many probes a frame, all of them when 0.</summary>
    public sealed record JoinOrder(string Name, int LeadFrames, int Batch, bool Descending, bool GroundLast, int Budget = 0);

    public static IEnumerable<Func<JoinOrder>> Orders()
    {
        yield return () => new JoinOrder("ascending, a batch a frame", LeadFrames: 1, Batch: 16, Descending: false, GroundLast: false);
        yield return () => new JoinOrder("descending, the ground last", LeadFrames: 3, Batch: 24, Descending: true, GroundLast: true);
        yield return () => new JoinOrder("one mesh a frame, the ground last", LeadFrames: 2, Batch: 1, Descending: false, GroundLast: true);
        yield return () => new JoinOrder("ascending, a probe budget a frame", LeadFrames: 1, Batch: 12, Descending: false, GroundLast: false, Budget: 96);
    }

    [Test]
    [NotInParallel]
    [MethodDataSource(nameof(Orders))]
    public async Task probe_gi_over_meshes_joined_over_frames_converges_to_the_load_time_frame(JoinOrder order)
    {
        IReadbackRenderer backend;
        try
        {
            backend = TestBackend.CreateHeadless(Size, Size);
        }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip(error.Message);
            return;
        }
        using var lifetime = backend;

        // The load-time path: every hierarchy built before the first frame, so the probes start against the whole
        // scene in frame 1.
        byte[] loaded;
        using (var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size))
        {
            var (scene, _) = Field(pbr, order.Budget);
            var gi = pbr.Pipeline.Find<ProbeGiFeature>()!;
            pbr.BuildTraceGeometry();
            for (var frame = 0; frame < SettledFrames; frame++) pbr.RenderFrame(scene);
            await Assert.That(gi.FramesSinceResetForTest).IsEqualTo(SettledFrames);
            loaded = (byte[])backend.ReadbackColor(out _, out _).Clone();
        }

        // The default path, its joins forced into this order and spread over frames.
        byte[] joined;
        int age;
        using (var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size))
        {
            var (scene, ground) = Field(pbr, order.Budget);
            var gi = pbr.Pipeline.Find<ProbeGiFeature>()!;
            var trace = pbr.TraceForTest;
            var allowed = new HashSet<int>();
            trace.CanJoinForTest = allowed.Contains;
            var meshes = scene.Instances.Select(instance => instance.Mesh!.Primitives[0].TraceMesh).Distinct().ToList();
            meshes.Sort();
            if (order.Descending) meshes.Reverse();
            if (order.GroundLast)
            {
                meshes.Remove(ground.TraceMesh);
                meshes.Add(ground.TraceMesh);
            }

            // The first frame that traces starts the builds; every one has finished before the next, so only the
            // order forced here decides what each frame joins.
            pbr.RenderFrame(scene);
            trace.WaitForBuildsForTest();
            for (var frame = 1; frame < order.LeadFrames; frame++) pbr.RenderFrame(scene);
            var next = 0;
            var frames = 0;
            while (next < meshes.Count)
            {
                for (var i = 0; i < order.Batch && next < meshes.Count; i++) allowed.Add(meshes[next++]);
                trace.WaitForHierarchiesForTest();
                pbr.RenderFrame(scene);
                frames++;
            }
            await Assert.That(frames).IsGreaterThan(1);
            await Assert.That(trace.BuiltMeshCount).IsEqualTo(trace.MeshCount);

            // Up to the first frame that traces the whole scene, then as many frames counting it as the load-time
            // path ran from its first.
            while (trace.GiInstanceCount < scene.Instances.Count)
            {
                trace.WaitForHierarchiesForTest();
                pbr.RenderFrame(scene);
            }
            for (var frame = 1; frame < SettledFrames; frame++) pbr.RenderFrame(scene);
            await Assert.That(trace.PendingHierarchyCount).IsEqualTo(0);
            age = gi.FramesSinceResetForTest;
            joined = (byte[])backend.ReadbackColor(out _, out _).Clone();
        }

        var (differing, largest) = Compare(loaded, joined);
        await Assert.That(largest).IsEqualTo(0)
            .Because($"{order.Name}: {differing} of {Size * Size} pixels differ from the load-time frame by more than 2/255, the largest by {largest}/255");
        // The probes started over in the frame that first traced the whole scene, as the load-time path's did in its
        // first frame.
        await Assert.That(age).IsEqualTo(SettledFrames);
    }

    /// <summary>Pixels whose largest channel difference exceeds 2/255, and the largest difference.</summary>
    private static (int Differing, int Largest) Compare(byte[] a, byte[] b)
    {
        var differing = 0;
        var largest = 0;
        for (var pixel = 0; pixel < a.Length; pixel += 4)
        {
            var difference = 0;
            for (var channel = 0; channel < 3; channel++)
                difference = Math.Max(difference, Math.Abs(a[pixel + channel] - b[pixel + channel]));
            if (difference > 2) differing++;
            largest = Math.Max(largest, difference);
        }
        return (differing, largest);
    }

    /// <summary>The benchmark's kind of scene at a small scale: a ground and boxes of a mesh each, coloured so that
    /// indirect light carries their colour, under a shadowed sun, with probe GI fitted to the scene.</summary>
    private static (PbrScene Scene, PbrPrimitive Ground) Field(PbrRenderer pbr, int budget)
    {
        var random = new Random(548);
        var materials = Enumerable.Range(0, 6).Select(i => pbr.Materials.AddMaterial(new PbrMaterialDesc
        {
            Name = $"field{i}",
            BaseColorFactor = new Vector4(0.2f + 0.15f * i, 0.9f - 0.13f * i, 0.3f + (i % 3) * 0.3f, 1f),
            RoughnessFactor = 0.5f,
        })).ToArray();
        var ground = Box(pbr, new Vector3(30f, 0.5f, 30f), materials[0]);
        var eye = new Vector3(0f, 14f, 20f);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(eye, new Vector3(0f, 0f, 2f), Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 3f, 1f, 0.1f, 100f),
                Position = eye,
            },
            ClearColor = new ColorRgba(0.4f, 0.55f, 0.75f, 1f),
        };
        scene.Lights.Add(new PbrLight
        {
            Type = PbrLightType.Directional, Direction = Vector3.Normalize(new Vector3(0.4f, 1f, 0.3f)),
            Intensity = 3f, CastsShadows = true,
        });
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([ground]), Model = Matrix4x4.CreateTranslation(0f, -0.25f, 0f) });
        for (var i = 0; i < Boxes; i++)
        {
            var size = new Vector3(0.4f + 1.6f * random.NextSingle(), 0.4f + 2.5f * random.NextSingle(), 0.4f + 1.6f * random.NextSingle());
            var box = Box(pbr, size, materials[1 + i % (materials.Length - 1)]);
            scene.Instances.Add(new PbrInstance
            {
                Mesh = new PbrMesh([box]),
                Model = Matrix4x4.CreateRotationY(random.NextSingle() * MathF.Tau)
                    * Matrix4x4.CreateTranslation(random.NextSingle() * 26f - 13f, size.Y * 0.5f, random.NextSingle() * 26f - 13f),
            });
        }
        pbr.Pipeline.Find<ProbeGiFeature>()!.Settings = new PbrGi { Enabled = true, RaysPerProbe = 32, MaxProbes = 512, ProbesPerFrame = budget };
        return (scene, ground);
    }

    private static PbrPrimitive Box(PbrRenderer pbr, Vector3 size, int material)
    {
        var (vertices, indices) = Procedural.UnitCube();
        for (var v = 0; v < vertices.Length; v += 12)
        {
            vertices[v] *= size.X;
            vertices[v + 1] *= size.Y;
            vertices[v + 2] *= size.Z;
        }
        return pbr.UploadPrimitive(vertices, indices, material);
    }
}
