using System.Numerics;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>The camera draws with reversed Z, so distant surfaces close together keep a stable order.</summary>
public class ReversedDepthTests
{
    private const uint Size = 64;

    /// <remarks>With a 5 cm near plane, two planes 5 cm apart at 400 m round to the same depth in a
    /// [0, 1] buffer, so the nearer one ties with the farther one drawn before it and is hidden;
    /// reversed Z keeps thousands of ulps between them.</remarks>
    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task nearly_coplanar_distant_planes_do_not_fight(bool prepass)
    {
        IReadbackRenderer backend;
        try { backend = TestBackend.CreateHeadless(Size, Size); }
        catch (Exception e) when (e is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter: {e.Message}");
            return;
        }
        using var _ = backend;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var (vertices, indices) = Procedural.UnitCube();
        PbrMesh Emissive(Vector3 color) => new([pbr.UploadPrimitive(vertices, indices, pbr.Materials.AddMaterial(new PbrMaterialDesc
        {
            BaseColorFactor = new Vector4(0f, 0f, 0f, 1f),
            RoughnessFactor = 1f,
            EmissiveFactor = color,
        }))]);
        static Matrix4x4 Slab(float distance) => Matrix4x4.CreateScale(2000f, 2000f, 0.001f) * Matrix4x4.CreateTranslation(0f, 0f, -distance);

        var scene = new PbrScene
        {
            Camera = new PbrCamera { View = Matrix4x4.Identity, Projection = PbrMath.Perspective(MathF.PI / 3f, 1f, 0.05f, 2000f) },
            Ssao = new PbrSsao { Enabled = prepass },
            Bloom = new PbrBloom { Enabled = false },
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
            ClearColor = new ColorRgba(0, 0, 0, 1),
        };
        // The farther plane is drawn first, so a depth tie keeps it in front of the nearer one.
        scene.Instances.Add(new PbrInstance { Mesh = Emissive(new Vector3(1f, 0f, 0f)), Model = Slab(400f) });
        scene.Instances.Add(new PbrInstance { Mesh = Emissive(new Vector3(0f, 1f, 0f)), Model = Slab(399.95f) });

        pbr.RenderFrame(scene);
        var pixels = backend.ReadbackColor(out var width, out var height);
        var redOffset = backend.ColorFormat is TextureFormat.Bgra8Unorm or TextureFormat.Bgra8UnormSrgb ? 2 : 0;
        var green = 0;
        var red = 0;
        for (var i = 0; i < width * height; i++)
        {
            if (pixels[i * 4 + 1] > 128) green++;
            if (pixels[i * 4 + redOffset] > 128) red++;
        }
        await Assert.That(red).IsEqualTo(0);
        await Assert.That(green).IsEqualTo((int)(width * height));
    }
}
