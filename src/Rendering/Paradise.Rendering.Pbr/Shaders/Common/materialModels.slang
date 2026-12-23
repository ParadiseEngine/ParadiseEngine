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

#endif // PARADISE_PBR_MATERIAL_MODELS_SLANG
