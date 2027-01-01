using System.Numerics;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Depth of field takes the samples its maximum radius needs: the 64 it always took above 4 pixels, with the same
/// picture, and fewer below, with a picture close to it.</summary>
public class DepthOfFieldSampleTests
{
    private const uint Size = 256;

    [Test]
    [Arguments(0f, 8)]
    [Arguments(1f, 8)]
    [Arguments(1.01f, 16)]
    [Arguments(2f, 16)]
    [Arguments(3f, 32)]
    [Arguments(4f, 32)]
    [Arguments(4.01f, 64)]
    [Arguments(8f, 64)]
    [Arguments(32f, 64)]
    public async Task samples_follow_the_maximum_radius(float radius, int samples)
    {
        await Assert.That(DepthOfFieldFeature.Samples(radius)).IsEqualTo(samples);
    }

    /// <summary>A lens the scene does not say how wide it blurs is the default's, and one past the limit is the limit's.</summary>
    [Test]
    [Arguments(1f, "depthOfField8Fragment")]
    [Arguments(float.NaN, "depthOfFieldFragment")]
    [Arguments(1000f, "depthOfFieldFragment")]
    [Arguments(-1f, "depthOfField8Fragment")]
    public async Task a_frame_makes_only_the_pipeline_its_radius_asks_for(float radius, string entry)
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 64, 64);
        var scene = Highlights(pbr);
        scene.DepthOfField = new PbrDepthOfField { Enabled = true, MaxRadiusPixels = radius };
        pbr.RenderFrame(scene);
        var entries = backend.Pipelines.Keys.Select(pipeline => backend.PipelineFragmentEntry[pipeline]).OfType<string>()
            .Where(name => name.StartsWith("depthOfField", StringComparison.Ordinal));
        await Assert.That(entries).IsEquivalentTo(new[] { entry });
    }

    /// <summary>Small bright spheres before and behind the focus plane, which too few samples would break into dots, against the
    /// 64 samples every radius took before. A hard case: 128 of them a few pixels across, twenty times as bright as white, on black.
    /// The bounds are shares of the picture's pixels, in percent, that differ by more than 2
    /// and by more than 8 of 255.</summary>
    [Test]
    [Arguments(1f, 2.5, 0.8)]
    [Arguments(2f, 4.0, 2.0)]
    [Arguments(4f, 9.0, 5.0)]
    [Arguments(4.01f, 0, 0)]
    [Arguments(8f, 0, 0)]
    [Arguments(16f, 0, 0)]
    [Arguments(32f, 0, 0)]
    public async Task the_picture_is_that_of_64_samples(float radius, double over2, double over8)
    {
        IReadbackRenderer backend;
        try { backend = TestBackend.CreateHeadless(Size, Size); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter available: {error.Message}");
            return;
        }
        using var lifetime = backend;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var scene = Highlights(pbr);
        byte[] Render()
        {
            pbr.RenderFrame(scene);
            return (byte[])backend.ReadbackColor(out _, out _).Clone();
        }

        var sharp = Render();
        scene.DepthOfField = new PbrDepthOfField { Enabled = true, FocusDistance = 6f, FocalLengthMm = 200f, FNumber = 0.5f, MaxRadiusPixels = radius };
        var actual = Render();
        pbr.ReloadEngineProgram("Shaders.postEffects", ShaderProgramLoader.Load(typeof(DepthOfFieldSampleTests).Assembly, "Shaders.postDepthOfFieldReference"));
        var reference = Render();

        await Assert.That(Share(sharp, reference, 2)).IsGreaterThan(5);
        if (over2 == 0) await Assert.That(actual.AsSpan().SequenceEqual(reference)).IsTrue();
        var (past2, past8) = (Share(actual, reference, 2), Share(actual, reference, 8));
        TestContext.Current?.Output.WriteLine($"{DepthOfFieldFeature.Samples(radius)} samples at {radius} px: {past2:0.00}% of the pixels differ by more than 2 of 255, {past8:0.00}% by more than 8.");
        await Assert.That(past2).IsLessThanOrEqualTo(over2);
        await Assert.That(past8).IsLessThanOrEqualTo(over8);
    }

    private static double Share(byte[] a, byte[] b, int over)
    {
        var pixels = 0;
        for (var i = 0; i < a.Length; i += 4)
            if (Math.Abs(a[i] - b[i]) > over || Math.Abs(a[i + 1] - b[i + 1]) > over || Math.Abs(a[i + 2] - b[i + 2]) > over) pixels++;
        return 100.0 * pixels / (a.Length / 4);
    }

    private static PbrScene Highlights(PbrRenderer pbr)
    {
        var eye = new Vector3(0, 1.5f, 6);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                Position = eye,
                View = PbrMath.LookAt(eye, new Vector3(0, 0.5f, 0), Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 3, 1, 0.1f, 60),
            },
            ClearColor = new ColorRgba(0.02f, 0.03f, 0.05f, 1),
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
        };
        var (vertices, indices) = Procedural.UnitCube();
        PbrMesh Cube(PbrMaterialDesc material) => new([pbr.UploadPrimitive(vertices, indices, pbr.Materials.AddMaterial(material))]);
        var grey = Cube(new PbrMaterialDesc { BaseColorFactor = new Vector4(0.5f, 0.5f, 0.5f, 1) });
        PbrMesh[] bright = [Cube(new PbrMaterialDesc { EmissiveFactor = new Vector3(20, 12, 4) }), Cube(new PbrMaterialDesc { EmissiveFactor = new Vector3(4, 12, 20) })];
        scene.Instances.Add(new PbrInstance { Mesh = grey, Model = Matrix4x4.CreateScale(40, 0.1f, 40) * Matrix4x4.CreateTranslation(0, -0.5f, -14) });
        scene.Lights.Add(new PbrLight { Direction = Vector3.Normalize(new Vector3(0.4f, 1, 0.5f)), Intensity = 0.5f });
        var random = new Random(64);
        for (var i = 0; i < 160; i++)
        {
            var depth = i % 4 == 0 ? 1f + 2f * (float)random.NextDouble() : -18f * (float)random.NextDouble();
            var size = i % 5 == 0 ? 0.4f : 0.03f;
            var spread = 6 - depth;
            scene.Instances.Add(new PbrInstance
            {
                Mesh = i % 5 == 0 ? grey : bright[i % 2],
                Model = Matrix4x4.CreateScale(size) * Matrix4x4.CreateTranslation(((float)random.NextDouble() - 0.5f) * spread, (float)random.NextDouble() * 0.5f * spread - 0.3f, depth),
            });
        }
        return scene;
    }
}
