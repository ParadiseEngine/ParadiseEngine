// The terms of the glTF material extensions' shading, as functions of cosines and factors alone.
// Nothing here declares or reads a binding, so a compute program can evaluate them: MaterialModelTests
// compares each with the same formula in C#. shading.slang applies them, in the programs compiled with
// PARADISE_PBR_LAYERED_MATERIAL.
#ifndef PARADISE_PBR_MATERIAL_MODELS_SLANG
#define PARADISE_PBR_MATERIAL_MODELS_SLANG

float pow5(float x)
{
    float x2 = x * x;
    return x2 * x2 * x;
}

/// KHR_materials_ior and KHR_materials_specular: a dielectric's reflectance at normal incidence.
/// An IOR of 0 gives 1, which KHR_materials_ior keeps for materials of the specular-glossiness model.
float3 dielectricF0(float ior, float specular, float3 specularColor)
{
    float r = (ior - 1.0) / (ior + 1.0);
    return min(r * r * specularColor, float3(1.0, 1.0, 1.0)) * specular;
}

/// KHR_materials_clearcoat: the share of the light the coat reflects, which the layers under it do not
/// get. The extension fixes the coat's IOR at 1.5 and takes the Fresnel term at the view angle.
float clearcoatWeight(float clearcoat, float NdotV)
{
    return clearcoat * (0.04 + 0.96 * pow5(1.0 - saturate(abs(NdotV))));
}

/// The highest a GGX distribution (times pi) goes, which one of roughness 0.125 reaches. A smoother
/// lobe under a punctual light peaks far higher, past what the fp16 HDR target holds.
static const float MaxGgxPeak = 4096.0;

/// A GGX lobe without its Fresnel term, times pi: pi * D * V, with the base layer's visibility term
/// (Hammon's).
float ggxLobe(float NdotL, float NdotV, float NdotH, float roughness)
{
    float alpha = roughness * roughness;
    float a2 = alpha * alpha;
    float d = NdotH * NdotH * (a2 - 1.0) + 1.0;
    float distribution = min(a2 / max(d * d, 1e-12), MaxGgxPeak);
    float visibility = saturate(0.5 / max(lerp(2.0 * NdotL * NdotV, NdotL + NdotV, alpha), 1e-5));
    return distribution * visibility;
}

float max3(float3 v) { return max(max(v.x, v.y), v.z); }

/// KHR_materials_anisotropy: the GGX lobe of a surface rougher along `T` than across it, without its
/// Fresnel term, times pi. The cosines of L, V and H with T and B are in their x and y, with N in z.
float ggxAnisotropicLobe(float3 L, float3 V, float3 H, float roughness, float anisotropy)
{
    float ab = roughness * roughness;
    float at = lerp(ab, 1.0, anisotropy * anisotropy);
    float a2 = at * ab;
    float3 f = float3(ab * H.x, at * H.y, a2 * H.z);
    float w2 = a2 / max(dot(f, f), 1e-12);
    float distribution = min(a2 * w2 * w2, MaxGgxPeak);
    float visibility = saturate(0.5 / max(
        L.z * length(float3(at * V.x, ab * V.y, V.z)) + V.z * length(float3(at * L.x, ab * L.y, L.z)), 1e-5));
    return distribution * visibility;
}

/// KHR_materials_anisotropy: the normal an anisotropic surface reflects its environment about, bent
/// toward the view across the direction it is rough along. `B` is the smoother direction.
float3 anisotropicBentNormal(float3 N, float3 B, float3 V, float roughness, float anisotropy)
{
    float bend = 1.0 - anisotropy * (1.0 - roughness);
    float bend2 = bend * bend;
    return normalize(lerp(cross(cross(B, V), B), N, bend2 * bend2));
}

/// KHR_materials_sheen's shadowing term, fitted by Conty and Kulla.
float sheenLambda(float NdotX, float alpha)
{
    float o = (1.0 - alpha) * (1.0 - alpha);
    float a = lerp(21.5473, 25.3245, o);
    float b = lerp(3.82987, 3.32435, o);
    float c = lerp(0.19823, 0.16801, o);
    float d = lerp(-1.97760, -1.27393, o);
    float e = lerp(-4.32054, -4.85967, o);
    bool grazing = NdotX < 0.5;
    float x = max(grazing ? NdotX : 1.0 - NdotX, 1e-6);
    float l = a / (1.0 + b * pow(x, c)) + d * x + e;
    float half = a / (1.0 + b * pow(0.5, c)) + d * 0.5 + e;
    return exp(grazing ? l : 2.0 * half - l);
}

/// KHR_materials_sheen: the "Charlie" lobe of a cloth's fibres before the sheen's color, times pi.
float sheenLobe(float NdotL, float NdotV, float NdotH, float sheenRoughness)
{
    float alpha = sheenRoughness * sheenRoughness;
    float distribution = (1.0 + 0.5 / alpha) * pow(max(1.0 - NdotH * NdotH, 1e-7), 0.5 / alpha);
    float visibility = saturate(1.0 /
        max((1.0 + sheenLambda(NdotV, alpha) + sheenLambda(NdotL, alpha)) * 4.0 * NdotV * NdotL, 1e-5));
    return distribution * visibility;
}

/// What sheenLobe reflects of uniform light, at most 1: what the layers under a white sheen lose. A fit
/// to its integral over the hemisphere, in place of KHR_materials_sheen's table, within 0.03 of it for a
/// sheen roughness of 0.07 to 1. Below 0.2 the lobe itself returns more than 1 near grazing.
float sheenAlbedo(float NdotX, float sheenRoughness)
{
    float r = sheenRoughness;
    float a = (0.1926 + (-1.1020 + 0.6678 * r) * r) / (r + 0.1024);
    float b = (-1.0538 + (0.1783 - 0.5667 * r) * r) / r;
    float c = (-7.4099 + (15.5494 - 8.7863 * r) * r) / (r + 2.1796);
    return min(exp(a + b * NdotX + c * NdotX * NdotX / (NdotX + 0.1540)), 1.0);
}

/// Belcour and Barla's spectral integral for one interference order, in linear Rec. 709.
float3 iridescentSensitivity(float opticalPath, float3 shift)
{
    float phase = 6.28318531 * opticalPath * 1e-9;
    float3 value = float3(5.4856e-13, 4.4201e-13, 5.2481e-13);
    float3 position = float3(1.6810e+06, 1.7953e+06, 2.2084e+06);
    float3 variance = float3(4.3278e+09, 9.3046e+09, 6.6121e+09);
    float3 xyz = value * sqrt(6.28318531 * variance) * cos(position * phase + shift) * exp(-phase * phase * variance);
    xyz.x += 9.7470e-14 * sqrt(6.28318531 * 4.5282e+09) * cos(2.2399e+06 * phase + shift.x) * exp(-4.5282e+09 * phase * phase);
    xyz /= 1.0685e-7;
    return float3(
        dot(xyz, float3(3.2404542, -1.5371385, -0.4985314)),
        dot(xyz, float3(-0.9692660, 1.8760108, 0.0415560)),
        dot(xyz, float3(0.0556434, -0.2040259, 1.0572252)));
}

/// KHR_materials_iridescence: the reflectance of a thin film (`filmIor`, `thickness` in nanometres) in
/// air over a base of reflectance `F0`, seen at `NdotV`. Rec. 709 cannot hold every interference
/// color, so what falls outside 0 to 1 is cut: a film returns no more than it receives.
float3 iridescentFresnel(float NdotV, float filmIor, float thickness, float3 F0)
{
    // A film thinner than the light can resolve is no film.
    float ior = lerp(1.0, filmIor, smoothstep(0.0, 0.03, thickness));
    float cos2 = 1.0 - (1.0 - NdotV * NdotV) / (ior * ior);
    if (cos2 < 0.0) return float3(1.0, 1.0, 1.0);
    float cosFilm = sqrt(cos2);

    float r0 = (ior - 1.0) / (ior + 1.0);
    float R12 = r0 * r0 + (1.0 - r0 * r0) * pow5(1.0 - NdotV);
    float T121 = 1.0 - R12;

    float3 root = sqrt(clamp(F0, 0.0, 0.9999));
    float3 baseIor = (1.0 + root) / (1.0 - root);
    float3 r1 = (baseIor - ior) / (baseIor + ior);
    float3 R1 = r1 * r1;
    float3 R23 = R1 + (1.0 - R1) * pow5(1.0 - cosFilm);

    float phi21 = ior < 1.0 ? 0.0 : 3.14159265;
    float3 phi = phi21 + float3(baseIor.x < ior ? 3.14159265 : 0.0, baseIor.y < ior ? 3.14159265 : 0.0, baseIor.z < ior ? 3.14159265 : 0.0);
    float opticalPath = 2.0 * ior * thickness * cosFilm;

    float3 R123 = clamp(R12 * R23, 1e-5, 0.9999);
    float3 r123 = sqrt(R123);
    float3 Rs = T121 * T121 * R23 / (1.0 - R123);
    float3 reflected = R12 + Rs;
    float3 Cm = (Rs - T121) * r123;
    reflected += Cm * 2.0 * iridescentSensitivity(opticalPath, phi);
    Cm *= r123;
    reflected += Cm * 2.0 * iridescentSensitivity(2.0 * opticalPath, 2.0 * phi);
    return saturate(reflected);
}

/// The normal-incidence reflectance whose Schlick curve gives `F` at `NdotV`, for the split-sum table.
float3 schlickF0(float3 F, float NdotV)
{
    float x5 = min(pow5(saturate(1.0 - NdotV)), 0.9999);
    return saturate((F - x5) / (1.0 - x5));
}

#endif // PARADISE_PBR_MATERIAL_MODELS_SLANG
