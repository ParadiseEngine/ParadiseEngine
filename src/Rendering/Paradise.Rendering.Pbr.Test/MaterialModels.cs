using System.Numerics;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>The lighting of one directional light and of a uniform environment in C#, as <c>shading.slang</c> and
/// <c>materialModels.slang</c> compute it: what the shaders' output is compared with.</summary>
internal static class MaterialModels
{
    private const float MaxGgxPeak = 4096f;

    public static Vector3 DielectricF0(float ior, float specular, Vector3 specularColor)
    {
        var r = (ior - 1f) / (ior + 1f);
        return Vector3.Min(r * r * specularColor, Vector3.One) * specular;
    }

    public static float ClearcoatWeight(float clearcoat, float ndv) =>
        clearcoat * (0.04f + 0.96f * MathF.Pow(1f - Math.Clamp(MathF.Abs(ndv), 0f, 1f), 5f));

    public static float GgxLobe(float ndl, float ndv, float ndh, float roughness)
    {
        double alpha = (double)roughness * roughness;
        var a2 = alpha * alpha;
        var d = (double)ndh * ndh * (a2 - 1) + 1;
        return (float)Math.Min(a2 / (d * d), MaxGgxPeak) * Visibility(ndl, ndv, (float)alpha);
    }

    private static float Visibility(float ndl, float ndv, float alpha) =>
        Math.Clamp(0.5f / float.Lerp(2f * ndl * ndv, ndl + ndv, alpha), 0f, 1f);

    /// <summary>The environment BRDF's scale and bias, by the integral <c>SceneFeature.BakeDfgLut</c> tabulates.</summary>
    public static Vector2 EnvironmentBrdf(float roughness, float ndv)
    {
        const int samples = 1024;
        var alpha2 = roughness * roughness * roughness * roughness;
        var k = roughness * roughness / 2f;
        var v = new Vector3(MathF.Sqrt(1f - ndv * ndv), 0f, ndv);
        float a = 0f, b = 0f;
        for (var i = 0; i < samples; i++)
        {
            var u2 = ReverseBits((uint)i) * 2.3283064365386963e-10f;
            var (sin, cos) = MathF.SinCos(MathF.Tau * i / samples);
            var cosTheta = MathF.Sqrt((1f - u2) / (1f + (alpha2 - 1f) * u2));
            var sinTheta = MathF.Sqrt(MathF.Max(0f, 1f - cosTheta * cosTheta));
            var h = new Vector3(cos * sinTheta, sin * sinTheta, cosTheta);
            var vdh = Math.Clamp(Vector3.Dot(v, h), 0f, 1f);
            var ndl = Math.Clamp(2f * Vector3.Dot(v, h) * h.Z - v.Z, 0f, 1f);
            if (ndl <= 0f) continue;
            var g = ndv / (ndv * (1f - k) + k) * (ndl / (ndl * (1f - k) + k));
            var visible = g * vdh / MathF.Max(cosTheta * ndv, 1e-6f);
            a += MathF.Pow(1f - vdh, 5f) * visible;
            b += visible;
        }
        return Vector2.Clamp(new Vector2(b - a, a) / samples, Vector2.Zero, Vector2.One);
    }

    private static uint ReverseBits(uint bits)
    {
        bits = (bits << 16) | (bits >> 16);
        bits = ((bits & 0x55555555u) << 1) | ((bits & 0xAAAAAAAAu) >> 1);
        bits = ((bits & 0x33333333u) << 2) | ((bits & 0xCCCCCCCCu) >> 2);
        bits = ((bits & 0x0F0F0F0Fu) << 4) | ((bits & 0xF0F0F0F0u) >> 4);
        return ((bits & 0x00FF00FFu) << 8) | ((bits & 0xFF00FF00u) >> 8);
    }

    /// <summary>The radiance a flat, untextured surface of <paramref name="desc"/> with normal <paramref name="n"/> sends
    /// toward <paramref name="v"/>, under one punctual directional light and an environment of
    /// <paramref name="environment"/> in every direction.</summary>
    public static Vector3 Shade(PbrMaterialDesc desc, Vector3 n, Vector3 v, PbrLight? light, float environment)
    {
        var baseColor = new Vector3(desc.BaseColorFactor.X, desc.BaseColorFactor.Y, desc.BaseColorFactor.Z);
        var metallic = desc.MetallicFactor;
        var roughness = MathF.Max(desc.RoughnessFactor, 0.04f);
        var ndv = Vector3.Dot(n, v);
        var f0 = Vector3.Lerp(new Vector3(0.04f), baseColor, metallic);
        var f90 = Math.Clamp(Vector3.Dot(f0, new Vector3(16.67f)), metallic, 1f);
        var f90Environment = Math.Clamp(50f * f0.Y, metallic, 1f);
        if (desc.Specular is not null || desc.Ior is not null)
        {
            var specular = desc.Specular ?? new PbrSpecular();
            f0 = Vector3.Lerp(DielectricF0(desc.Ior ?? 1.5f, specular.Factor, specular.ColorFactor), baseColor, metallic);
            f90 = f90Environment = float.Lerp(specular.Factor, 1f, metallic);
        }
        var ab = EnvironmentBrdf(roughness, ndv);
        var energy = Vector3.One + f0 * (1f / MathF.Max(ab.X + ab.Y, 1e-3f) - 1f);
        var diffuse = baseColor * (1f - metallic);
        var color = environment * (diffuse + energy * (f0 * ab.X + new Vector3(f90Environment * ab.Y)));

        var clearcoat = desc.Clearcoat?.Factor ?? 0f;
        var coatRoughness = MathF.Max(desc.Clearcoat?.RoughnessFactor ?? 0f, 0.04f);
        var coatAb = EnvironmentBrdf(coatRoughness, ndv);
        var coat = new Vector3(environment * MathF.Min(coatAb.X + coatAb.Y, 1f));
        if (light is not null)
        {
            var l = Vector3.Normalize(light.Direction);
            var h = Vector3.Normalize(l + v);
            var ndl = Math.Clamp(Vector3.Dot(n, l), 0f, 1f);
            var ndh = Math.Clamp(Vector3.Dot(n, h), 0f, 1f);
            var radiance = light.Color * light.Intensity * ndl;
            var alpha = roughness * roughness;
            var a2 = alpha * alpha;
            var d = ndh * ndh * (a2 - 1f) + 1f;
            var distribution = a2 / MathF.Max(MathF.PI * d * d, 0.0001f);
            var fresnel = f0 + (new Vector3(f90) - f0) * MathF.Pow(1f - Vector3.Dot(l, h), 5f);
            var lobe = distribution * Visibility(ndl, ndv, alpha) * MathF.PI * light.Specular;
            color += (diffuse + lobe * fresnel * energy) * radiance;
            coat += GgxLobe(ndl, ndv, ndh, coatRoughness) * light.Specular * radiance;
        }
        color += desc.EmissiveFactor;
        return Vector3.Lerp(color, coat, ClearcoatWeight(clearcoat, ndv));
    }
}
