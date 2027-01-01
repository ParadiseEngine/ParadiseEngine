using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Rendering.Pbr.Test.Baseline;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>The embedded environment BRDF table is the integral it stands for.</summary>
/// <remarks>PARADISE_UPDATE_GOLDEN=1 writes the file anew from the integral here; build again to embed it.</remarks>
public class EnvironmentBrdfTableTests
{
    private const int Size = EnvironmentBrdfTable.Size;

    [Test]
    public async Task the_embedded_table_is_the_integral()
    {
        var expected = Integrate();
        var actual = MemoryMarshal.Cast<byte, Half>(EnvironmentBrdfTable.Read()).ToArray();
        await Assert.That(actual.Length).IsEqualTo(expected.Length);
        // Platforms' sines and powers differ in their last bits, which can round to the next half.
        var wrong = Enumerable.Range(0, actual.Length)
            .Where(i => !(MathF.Abs((float)actual[i] - (float)expected[i]) <= 1e-5f + MathF.Abs((float)expected[i]) / 1024f)).ToArray();
        if (GoldenStore.UpdateMode && wrong.Length > 0)
        {
            File.WriteAllBytes(SourcePath(), MemoryMarshal.AsBytes(expected.AsSpan()));
            return;
        }

        await Assert.That(wrong).IsEmpty();
    }

    private static string SourcePath([CallerFilePath] string thisFile = "") => Path.Combine(
        Path.GetDirectoryName(thisFile)!, "..", "Paradise.Rendering.Pbr", "Tables", "environmentBrdf.rg16f");

    /// <summary>An exact port of Godot's integrate_dfg.glsl: GGX importance sampling with 1024 Hammersley samples and
    /// Schlick-GGX with the IBL k = roughness²/2.</summary>
    /// <remarks>Stored as (scale = ∫(1−Fc)·G_Vis, bias = ∫Fc·G_Vis), so that the shader computes specular = F0·scale +
    /// f90·bias and the multiscatter energy compensation uses scale + bias.</remarks>
    private static Half[] Integrate()
    {
        const int samples = 1024;
        var table = new Half[Size * Size * 2];
        for (var row = 0; row < Size; row++)
        {
            var roughness = (row + 0.5f) / Size;
            var alpha2 = roughness * roughness * roughness * roughness;
            var k = roughness * roughness / 2f;
            for (var col = 0; col < Size; col++)
            {
                var ndv = (col + 0.5f) / Size;
                var v = new Vector3(MathF.Sqrt(1f - ndv * ndv), 0f, ndv); // N = +Z tangent frame
                float a = 0f, b = 0f;
                for (var i = 0; i < samples; i++)
                {
                    var u1 = (float)i / samples;
                    var u2 = SceneFeature.RadicalInverse((uint)i);
                    var phi = 2f * MathF.PI * u1;
                    var cosTheta = MathF.Sqrt((1f - u2) / (1f + (alpha2 - 1f) * u2));
                    var sinTheta = MathF.Sqrt(MathF.Max(0f, 1f - cosTheta * cosTheta));
                    var h = new Vector3(MathF.Cos(phi) * sinTheta, MathF.Sin(phi) * sinTheta, cosTheta);
                    var l = 2f * Vector3.Dot(v, h) * h - v;
                    var ndl = Math.Clamp(l.Z, 0f, 1f);
                    if (ndl <= 0f) continue;
                    var ndh = Math.Clamp(h.Z, 0f, 1f);
                    var vdh = Math.Clamp(Vector3.Dot(v, h), 0f, 1f);
                    var g = (ndv / (ndv * (1f - k) + k)) * (ndl / (ndl * (1f - k) + k));
                    var gVis = g * vdh / MathF.Max(ndh * ndv, 1e-6f);
                    var fc = MathF.Pow(1f - vdh, 5f);
                    a += fc * gVis;
                    b += gVis;
                }
                a /= samples;
                b /= samples;
                table[(row * Size + col) * 2] = (Half)(b - a);
                table[(row * Size + col) * 2 + 1] = (Half)a;
            }
        }
        return table;
    }
}
