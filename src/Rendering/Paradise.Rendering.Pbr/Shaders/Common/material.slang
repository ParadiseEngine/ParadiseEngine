// The material bind group (group 2), shared by the shading passes through uniforms.slang and by the
// alpha-tested depth passes, which include it alone because their groups 0 and 1 differ.
#ifndef PARADISE_PBR_MATERIAL_SLANG
#define PARADISE_PBR_MATERIAL_SLANG

#include "shaderApi.slang"

struct MaterialUniforms
{
    float4 baseColorFactor;   // glTF pbrMetallicRoughness.baseColorFactor (rgba)
    float  metallicFactor;    // glTF pbrMetallicRoughness.metallicFactor
    float  roughnessFactor;   // glTF pbrMetallicRoughness.roughnessFactor
    float  normalScale;       // glTF normalTexture.scale
    float  occlusionStrength; // glTF occlusionTexture.strength
    float4 emissiveFactor;    // glTF emissiveFactor (rgb), w: KHR_materials_transmission factor
    float4 uvOffsetScale;     // KHR_texture_transform (baseColor): xy offset, zw scale
    float4 uvRotation;        // x: rotation radians, y: alpha cutoff, z: 1 for an alpha-masked material, w unused
    // Procedural material (see procedural.slang): a noise-driven, time-animated surface
    // overriding albedo/roughness/metallic/emissive when kind >= 1. Object-space so the pattern
    // rides a rolling ball. procColorA/B tint the tintable recipes.
    float4 procColorA;        // recipe color A (rgb)
    float4 procColorB;        // recipe color B (rgb)
    float4 procParams;        // x: kind (0 = off), y: noise scale, z: flow speed, w: emissive strength
};

// Carries the shader API version into every material program's reflection.
[ShaderApi("Paradise.Rendering.Pbr", PARADISE_PBR_SHADER_API)]
[[vk::binding(0, 2)]]
ConstantBuffer<MaterialUniforms> material;

[[vk::binding(1, 2)]]
Texture2D<float4> baseColorTexture;

[[vk::binding(2, 2)]]
SamplerState baseColorSampler;

[[vk::binding(3, 2)]]
Texture2D<float4> metallicRoughnessTexture;

[[vk::binding(4, 2)]]
Texture2D<float4> normalTexture;

[[vk::binding(5, 2)]]
Texture2D<float4> occlusionTexture;

[[vk::binding(6, 2)]]
Texture2D<float4> emissiveTexture;

// Base-color UV transform: scale, rotate by (c*x+s*y, -s*x+c*y), then add the offset.
// The rotation's signs match Khronos's glTF Sample Renderer and three.js for KHR_texture_transform,
// not the extension README's GLSL sample, which read column-major turns the other way.
float2 transformBaseColorUv(float2 uv)
{
    float2 scaled = uv * material.uvOffsetScale.zw;
    float r = material.uvRotation.x;
    float c = cos(r);
    float s = sin(r);
    float2 rotated = float2(c * scaled.x + s * scaled.y, -s * scaled.x + c * scaled.y);
    return rotated + material.uvOffsetScale.xy;
}

/// Whether an alpha-masked material covers this point, given its base-color alpha.
bool materialCovers(float alpha)
{
    return material.uvRotation.z < 0.5 || alpha >= material.uvRotation.y;
}

/// The base-color alpha a depth pass tests, sampled as the shading pass samples it.
float materialCoverageAlpha(float2 texcoord)
{
    return baseColorTexture.Sample(baseColorSampler, transformBaseColorUv(texcoord)).a * material.baseColorFactor.a;
}

#endif // PARADISE_PBR_MATERIAL_SLANG
