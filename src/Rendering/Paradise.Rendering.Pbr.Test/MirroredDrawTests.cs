using System.Numerics;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>A draw whose model matrix mirrors (negative determinant) shows its outside, shaded with
/// outward normals, whatever its material's sidedness (#387).</summary>
public class MirroredDrawTests
{
    private const uint Size = 96;

    private static WebGpuRenderer? Backend()
    {
        try { return WebGpuRenderer.CreateHeadless(Size, Size); }
        catch (Exception ex) when (ex is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter available: {ex.Message}");
            return null;
        }
    }

    private static PbrScene Scene(PbrMesh cube, Matrix4x4 model)
    {
        var eye = new Vector3(2.5f, 2f, 4f);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                Position = eye,
                View = PbrMath.LookAt(eye, Vector3.Zero, Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 4, 1, 0.1f, 50),
            },
            Ambient = new PbrAmbient { Sky = new Vector3(0.3f, 0.35f, 0.4f), Ground = new Vector3(0.05f), Equator = new Vector3(0.15f) },
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
            Ssao = new PbrSsao { Enabled = true, Intensity = 1f },
        };
        scene.Instances.Add(new PbrInstance { Mesh = cube, Model = model });
        scene.Lights.Add(new PbrLight
        {
            Type = PbrLightType.Directional,
            Direction = Vector3.Normalize(new Vector3(0.3f, 1f, 0.6f)),
            Intensity = 3f,
        });
        return scene;
    }

    /// <remarks>A unit cube centred on the origin is its own mirror image, so mirroring its model
    /// matrix must not change a pixel. Drawn with the wrong winding, a single-sided cube shows its
    /// inner faces, and a double-sided one shades its outer faces as if seen from inside.</remarks>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task a_mirrored_cube_renders_exactly_as_the_unmirrored_one(bool doubleSided)
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var (vertices, indices) = Procedural.UnitCube();
        var material = pbr.Materials.AddMaterial(new PbrMaterialDesc
        {
            BaseColorFactor = new Vector4(0.8f, 0.5f, 0.3f, 1f),
            RoughnessFactor = 0.6f,
            DoubleSided = doubleSided,
        });
        var cube = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]);

        pbr.RenderFrame(Scene(cube, Matrix4x4.Identity));
        var plain = backend.ReadbackColor(out _, out _).ToArray();
        pbr.RenderFrame(Scene(cube, Matrix4x4.CreateScale(-1f, 1f, 1f)));
        var mirrored = backend.ReadbackColor(out _, out _).ToArray();

        var differing = Enumerable.Range(0, plain.Length).Count(i => Math.Abs(plain[i] - mirrored[i]) > 3);
        await Assert.That(differing).IsEqualTo(0);
    }
}
