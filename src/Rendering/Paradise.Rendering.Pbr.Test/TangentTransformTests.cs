using System.Numerics;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>A normal-mapped draw shades the same whether the GPU applies its model matrix or the
/// geometry arrives already in world space: tangents follow the model's linear part, normals its
/// inverse transpose, and a mirroring model flips the bitangent.</summary>
public class TangentTransformTests
{
    private const uint Size = 64;
    private const int Tolerance = 2;
    private static readonly uint[] s_frontFacing = [0, 1, 2, 0, 2, 3];
    private static readonly uint[] s_reversed = [0, 2, 1, 0, 3, 2];

    private static IReadbackRenderer? Backend()
    {
        try { return TestBackend.CreateHeadless(Size, Size); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter available: {error.Message}");
            return null;
        }
    }

    // A quad in the z = 0.5 plane facing +Z, with its tangent along +X and its bitangent along +Y.
    private static float[] LocalQuad() =>
    [
        -1, -1, 0.5f, 0, 0, 1, 0, 0, 1, 0, 0, 1,
         1, -1, 0.5f, 0, 0, 1, 1, 0, 1, 0, 0, 1,
         1, 1, 0.5f, 0, 0, 1, 1, 1, 1, 0, 0, 1,
        -1, 1, 0.5f, 0, 0, 1, 0, 1, 1, 0, 0, 1,
    ];

    /// <summary>The vertices a correct vertex stage would produce, baked on the CPU.</summary>
    private static float[] Bake(float[] local, Matrix4x4 model)
    {
        Matrix4x4.Invert(model, out var inverse);
        var normalMatrix = Matrix4x4.Transpose(inverse);
        var handedness = model.GetDeterminant() < 0f ? -1f : 1f;
        var baked = (float[])local.Clone();
        for (var v = 0; v < local.Length; v += 12)
        {
            var position = Vector3.Transform(new Vector3(local[v], local[v + 1], local[v + 2]), model);
            var normal = Vector3.Normalize(Vector3.TransformNormal(new Vector3(local[v + 3], local[v + 4], local[v + 5]), normalMatrix));
            var tangent = Vector3.Normalize(Vector3.TransformNormal(new Vector3(local[v + 8], local[v + 9], local[v + 10]), model));
            position.CopyTo(baked.AsSpan(v, 3));
            normal.CopyTo(baked.AsSpan(v + 3, 3));
            tangent.CopyTo(baked.AsSpan(v + 8, 3));
            baked[v + 11] = local[v + 11] * handedness;
        }
        return baked;
    }

    private static byte[] Render(IReadbackRenderer backend, float[] vertices, uint[] indices, Matrix4x4 model)
    {
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        // Tilted 41 degrees off the surface normal, toward both tangent and bitangent, so the shaded
        // value depends on where the tangent frame points and on its handedness.
        var normalMap = TexturePayloads.Pixel(TextureFormat.Rgba8Unorm, 200, 170, 255);
        var material = pbr.Materials.AddMaterial(
            new PbrMaterialDesc { RoughnessFactor = 1f },
            new PbrMaterialTextures { Normal = normalMap });
        var scene = new PbrScene
        {
            Camera = new PbrCamera { View = Matrix4x4.Identity, Projection = Matrix4x4.Identity, Position = Vector3.UnitZ },
            ClearColor = new ColorRgba(0f, 0f, 0f, 1f),
            Ambient = new PbrAmbient { Flat = true, Sky = new Vector3(0.05f) },
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
        };
        scene.Lights.Add(new PbrLight
        {
            Type = PbrLightType.Directional,
            Direction = Vector3.Normalize(new Vector3(0.6f, 0.6f, 0.53f)),
            Intensity = 0.5f,
        });
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]), Model = model });
        pbr.RenderFrame(scene);
        return (byte[])backend.ReadbackColor(out _, out _).Clone();
    }

    /// <summary>The largest channel difference over a block around the centre, clear of the quad's edges.</summary>
    private static int CentreDifference(byte[] a, byte[] b)
    {
        var largest = 0;
        for (var y = (int)Size / 2 - 4; y <= (int)Size / 2 + 4; y++)
        {
            for (var x = (int)Size / 2 - 4; x <= (int)Size / 2 + 4; x++)
            {
                for (var channel = 0; channel < 3; channel++)
                {
                    var index = (y * (int)Size + x) * 4 + channel;
                    largest = Math.Max(largest, Math.Abs(a[index] - b[index]));
                }
            }
        }
        return largest;
    }

    private static int CentreRed(byte[] pixels) => pixels[(int)((Size / 2 * Size + Size / 2) * 4)];

    [Test]
    public async Task tangents_follow_the_model_matrix_under_nonuniform_scale()
    {
        using var backend = Backend();
        if (backend is null) return;
        // Rotating before a nonuniform scale leaves the tangent off the scale's axes, where the
        // model matrix and its inverse transpose disagree about its direction by about 35 degrees.
        var model = Matrix4x4.CreateRotationZ(0.6f) * Matrix4x4.CreateScale(0.5f, 0.25f, 1f);

        var transformed = Render(backend, LocalQuad(), s_frontFacing, model);
        var baked = Render(backend, Bake(LocalQuad(), model), s_frontFacing, Matrix4x4.Identity);

        await Assert.That(CentreRed(baked)).IsGreaterThan(20).And.IsLessThan(250);
        await Assert.That(CentreDifference(transformed, baked)).IsLessThanOrEqualTo(Tolerance);
    }

    [Test]
    public async Task a_mirroring_model_flips_the_bitangent()
    {
        using var backend = Backend();
        if (backend is null) return;
        // A mirrored draw winds its front faces clockwise (#387), so the quad keeps its own indices.
        // Baked into world space it is reversed instead, as the cook does for mirrored nodes. Both
        // are front-facing, so only the tangent frame's handedness can tell the two renders apart.
        var model = Matrix4x4.CreateRotationZ(0.6f) * Matrix4x4.CreateScale(-0.5f, 0.25f, 1f);

        var transformed = Render(backend, LocalQuad(), s_frontFacing, model);
        var baked = Render(backend, Bake(LocalQuad(), model), s_reversed, Matrix4x4.Identity);

        await Assert.That(CentreRed(baked)).IsGreaterThan(20).And.IsLessThan(250);
        await Assert.That(CentreDifference(transformed, baked)).IsLessThanOrEqualTo(Tolerance);
    }
}
