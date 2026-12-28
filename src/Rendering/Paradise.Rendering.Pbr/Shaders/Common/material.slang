// The material bind group (group 2), shared by the shading passes through uniforms.slang and by the
// alpha-tested depth passes, which include it alone because their groups 0 and 1 differ.
#ifndef PARADISE_PBR_MATERIAL_SLANG
#define PARADISE_PBR_MATERIAL_SLANG

#include "shaderApi.slang"

// How a shader reads its fragment's material (shader API 5, #604). A program is compiled one of two ways. Bound, the material
// is this group's block and textures, and each accessor is the binding's own name: `material`, `materialExtended` and the
// texture named. Under PARADISE_PBR_BINDLESS_MATERIAL, which the GPU-driven path draws through where the backend has
// bindless tables, the group holds every material's record and one table of textures instead, and each accessor reads the
// record the fragment's entry point selected (selectMaterialRecord). A shader that reads through them compiles both ways:
//
//     float3 tint = materialUniforms().procColorA.rgb;
//     float4 texel = materialTexture(emissiveTexture).Sample(baseColorSampler, uv);
//
// One that names `material`, `materialExtended` or a bound texture directly compiles bound only, and its materials keep
// their bind groups. Macros, so that a bound program is compiled from the tokens it was before them.
//
// A program's own parameters (shader API 6) compile both ways when it declares them with the two macros below instead of
// their bindings, and reads the block through materialParameters and a texture through materialTexture:
//
//     struct Glow { float3 tint; float gain; };
//     materialParameterBlock(8, Glow, glow);     // bound: [[vk::binding(8, 2)]] ConstantBuffer<Glow> glow;
//     materialParameterTexture(7, glowMap);      // bound: [[vk::binding(7, 2)]] Texture2D<float4> glowMap;
//     ...
//     float3 tint = materialParameters(glow).tint * materialTexture(glowMap).Sample(baseColorSampler, uv).rgb;
//
// In a record the block is the record's `parameters` and the texture one of its `parameterTextures`, by its binding. A
// record holds one block, of at most MaterialRecordParameterBytes, and textures at bindings MaterialParameterBindingStart
// to MaterialParameterBindingStart + MaterialParameterTextureCount - 1; a program with other bindings of its own keeps
// bind groups.
#ifdef PARADISE_PBR_BINDLESS_MATERIAL
#define materialUniforms() materialRecords[selectedMaterialRecord].uniforms
#define materialExtendedUniforms() materialRecords[selectedMaterialRecord].extended
#define materialTexture(texture) materialTextures[NonUniformResourceIndex(materialRecords[selectedMaterialRecord].textures.texture)]
#define materialParameters(block) materialRecords[selectedMaterialRecord].parameters
#define materialParameterBlock(slot, Type, name) namespace materialRecordScope { typealias MaterialRecordParameters = Type; }
#define materialParameterTexture(slot, name) extension MaterialTextureSlots { property uint name { get { return parameterTextures[slot - MaterialParameterBindingStart]; } } }
#else
#define materialUniforms() material
#define materialExtendedUniforms() materialExtended
#define materialTexture(texture) texture
#define materialParameters(block) block
#define materialParameterBlock(slot, Type, name) [[vk::binding(slot, 2)]] ConstantBuffer<Type> name
#define materialParameterTexture(slot, name) [[vk::binding(slot, 2)]] Texture2D<float4> name
#endif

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
static const uint MaterialDiffuseTransmission = 64u; // KHR_materials_diffuse_transmission

// What a pass reads for every fragment comes first; the extensions' factors, which only a program
// compiled with PARADISE_PBR_LAYERED_MATERIAL shades with, last.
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

#ifndef PARADISE_PBR_BINDLESS_MATERIAL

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

#else // PARADISE_PBR_BINDLESS_MATERIAL

// The sampler every material's textures are read with, bound as in a bound program.
[[vk::binding(2, 2)]]
SamplerState baseColorSampler;

#endif

/// The texture coordinate <c>uv</c> through a texture's transform.
float2 transformUv(UvTransform transform, float2 uv)
{
    float3 homogeneous = float3(uv, 1.0);
    return float2(dot(transform.u.xyz, homogeneous), dot(transform.v.xyz, homogeneous));
}

float2 transformBaseColorUv(float2 uv) { return transformUv(materialUniforms().baseColorUv, uv); }
float2 transformMetallicRoughnessUv(float2 uv) { return transformUv(materialUniforms().metallicRoughnessUv, uv); }
float2 transformNormalUv(float2 uv) { return transformUv(materialUniforms().normalUv, uv); }
float2 transformOcclusionUv(float2 uv) { return transformUv(materialUniforms().occlusionUv, uv); }
float2 transformEmissiveUv(float2 uv) { return transformUv(materialUniforms().emissiveUv, uv); }

/// Whether an alpha-masked material covers this point, given its base-color alpha.
bool materialCovers(float alpha)
{
    return materialUniforms().alphaMasked == 0u || alpha >= materialUniforms().alphaCutoff;
}

/// The base-color alpha a depth pass tests, sampled as the shading pass samples it.
float materialCoverageAlpha(float2 texcoord)
{
    return materialTexture(baseColorTexture).Sample(baseColorSampler, transformBaseColorUv(texcoord)).a * materialUniforms().baseColorFactor.a;
}

// The extended material (#578): the textures of the glTF material extensions and of the material features, and the data
// that goes with them. Only a program compiled with PARADISE_PBR_EXTENDED_MATERIAL declares them, the variants
// pbrExtended.slang, pbrInstancedExtended.slang and a surface shader's <name>.extended.slang: they take the program past
// WebGPU's default 16 sampled textures a stage, so a material draws through a variant only where it needs one and the
// device allows it. A surface shader guards what reads them with #ifdef PARADISE_PBR_EXTENDED_MATERIAL and draws from
// the factors otherwise. The engine keeps group 2 from binding 32 up; a game's own bindings are 7 to 31.
// PARADISE_PBR_COVERAGE_MATERIAL is the engine's own, for its depth program of such a material: the same block, bound
// with the height map alone (coverageMaterial.slang).
#if defined(PARADISE_PBR_EXTENDED_MATERIAL) || defined(PARADISE_PBR_COVERAGE_MATERIAL) || defined(PARADISE_PBR_BINDLESS_MATERIAL)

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
// Bound by the translucent variants alone (materialDiffuseTransmissionTexture, below).
static const uint MaterialDiffuseTransmissionTexture = 1024u;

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

#endif

#ifdef PARADISE_PBR_COVERAGE_MATERIAL
#include "coverageMaterial.slang"
#endif

#ifdef PARADISE_PBR_BINDLESS_MATERIAL

// The first group-2 binding of a program's own, and how many of them from there a record holds a texture for.
static const uint MaterialParameterBindingStart = 7u;
static const uint MaterialParameterTextureCount = 16u;

// A record's size, and the most of it a program's own block may take.
static const uint MaterialRecordBytes = 1024u;
static const uint MaterialRecordParameterBytes = 208u;

// Where each texture of a material is in materialTextures, under the name its binding has in a bound program, which is
// what materialTexture takes. One the material lacks names the table's white texture, or its flat normal map.
// parameterTextures holds the program's own, the one at binding b in element b - MaterialParameterBindingStart, which
// materialParameterTexture gives the texture's name.
struct MaterialTextureSlots
{
    uint baseColorTexture;
    uint metallicRoughnessTexture;
    uint normalTexture;
    uint occlusionTexture;
    uint emissiveTexture;
    uint materialClearcoatTexture;
    uint materialClearcoatNormalTexture;
    uint materialSheenTexture;
    uint materialAnisotropyTexture;
    uint materialSpecularTexture;
    uint materialIridescenceTexture;
    uint materialTransmissionTexture;
    uint materialDetailColorTexture;
    uint materialDetailNormalTexture;
    uint materialHeightTexture;
    uint padding;
    uint parameterTextures[MaterialParameterTextureCount];
};

// What a record holds for a program that declares no block of its own.
struct NoMaterialParameters
{
    uint none;
};
typealias MaterialRecordParameters = NoMaterialParameters;

// The block a record holds for this program: the one its materialParameterBlock names, which declares it in this scope
// later in the file and so ahead of the alias above, or none.
namespace materialRecordScope
{
    typealias Parameters = MaterialRecordParameters;
}

// A material as the table holds it: what its two blocks hold in a bound program, whichever variant draws it, where its
// textures are, and its program's own block. Every program's record is MaterialRecordBytes, which `reserved` holds it to
// whatever the block's size: a table's records are read by programs with different blocks.
struct MaterialRecord
{
    MaterialUniforms uniforms;
    ExtendedMaterialUniforms extended;
    MaterialTextureSlots textures;
    materialRecordScope::Parameters parameters;
    [[vk::offset(MaterialRecordBytes - 4)]] uint reserved;
};

// Every material's record, at the index its draws carry (MaterialTable.cs). Carries the shader API version into the
// program's reflection, as `material` does in a bound program.
[ShaderApi("Paradise.Rendering.Pbr", PARADISE_PBR_SHADER_API)]
[[vk::binding(0, 2)]]
StructuredBuffer<MaterialRecord> materialRecords;

// Every texture of every material in the table. The group's highest binding, which a bind group sizes for itself.
[[vk::binding(63, 2)]]
Texture2D<float4> materialTextures[];

// The record the accessors read, which a fragment entry point selects before anything reads the material. An index,
// not a copy of the record: copying it at the selection measured the same (#604).
static uint selectedMaterialRecord;

/// Makes <c>record</c>, which the draw's vertices carried, the material of this fragment.
void selectMaterialRecord(uint record)
{
    selectedMaterialRecord = record;
}

#endif // PARADISE_PBR_BINDLESS_MATERIAL

#if defined(PARADISE_PBR_EXTENDED_MATERIAL) && !defined(PARADISE_PBR_BINDLESS_MATERIAL)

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

#endif // PARADISE_PBR_EXTENDED_MATERIAL, bound

// KHR_materials_diffuse_transmission (#605): the diffuse light a thin surface lets through, a leaf's or a sheet of paper's.
// Only a program compiled with PARADISE_PBR_DIFFUSE_TRANSMISSION declares its factors and shades with them, the stock
// programs' translucent variants (pbrCoatedTranslucent.slang and its kin). They are a block of their own because a field
// of MaterialUniforms is in every program's block: this way a program without the define is compiled from the declarations
// it had, and a material without the extension binds nothing more. The define needs PARADISE_PBR_LAYERED_MATERIAL.
// The block and the texture are bound, in no material record and behind none of the accessors above (#604), so there is
// no record program of a translucent variant: on the GPU-driven path a translucent material keeps its bind group and
// ends a multi-draw, as a material past the table's size does.
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION

#ifndef PARADISE_PBR_LAYERED_MATERIAL
#error PARADISE_PBR_DIFFUSE_TRANSMISSION needs PARADISE_PBR_LAYERED_MATERIAL: the term is one of the layered shading's.
#endif
#ifdef PARADISE_PBR_BINDLESS_MATERIAL
#error PARADISE_PBR_DIFFUSE_TRANSMISSION does not go with PARADISE_PBR_BINDLESS_MATERIAL: no material record holds the extension's block.
#endif

struct DiffuseTransmissionUniforms
{
    float3 colorFactor; // diffuseTransmissionColorFactor, linear RGB: the tint of what crosses
    float  factor;      // diffuseTransmissionFactor: the share of the diffuse light that crosses
    UvTransform uv;     // materialDiffuseTransmissionTexture's
};

[[vk::binding(44, 2)]]
ConstantBuffer<DiffuseTransmissionUniforms> materialDiffuseTransmission;

#ifdef PARADISE_PBR_EXTENDED_MATERIAL
// rgb color, a factor. The eleventh of the extended textures, after materialHeightTexture, in a translucent variant alone.
[[vk::binding(43, 2)]]
Texture2D<float4> materialDiffuseTransmissionTexture;
#endif

#endif // PARADISE_PBR_DIFFUSE_TRANSMISSION

#endif // PARADISE_PBR_MATERIAL_SLANG
