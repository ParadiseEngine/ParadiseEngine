using System.Numerics;
using Paradise.Rendering.Pbr.Test.Baseline;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Frames must not read memory nothing wrote. Dawn zeroes new buffers and textures, and so does fresh memory
/// on lavapipe; the native Vulkan backend hands out whatever the memory last held, such as a destroyed buffer's
/// contents. These tests fill every new buffer, and every new half-float texture with NaN, before handing it out, and
/// require the frame to come out the same (#545).</summary>
public class UnwrittenMemoryTests
{
    private const uint Size = 96;

    // The probes' age when a render ends, counted from the first frame that traces the whole scene.
    private const int ProbeFrames = 12;

    private static IReadbackRenderer? CreateRenderer()
    {
        try
        {
            return TestBackend.CreateHeadless(Size, Size);
        }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip(error.Message);
            return null;
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task probe_gi_reads_nothing_unwritten(bool loadTimeTrace)
    {
        using var backend = CreateRenderer();
        if (backend is null) return;
        var clean = Render(backend, poison: false, loadTimeTrace);
        var poisoned = Render(backend, poison: true, loadTimeTrace);

        // Probes of different ages light the scene differently with nothing unwritten read (#576).
        foreach (var run in new[] { clean, poisoned })
        {
            await Assert.That(run.StartsOver).IsEqualTo(loadTimeTrace ? 0 : 1);
            await Assert.That(run.ProbeAge).IsEqualTo(ProbeFrames);
        }
        await Assert.That(poisoned.Frames.Count).IsEqualTo(clean.Frames.Count);
        for (var frame = 0; frame < clean.Frames.Count; frame++)
            await Assert.That(DifferingPixels(clean.Frames[frame], poisoned.Frames[frame])).IsEqualTo(0)
                .Because($"frame {frame + 1} of {clean.Frames.Count} must not depend on what new memory held");

        if (loadTimeTrace) return;
        foreach (var run in new[] { clean, poisoned })
        {
            await Assert.That(string.Join(' ', run.Joining.Select(frame => frame.Meshes))).IsEqualTo("0 1 2 3 4 5 6");
            await Assert.That(run.Joining.Select(frame => frame.MaterialCapacity).Distinct().Count()).IsGreaterThan(2)
                .Because("the merged vertex buffer must be replaced by larger ones while meshes join");
        }
    }

    private static int DifferingPixels(byte[] a, byte[] b)
    {
        var differing = 0;
        for (var i = 0; i < a.Length; i += 4)
            if (a[i] != b[i] || a[i + 1] != b[i + 1] || a[i + 2] != b[i + 2]) differing++;
        return differing;
    }

    /// <summary>One render: every frame's pixels, what had joined the trace after each joining frame, and the probes'
    /// starts over and age at its end.</summary>
    private sealed record Rendered(
        List<byte[]> Frames, List<(int Meshes, int MaterialCapacity)> Joining, int StartsOver, int ProbeAge);

    private static Rendered Render(IReadbackRenderer backend, bool poison, bool loadTimeTrace)
    {
        var renderer = new RecordingRenderer(backend) { PoisonNewBuffers = poison };
        using var pbr = new PbrRenderer(renderer, new FeatureSwitches(), Size, Size);
        var scene = Scene(pbr);
        var frames = new List<byte[]>();
        var joining = new List<(int Meshes, int MaterialCapacity)>();
        void RenderFrame()
        {
            pbr.RenderFrame(scene);
            frames.Add((byte[])backend.ReadbackColor(out _, out _).Clone());
        }

        if (loadTimeTrace) pbr.BuildTraceGeometry();
        else JoinOneMeshAFrame(pbr, scene, joining, RenderFrame);
        for (var i = 0; i < ProbeFrames; i++) RenderFrame();
        var gi = pbr.Pipeline.Find<ProbeGiFeature>()!;
        return new Rendered(frames, joining, gi.StartsOverForTest, gi.FramesSinceResetForTest);
    }

    /// <summary>Renders a frame that traces nothing, then one for each mesh as it joins; the next frame is the first to
    /// trace the whole scene, where the probes start over (#548).</summary>
    /// <remarks>Left to the workers' timing, two renders can take different numbers of frames to join, which leaves their
    /// probes at different ages (#576). Every frame waits for the workers, so the order forced here is the only one.</remarks>
    private static void JoinOneMeshAFrame(
        PbrRenderer pbr, PbrScene scene, List<(int Meshes, int MaterialCapacity)> joining, Action renderFrame)
    {
        var trace = pbr.TraceForTest;
        var allowed = new HashSet<int>();
        trace.CanJoinForTest = allowed.Contains;
        void Frame()
        {
            renderFrame();
            joining.Add((trace.BuiltMeshCount, trace.MaterialCapacityForTest));
            trace.WaitForBuildsForTest();
            trace.WaitForHierarchiesForTest();
        }

        Frame();
        foreach (var mesh in scene.Instances.Select(instance => instance.Mesh.Primitives[0].TraceMesh).Distinct().Order())
        {
            allowed.Add(mesh);
            Frame();
        }
    }

    /// <summary>A room of coloured walls under a shadowing sun and a shadowing point light, lit through the probes,
    /// with more materials than the trace's first material table holds.</summary>
    private static PbrScene Scene(PbrRenderer pbr)
    {
        var (vertices, indices) = Procedural.UnitCube();
        var colors = new[]
        {
            new Vector3(0.8f, 0.2f, 0.2f), new Vector3(0.2f, 0.2f, 0.8f), new Vector3(0.8f, 0.8f, 0.8f),
            new Vector3(0.9f, 0.6f, 0.1f), new Vector3(0.3f, 0.3f, 0.3f), new Vector3(0.6f, 0.1f, 0.7f),
        };
        var meshes = colors.Select(color => new PbrMesh([pbr.UploadPrimitive(vertices, indices,
            pbr.Materials.AddMaterial(new PbrMaterialDesc
            {
                Name = "Unwritten memory test",
                BaseColorFactor = new Vector4(color, 1),
                RoughnessFactor = 1,
            }))])).ToArray();
        var eye = new Vector3(0, 1.5f, 3.5f);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(eye, new Vector3(0, 0.5f, 0), Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 3, 1, 0.1f, 50),
                Position = eye,
            },
            Ambient = new PbrAmbient { Sky = new Vector3(0.1f), Equator = new Vector3(0.1f), Ground = new Vector3(0.1f), Flat = true },
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
        };
        void Box(int mesh, Vector3 scale, Vector3 position) => scene.Instances.Add(new PbrInstance
        {
            Mesh = meshes[mesh], Model = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateTranslation(position),
        });
        Box(2, new Vector3(6, 0.1f, 6), new Vector3(0, -0.05f, 0));
        Box(0, new Vector3(0.1f, 3, 6), new Vector3(-3, 1.5f, 0));
        Box(1, new Vector3(0.1f, 3, 6), new Vector3(3, 1.5f, 0));
        Box(3, new Vector3(6, 3, 0.1f), new Vector3(0, 1.5f, -3));
        Box(4, new Vector3(0.8f, 1.2f, 0.8f), new Vector3(-0.8f, 0.6f, -0.5f));
        Box(5, new Vector3(0.6f, 0.6f, 0.6f), new Vector3(0.9f, 0.3f, 0.4f));
        scene.Lights.Add(new PbrLight
        {
            Direction = Vector3.Normalize(new Vector3(-0.5f, 1, 0.3f)),
            Intensity = 2,
            CastsShadows = true,
        });
        scene.Lights.Add(new PbrLight
        {
            Type = PbrLightType.Point, Position = new Vector3(0.5f, 2, 1), Range = 8,
            Color = new Vector3(1, 0.9f, 0.7f), Intensity = 4, CastsShadows = true,
        });
        pbr.Pipeline.Find<ProbeGiFeature>()!.Settings = new PbrGi
        {
            Enabled = true,
            RaysPerProbe = 64,
            Hysteresis = 0.5f,
            Volume = new PbrProbeVolume(new Vector3(-2.5f, 0.25f, -2.5f), Vector3.One, 6, 3, 6),
        };
        return scene;
    }
}
