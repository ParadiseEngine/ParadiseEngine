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

    /// <summary>KHR_materials_anisotropy's lobe times pi; x along the rough direction, y across it, z along the normal.</summary>
    public static float GgxAnisotropicLobe(Vector3 l, Vector3 v, Vector3 h, float roughness, float anisotropy)
    {
        var ab = roughness * roughness;
        var at = float.Lerp(ab, 1f, anisotropy * anisotropy);
        var d = (double)h.X * h.X / ((double)at * at) + (double)h.Y * h.Y / ((double)ab * ab) + (double)h.Z * h.Z;
        var distribution = (float)Math.Min(1 / ((double)at * ab * d * d), MaxGgxPeak);
        var masked = l.Z * new Vector3(at * v.X, ab * v.Y, v.Z).Length() + v.Z * new Vector3(at * l.X, ab * l.Y, l.Z).Length();
        return distribution * Math.Clamp(0.5f / masked, 0f, 1f);
    }

    public static Vector3 AnisotropicBentNormal(Vector3 n, Vector3 b, Vector3 v, float roughness, float anisotropy) =>
        Vector3.Normalize(Vector3.Lerp(Vector3.Cross(Vector3.Cross(b, v), b), n, MathF.Pow(1f - anisotropy * (1f - roughness), 4f)));

    private static double SheenLambda(double x, double alpha)
    {
        var o = (1 - alpha) * (1 - alpha);
        double Mix(double p, double q) => p + (q - p) * o;
        double L(double c) => Mix(21.5473, 25.3245) / (1 + Mix(3.82987, 3.32435) * Math.Pow(c, Mix(0.19823, 0.16801)))
            + Mix(-1.97760, -1.27393) * c + Mix(-4.32054, -4.85967);
        return Math.Exp(x < 0.5 ? L(x) : 2 * L(0.5) - L(Math.Max(1 - x, 1e-6)));
    }

    /// <summary>KHR_materials_sheen's lobe times pi, before the sheen's color.</summary>
    public static float SheenLobe(float ndl, float ndv, float ndh, float roughness)
    {
        var alpha = (double)roughness * roughness;
        var distribution = (2 + 1 / alpha) * Math.Pow(Math.Max(1 - (double)ndh * ndh, 1e-7), 0.5 / alpha) / 2;
        var visibility = Math.Clamp(1 / ((1 + SheenLambda(ndv, alpha) + SheenLambda(ndl, alpha)) * 4 * ndv * ndl), 0, 1);
        return (float)(distribution * visibility);
    }

    /// <summary>What <see cref="SheenLobe"/> reflects of uniform light, integrated: not the shader's fit of it.</summary>
    public static float SheenAlbedoIntegral(float ndv, float roughness)
    {
        const int steps = 256;
        var sum = 0.0;
        var sinV = MathF.Sqrt(1f - ndv * ndv);
        for (var i = 0; i < steps; i++)
        {
            // Finer toward grazing, where the lobe is: ndl = t * t.
            var t = (i + 0.5f) / steps;
            var ndl = t * t;
            var sinL = MathF.Sqrt(1f - ndl * ndl);
            for (var j = 0; j < steps; j++)
            {
                var h = Vector3.Normalize(new Vector3(sinL * MathF.Cos(MathF.PI * (j + 0.5f) / steps) + sinV, sinL * MathF.Sin(MathF.PI * (j + 0.5f) / steps), ndl + ndv));
                sum += SheenLobe(ndl, ndv, h.Z, roughness) * ndl * 2 * t;
            }
        }
        return (float)(sum * 2 / (steps * steps));
    }

    /// <summary>The shader's fit of <see cref="SheenAlbedoIntegral"/>.</summary>
    public static float SheenAlbedo(float x, float r)
    {
        var a = (0.1926f - 1.1020f * r + 0.6678f * r * r) / (r + 0.1024f);
        var b = (-1.0538f + 0.1783f * r - 0.5667f * r * r) / r;
        var c = (-7.4099f + 15.5494f * r - 8.7863f * r * r) / (r + 2.1796f);
        return MathF.Min(MathF.Exp(a + b * x + c * x * x / (x + 0.1540f)), 1f);
    }

    private static double Schlick(double f0, double cos) => f0 + (1 - f0) * Math.Pow(1 - cos, 5);

    /// <summary>KHR_materials_iridescence's Fresnel term, Belcour and Barla's integral in double precision.</summary>
    public static Vector3 IridescentFresnel(float ndv, float filmIor, float thickness, Vector3 f0)
    {
        var s = Math.Clamp(thickness / 0.03, 0, 1);
        var ior = 1 + (filmIor - 1) * s * s * (3 - 2 * s);
        var cos2 = 1 - (1 - (double)ndv * ndv) / (ior * ior);
        if (cos2 < 0) return Vector3.One;
        var cosFilm = Math.Sqrt(cos2);
        var outer = Schlick(Math.Pow((ior - 1) / (ior + 1), 2), ndv);
        var through = 1 - outer;
        var rgb = new double[3];
        double[] phases = new double[3], amplitudes = new double[3], decays = new double[3];
        for (var c = 0; c < 3; c++)
        {
            var root = Math.Sqrt(Math.Clamp(f0[c], 0, 0.9999));
            var baseIor = (1 + root) / (1 - root);
            var inner = Schlick(Math.Pow((baseIor - ior) / (baseIor + ior), 2), cosFilm);
            phases[c] = (ior < 1 ? 0 : Math.PI) + (baseIor < ior ? Math.PI : 0);
            var round = Math.Clamp(outer * inner, 1e-5, 0.9999);
            decays[c] = Math.Sqrt(round);
            var transmitted = through * through * inner / (1 - round);
            rgb[c] = outer + transmitted;
            amplitudes[c] = transmitted - through;
        }
        for (var m = 1; m <= 2; m++)
        {
            var phase = 2 * Math.PI * m * 2 * ior * thickness * cosFilm * 1e-9;
            double Gauss(double value, double position, double variance, double shift) =>
                value * Math.Sqrt(2 * Math.PI * variance) * Math.Cos(position * phase + shift) * Math.Exp(-phase * phase * variance) / 1.0685e-7;
            var x = Gauss(5.4856e-13, 1.6810e6, 4.3278e9, m * phases[0]) + Gauss(9.7470e-14, 2.2399e6, 4.5282e9, m * phases[0]);
            var y = Gauss(4.4201e-13, 1.7953e6, 9.3046e9, m * phases[1]);
            var z = Gauss(5.2481e-13, 2.2084e6, 6.6121e9, m * phases[2]);
            double[] sensitivity =
            [
                3.2404542 * x - 1.5371385 * y - 0.4985314 * z, -0.9692660 * x + 1.8760108 * y + 0.0415560 * z,
                0.0556434 * x - 0.2040259 * y + 1.0572252 * z,
            ];
            for (var c = 0; c < 3; c++)
            {
                amplitudes[c] *= decays[c];
                rgb[c] += amplitudes[c] * 2 * sensitivity[c];
            }
        }
        return Vector3.Clamp(new Vector3((float)rgb[0], (float)rgb[1], (float)rgb[2]), Vector3.Zero, Vector3.One);
    }

    private static Vector3 SchlickF0(Vector3 f, float ndv)
    {
        var x5 = MathF.Min(MathF.Pow(1f - ndv, 5f), 0.9999f);
        return Vector3.Clamp((f - new Vector3(x5)) / (1f - x5), Vector3.Zero, Vector3.One);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(float Roughness, float NdotV), Vector2> s_environmentBrdf = new();

    /// <summary>The environment BRDF's scale and bias, by the integral <see cref="EnvironmentBrdfTable"/> ships tabulated.</summary>
    public static Vector2 EnvironmentBrdf(float roughness, float ndv) =>
        s_environmentBrdf.GetOrAdd((roughness, ndv), static key => IntegrateEnvironmentBrdf(key.Roughness, key.NdotV));

    private static Vector2 IntegrateEnvironmentBrdf(float roughness, float ndv)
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

    /// <summary><c>shading.slang</c>'s <c>reflectionAlbedo</c>: what a reflection returns of uniform light, which the
    /// diffuse of a dielectric loses (#593).</summary>
    public static float ReflectionAlbedo(float f0, float f90, Vector2 ab) =>
        Math.Clamp((1f + f0 * (1f / MathF.Max(ab.X + ab.Y, 1e-3f) - 1f)) * (f0 * ab.X + f90 * ab.Y), 0f, 1f);

    private static float Max3(Vector3 v) => MathF.Max(v.X, MathF.Max(v.Y, v.Z));

    private static uint ReverseBits(uint bits)
    {
        bits = (bits << 16) | (bits >> 16);
        bits = ((bits & 0x55555555u) << 1) | ((bits & 0xAAAAAAAAu) >> 1);
        bits = ((bits & 0x33333333u) << 2) | ((bits & 0xCCCCCCCCu) >> 2);
        bits = ((bits & 0x0F0F0F0Fu) << 4) | ((bits & 0xF0F0F0F0u) >> 4);
        return ((bits & 0x00FF00FFu) << 8) | ((bits & 0xFF00FF00u) >> 8);
    }

    /// <summary>The radiance a flat, untextured surface of <paramref name="desc"/> with normal <paramref name="n"/> and tangent
    /// <paramref name="t"/> sends toward <paramref name="v"/>, under one punctual directional light and an environment of
    /// <paramref name="environment"/> in every direction. <paramref name="coatNormal"/> is the clear coat's, where it is another,
    /// and <paramref name="surfaceNormal"/> the surface's own, where a normal map leans <paramref name="n"/> from it.</summary>
    public static Vector3 Shade(PbrMaterialDesc desc, Vector3 n, Vector3 t, Vector3 v, PbrLight? light, float environment, Vector3? coatNormal = null,
        Vector3? surfaceNormal = null)
    {
        var cn = coatNormal ?? n;
        var coatNdv = Vector3.Dot(cn, v);
        var baseColor = new Vector3(desc.BaseColorFactor.X, desc.BaseColorFactor.Y, desc.BaseColorFactor.Z);
        var metallic = desc.MetallicFactor;
        var roughness = MathF.Max(desc.RoughnessFactor, 0.04f);
        var ndv = Vector3.Dot(n, v);
        var f0 = Vector3.Lerp(new Vector3(0.04f), baseColor, metallic);
        var f90 = Math.Clamp(Vector3.Dot(f0, new Vector3(16.67f)), metallic, 1f);
        var f90Environment = Math.Clamp(50f * f0.Y, metallic, 1f);
        // The dielectric share's reflectance, whose reflection its diffuse pays for (#593).
        var dielectricF0 = new Vector3(0.04f);
        var dielectricF90 = 1f;
        if (desc.Specular is not null || desc.Ior is not null)
        {
            var specular = desc.Specular ?? new PbrSpecular();
            dielectricF0 = DielectricF0(desc.Ior ?? 1.5f, specular.Factor, specular.ColorFactor);
            dielectricF90 = specular.Factor;
            f0 = Vector3.Lerp(dielectricF0, baseColor, metallic);
            f90 = f90Environment = float.Lerp(specular.Factor, 1f, metallic);
        }
        var ab = EnvironmentBrdf(roughness, ndv);
        var film = desc.Iridescence is null ? Vector3.Zero
            : IridescentFresnel(ndv, desc.Iridescence.Ior, desc.Iridescence.ThicknessMaximum, f0);
        var filmStrength = desc.Iridescence?.Factor ?? 0f;
        var environmentF0 = Vector3.Lerp(f0, SchlickF0(film, ndv), filmStrength);
        // The largest channel counts. The film's change to the surface's F0 is the dielectric share's too, which reflects
        // at least what a metal share reflecting everything would leave of it (shading.slang).
        var dielectric = Max3(dielectricF0);
        if (desc.Iridescence is { Factor: > 0f })
            dielectric = Math.Clamp(MathF.Max(Max3(dielectricF0 + (environmentF0 - f0)),
                (Max3(environmentF0) - metallic) / MathF.Max(1f - metallic, 1e-3f)), 0f, 1f);
        var energy = Vector3.One + environmentF0 * (1f / MathF.Max(ab.X + ab.Y, 1e-3f) - 1f);
        // What the diffuse loses to the reflection of the surface's dielectric share (#593), both of its shares alike.
        var reflected = ReflectionAlbedo(dielectric, dielectricF90, ab);
        // KHR_materials_diffuse_transmission: the factor's share of the diffuse light crosses the surface, tinted, and the rest
        // is reflected. A uniform environment lights the back as it lights the front.
        var transmission = Math.Clamp(desc.DiffuseTransmission?.Factor ?? 0f, 0f, 1f);
        var diffuse = baseColor * ((1f - metallic) * (1f - transmission));
        var crossing = Vector3.Clamp(desc.DiffuseTransmission?.ColorFactor ?? Vector3.One, Vector3.Zero, Vector3.One)
            * ((1f - metallic) * transmission);
        var color = environment * ((diffuse + crossing) * (1f - reflected) + energy * (environmentF0 * ab.X + new Vector3(f90Environment * ab.Y)));

        var sheenColor = desc.Sheen?.ColorFactor ?? Vector3.Zero;
        var sheenRoughness = Math.Clamp(desc.Sheen?.RoughnessFactor ?? 0f, 0.07f, 1f);
        var sheenMost = MathF.Max(sheenColor.X, MathF.Max(sheenColor.Y, sheenColor.Z));
        var sheenView = 1f - sheenMost * SheenAlbedo(ndv, sheenRoughness);
        color = color * sheenView + environment * sheenColor * SheenAlbedo(ndv, sheenRoughness);

        var clearcoat = desc.Clearcoat?.Factor ?? 0f;
        var coatRoughness = MathF.Max(desc.Clearcoat?.RoughnessFactor ?? 0f, 0.04f);
        var coatAb = EnvironmentBrdf(coatRoughness, coatNdv);
        var coat = new Vector3(environment * MathF.Min(coatAb.X + coatAb.Y, 1f));
        if (light is not null)
        {
            var l = Vector3.Normalize(light.Direction);
            // A light straight behind the view has no half vector; none of the lobes that take one is lit by it.
            var h = (l + v).LengthSquared() > 1e-12f ? Vector3.Normalize(l + v) : n;
            // The light's size widens its cosines (shading.slang's sizeA).
            var size = 1f - MathF.Cos(light.Size * (MathF.PI / 180f));
            var ndl = Math.Clamp(size + Vector3.Dot(n, l), 0f, 1f);
            var ndh = Math.Clamp(size + Vector3.Dot(n, h), 0f, 1f);
            var ldh = Math.Clamp(size + Vector3.Dot(l, h), 0f, 1f);
            // Which side of a surface that lets light through the light is on is the surface's own to say, and not a normal
            // map's (shading.slang's TranslucentSideFade): each side's light is gone 1/16 of a cosine past the light's edge.
            var side = Vector3.Dot(surfaceNormal ?? n, l);
            var front = transmission > 0f ? Math.Clamp(1f + (size + side) * 16f, 0f, 1f) : 1f;
            var back = Math.Clamp(1f + (size - side) * 16f, 0f, 1f);
            var radiance = light.Color * light.Intensity * (ndl * front);
            var alpha = roughness * roughness;
            var a2 = alpha * alpha;
            var d = ndh * ndh * (a2 - 1f) + 1f;
            var distribution = a2 / MathF.Max(MathF.PI * d * d, 0.0001f);
            var fresnel = f0 + (new Vector3(f90) - f0) * MathF.Pow(1f - ldh, 5f);
            fresnel = Vector3.Lerp(fresnel, film, filmStrength);
            var lobe = distribution * Visibility(ndl, ndv, alpha) * MathF.PI * light.Specular;
            if (desc.Anisotropy is { Strength: > 0f } anisotropy)
            {
                var (sin, cos) = MathF.SinCos(anisotropy.Rotation);
                var rough = cos * t + sin * Vector3.Cross(n, t);
                var across = Vector3.Cross(n, rough);
                Vector3 Local(Vector3 d) => new(Vector3.Dot(rough, d), Vector3.Dot(across, d), Vector3.Dot(n, d));
                var lean = Local(h) with { Z = 0f };
                var half = lean.Length() < 1e-6f ? Vector3.UnitZ
                    : Vector3.Normalize(lean) * MathF.Sqrt(1f - ndh * ndh) + ndh * Vector3.UnitZ;
                lobe = float.Lerp(lobe, GgxAnisotropicLobe(Local(l) with { Z = ndl }, Local(v), half, roughness, anisotropy.Strength) * light.Specular,
                    Math.Clamp(anisotropy.Strength * 20f, 0f, 1f));
            }
            var sheen = sheenMost == 0f || ndl == 0f ? Vector3.Zero
                : sheenColor * SheenLobe(ndl, ndv, ndh, sheenRoughness) * light.Specular;
            var scale = MathF.Min(sheenView, 1f - sheenMost * SheenAlbedo(ndl, sheenRoughness));
            var kept = 1f - reflected * Math.Clamp(light.Specular, 0f, 1f);
            color += ((diffuse * kept + lobe * fresnel * energy) * scale + sheen) * radiance;
            // What crosses is the diffuse lobe about the flipped normal, and leaves through the sheen on the view's side.
            color += crossing * (kept * sheenView) * light.Color * light.Intensity * (Math.Clamp(size - Vector3.Dot(n, l), 0f, 1f) * back);
            var coatNdl = Math.Clamp(size + Vector3.Dot(cn, l), 0f, 1f);
            var coatNdh = Math.Clamp(size + Vector3.Dot(cn, h), 0f, 1f);
            coat += GgxLobe(coatNdl, coatNdv, coatNdh, coatRoughness) * light.Specular * light.Color * light.Intensity * (coatNdl * front);
        }
        color += desc.EmissiveFactor;
        return Vector3.Lerp(color, coat, ClearcoatWeight(clearcoat, coatNdv));
    }
}
