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
        var differing = 0;
        for (var i = 0; i < clean.Length; i += 4)
            if (clean[i] != poisoned[i] || clean[i + 1] != poisoned[i + 1] || clean[i + 2] != poisoned[i + 2]) differing++;
        await Assert.That(differing).IsEqualTo(0);
    }

    private static byte[] Render(IReadbackRenderer backend, bool poison, bool loadTimeTrace)
    {
        var renderer = new RecordingRenderer(backend) { PoisonNewBuffers = poison };
        using var pbr = new PbrRenderer(renderer, new FeatureSwitches(), Size, Size);
        var scene = Scene(pbr);
        if (loadTimeTrace) pbr.BuildTraceGeometry();
        // The budgeted join traces what joined; these frames let every mesh join and the probes settle either way.
        for (var i = 0; i < 12; i++) pbr.RenderFrame(scene);
        return (byte[])backend.ReadbackColor(out _, out _).Clone();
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
