// The material bind group (group 2), shared by the shading passes through uniforms.slang and by the
// alpha-tested depth passes, which include it alone because their groups 0 and 1 differ.
#ifndef PARADISE_PBR_MATERIAL_SLANG
#define PARADISE_PBR_MATERIAL_SLANG

#include "shaderApi.slang"

/// A texture's KHR_texture_transform as the 2x3 matrix its offset, rotation and scale compose to, built on the
/// CPU (PbrUvTransform.ToMatrix): uv' = (dot(u.xyz, (uv, 1)), dot(v.xyz, (uv, 1))). w is unused. The identity
/// computes uv exactly, every product being by 0 or 1.
struct UvTransform
{
    float4 u;
    float4 v;
};

// MaterialUniforms.extensions: which glTF material extensions the material uses. A clear bit leaves glTF's
// defaults in that extension's fields.
static const uint MaterialClearcoat = 1u;   // KHR_materials_clearcoat
static const uint MaterialSheen = 2u;       // KHR_materials_sheen
static const uint MaterialAnisotropy = 4u;  // KHR_materials_anisotropy
static const uint MaterialSpecular = 8u;    // KHR_materials_specular
static const uint MaterialIor = 16u;        // KHR_materials_ior
static const uint MaterialIridescence = 32u; // KHR_materials_iridescence

// What a pass reads for every fragment comes first; the extensions' factors,
// which nothing shades with yet, last.
struct MaterialUniforms
{
    float4 baseColorFactor;   // glTF pbrMetallicRoughness.baseColorFactor (rgba)
    float  metallicFactor;    // glTF pbrMetallicRoughness.metallicFactor
    float  roughnessFactor;   // glTF pbrMetallicRoughness.roughnessFactor
    float  normalScale;       // glTF normalTexture.scale
    float  occlusionStrength; // glTF occlusionTexture.strength
    float3 emissiveFactor;    // glTF emissiveFactor
    float  transmissionFactor; // KHR_materials_transmission
    float  alphaCutoff;       // glTF alphaCutoff, tested where alphaMasked is set
    uint   alphaMasked;       // 1 for an alpha-masked material (glTF alphaMode MASK), 0 otherwise
    uint   extensions;        // MaterialClearcoat | MaterialSheen | ...
    float  ior;               // KHR_materials_ior, 1.5
    UvTransform baseColorUv;
    UvTransform metallicRoughnessUv;
    UvTransform normalUv;
    UvTransform occlusionUv;
    UvTransform emissiveUv;
    // Procedural material (see procedural.slang): a noise-driven, time-animated surface
    // overriding albedo/roughness/metallic/emissive when kind >= 1. Object-space so the pattern
    // rides a rolling ball. procColorA/B tint the tintable recipes.
    float4 procColorA;        // recipe color A (rgb)
    float4 procColorB;        // recipe color B (rgb)
    float4 procParams;        // x: kind (0 = off), y: noise scale, z: flow speed, w: emissive strength
    float3 sheenColorFactor;  // KHR_materials_sheen
    float  sheenRoughnessFactor;
    float3 specularColorFactor; // KHR_materials_specular
    float  specularFactor;
    float  clearcoatFactor;   // KHR_materials_clearcoat
    float  clearcoatRoughnessFactor;
    float  clearcoatNormalScale; // clearcoatNormalTexture.scale
    float  anisotropyStrength; // KHR_materials_anisotropy
    float  anisotropyRotation; // radians
    float  iridescenceFactor; // KHR_materials_iridescence
    float  iridescenceIor;
    float  iridescenceThicknessMinimum; // nanometres
    float  iridescenceThicknessMaximum; // nanometres
};

// Shader API 3 shims (SHADER_API.md): the base-color transform and the values that rode in its spare lanes,
// kept as properties of MaterialUniforms that read the named fields, so a game shader that still names them
// compiles with a warning that names the replacement. They hold no data. Shader API 4 removes them.
extension MaterialUniforms
{
    // xy offset, zw scale: the matrix's translation and its columns' lengths, so a negative (mirroring) scale is not
    // reproduced, nor, in uvRotation, the half turn it adds.
    [deprecated("shader API 3: material.uvOffsetScale is material.baseColorUv, applied by transformBaseColorUv(uv)")]
    property float4 uvOffsetScale
    {
        get
        {
            UvTransform t = this.baseColorUv;
            return float4(t.u.z, t.v.z, length(float2(t.u.x, t.v.x)), length(float2(t.u.y, t.v.y)));
        }
    }

    // x rotation in radians, y alpha cutoff, z 1 for an alpha-masked material, w 0.
    [deprecated("shader API 3: material.uvRotation is material.baseColorUv (x), material.alphaCutoff (y) and material.alphaMasked (z)")]
    property float4 uvRotation
    {
        get
        {
            UvTransform t = this.baseColorUv;
            return float4(atan2(t.u.y, t.v.y), this.alphaCutoff, this.alphaMasked != 0u ? 1.0 : 0.0, 0.0);
        }
    }
}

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

/// The texture coordinate <c>uv</c> through a texture's transform.
float2 transformUv(UvTransform transform, float2 uv)
{
    float3 homogeneous = float3(uv, 1.0);
    return float2(dot(transform.u.xyz, homogeneous), dot(transform.v.xyz, homogeneous));
}

float2 transformBaseColorUv(float2 uv) { return transformUv(material.baseColorUv, uv); }
float2 transformMetallicRoughnessUv(float2 uv) { return transformUv(material.metallicRoughnessUv, uv); }
float2 transformNormalUv(float2 uv) { return transformUv(material.normalUv, uv); }
float2 transformOcclusionUv(float2 uv) { return transformUv(material.occlusionUv, uv); }
float2 transformEmissiveUv(float2 uv) { return transformUv(material.emissiveUv, uv); }

/// Whether an alpha-masked material covers this point, given its base-color alpha.
bool materialCovers(float alpha)
{
    return material.alphaMasked == 0u || alpha >= material.alphaCutoff;
}

/// The base-color alpha a depth pass tests, sampled as the shading pass samples it.
float materialCoverageAlpha(float2 texcoord)
{
    return baseColorTexture.Sample(baseColorSampler, transformBaseColorUv(texcoord)).a * material.baseColorFactor.a;
}

// The extended material (#578): the textures of the glTF material extensions and of the material features, and the data
// that goes with them. Only a program compiled with PARADISE_PBR_EXTENDED_MATERIAL declares them, the variants
// pbrExtended.slang, pbrInstancedExtended.slang and a surface shader's <name>.extended.slang: they take the program past
// WebGPU's default 16 sampled textures a stage, so a material draws through a variant only where it needs one and the
// device allows it. A surface shader guards what reads them with #ifdef PARADISE_PBR_EXTENDED_MATERIAL and draws from
// the factors otherwise. The engine keeps group 2 from binding 32 up; a game's own bindings are 7 to 31.
#ifdef PARADISE_PBR_EXTENDED_MATERIAL

// ExtendedMaterialUniforms.textures: which of the textures below the material has. A clear bit leaves the binding white,
// or a flat normal map.
static const uint MaterialClearcoatTexture = 1u;
static const uint MaterialClearcoatNormalTexture = 2u;
static const uint MaterialSheenTexture = 4u;
static const uint MaterialAnisotropyTexture = 8u;
static const uint MaterialSpecularTexture = 16u;
static const uint MaterialIridescenceTexture = 32u;
static const uint MaterialTransmissionTexture = 64u;
static const uint MaterialDetailColorTexture = 128u;
static const uint MaterialDetailNormalTexture = 256u;
static const uint MaterialHeightTexture = 512u;

struct ExtendedMaterialUniforms
{
    UvTransform clearcoatUv;
    UvTransform clearcoatNormalUv;
    UvTransform sheenUv;
    UvTransform anisotropyUv;
    UvTransform specularUv;
    UvTransform iridescenceUv;
    UvTransform transmissionUv;
    UvTransform detailUv;       // both detail textures: their tiling
    UvTransform heightUv;
    uint  textures;             // MaterialClearcoatTexture | MaterialClearcoatNormalTexture | ...
    float detailColorStrength;  // 0 leaves the base color alone, 1 applies the detail whole
    float detailNormalStrength;
    float heightScale;          // the height map's depth, in texture-coordinate units
    uint  heightSteps;          // steps of the parallax search
    uint  triplanar;            // 1 for a material whose textures are mapped along the world's axes, 0 otherwise
    float triplanarScale;       // texture repeats a world unit
    float triplanarSharpness;   // the exponent of the blend between the three axes
};

[[vk::binding(32, 2)]]
ConstantBuffer<ExtendedMaterialUniforms> materialExtended;

// r clearcoat, g clearcoat roughness
[[vk::binding(33, 2)]]
Texture2D<float4> materialClearcoatTexture;

[[vk::binding(34, 2)]]
Texture2D<float4> materialClearcoatNormalTexture;

// rgb sheen color, a sheen roughness
[[vk::binding(35, 2)]]
Texture2D<float4> materialSheenTexture;

// rg direction in tangent space, b strength
[[vk::binding(36, 2)]]
Texture2D<float4> materialAnisotropyTexture;

// rgb specular color, a specular
[[vk::binding(37, 2)]]
Texture2D<float4> materialSpecularTexture;

// r iridescence, g thickness
[[vk::binding(38, 2)]]
Texture2D<float4> materialIridescenceTexture;

// r transmission
[[vk::binding(39, 2)]]
Texture2D<float4> materialTransmissionTexture;

[[vk::binding(40, 2)]]
Texture2D<float4> materialDetailColorTexture;

[[vk::binding(41, 2)]]
Texture2D<float4> materialDetailNormalTexture;

// r height
[[vk::binding(42, 2)]]
Texture2D<float4> materialHeightTexture;

#endif // PARADISE_PBR_EXTENDED_MATERIAL

#endif // PARADISE_PBR_MATERIAL_SLANG
