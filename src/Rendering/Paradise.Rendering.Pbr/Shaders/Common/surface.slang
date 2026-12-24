// Resolve stock textures, UV transforms, procedural factors and normal mapping into PbrSurface.
// Extensions may change its fields before stock lighting:
// PbrSurface s = resolvePbrSurface(input);
// s.emissive += burn;
// return shadeSurface(input, s);
#ifndef PARADISE_PBR_SURFACE_SLANG
#define PARADISE_PBR_SURFACE_SLANG

#include "uniforms.slang"
#include "procedural.slang"
#include "shading.slang"

/// The material's normal map at <c>texcoord</c>, through its transform, in world space.
float3 sampleNormal(float2 texcoord, float3 worldNormal, float4 worldTangent)
{
    // Normal maps are two-channel (BC5, or the RGBA fallback's swizzled equivalent): only R/G
    // carry data. Reconstruct Z from the scaled XY: z = sqrt(1 - x*x - y*y).
    float2 nxy = normalTexture.Sample(baseColorSampler, transformNormalUv(texcoord)).xy * 2.0 - 1.0;
    nxy *= material.normalScale;
    float nz = sqrt(saturate(1.0 - dot(nxy, nxy)));
    float3 normalSample = float3(nxy, nz);

    float3 N = normalize(worldNormal);
    // Missing UVs can make the default tangent parallel to the normal. Avoid normalizing that zero
    // basis: NaNs would contaminate lighting. Use the geometric normal when no
    // tangent basis exists.
    float3 tRaw = worldTangent.xyz - N * dot(N, worldTangent.xyz);
    if (dot(tRaw, tRaw) < 1e-8)
        return N;
    float3 T = normalize(tRaw);
    float3 B = cross(N, T) * worldTangent.w;

    return normalize(T * normalSample.x + B * normalSample.y + N * normalSample.z);
}

/// A resolved surface, ready to light: what the stock texture-sampling path produces and what
/// <c>shadePbrCore</c> consumes. The fields are exactly its parameters, in its order.
/// Surface shaders (surfaceShader.slang) receive it filled in and change its fields, so it only
/// grows: a new field comes with a default the stock path resolves, and a surface written before it
/// still compiles and draws as it did.
/// The fields of the glTF material extensions exist only in a program compiled with
/// PARADISE_PBR_LAYERED_MATERIAL. A surface shader need not say so: the build finds that its file names
/// one of them and compiles its programs with the define (SlangSurfaceShaders.targets).
#ifndef PARADISE_PBR_LAYERED_MATERIAL
struct PbrSurface
{
    float3 N;         // world-space shading normal (unit), normal-mapped and front-face corrected
    float4 baseColor; // rgba albedo (a = coverage for blend materials)
    float  metallic;
    float  roughness;
    float  occlusion; // baked/texture occlusion, 1 for none (SSAO is applied on top, in shading)
    float3 emissive;  // HDR, added after lighting (blooms in composite)
};
#else
struct PbrSurface
{
    // The fields above.
    float3 N;
    float4 baseColor;
    float  metallic;
    float  roughness;
    float  occlusion;
    float3 emissive;
    // Each of these arrives as the material's factor, glTF's default where it does not use the extension,
    // times its texture where the program is the extended variant and the material has one.
    float  specular;             // KHR_materials_specular: the strength of a dielectric's reflection
    float3 specularColor;        // its color at normal incidence
    float  ior;                  // KHR_materials_ior
    float  clearcoat;            // KHR_materials_clearcoat: the coat's strength, 0 for none
    float  clearcoatRoughness;
    float3 clearcoatNormal;      // world-space unit: its own normal map's, else the geometric normal; never N
    float3 sheenColor;           // KHR_materials_sheen, black for none
    float  sheenRoughness;
    float  anisotropy;           // KHR_materials_anisotropy: its strength
    float2 anisotropyDirection;  // unit, x along the tangent and y along the bitangent
    float  iridescence;          // KHR_materials_iridescence: its strength
    float  iridescenceIor;
    float  iridescenceThickness; // nanometres
};

PbrLayers surfaceLayers(PbrSurface surface)
{
    PbrLayers layers;
    layers.specular = surface.specular;
    layers.specularColor = surface.specularColor;
    layers.ior = surface.ior;
    layers.clearcoat = surface.clearcoat;
    layers.clearcoatRoughness = surface.clearcoatRoughness;
    layers.clearcoatNormal = surface.clearcoatNormal;
    layers.sheenColor = surface.sheenColor;
    layers.sheenRoughness = surface.sheenRoughness;
    layers.anisotropy = surface.anisotropy;
    layers.anisotropyDirection = surface.anisotropyDirection;
    layers.iridescence = surface.iridescence;
    layers.iridescenceIor = surface.iridescenceIor;
    layers.iridescenceThickness = surface.iridescenceThickness;
    return layers;
}
#endif

#if defined(PARADISE_PBR_EXTENDED_MATERIAL) && defined(PARADISE_PBR_LAYERED_MATERIAL)
/// The clear coat's normal map at <c>texcoord</c>, through its transform, in world space: sampleNormal's
/// reading of a map of its own, about the geometric normal.
float3 sampleClearcoatNormal(float2 texcoord, float3 worldNormal, float4 worldTangent)
{
    float2 nxy = materialClearcoatNormalTexture.Sample(baseColorSampler, transformUv(materialExtended.clearcoatNormalUv, texcoord)).xy * 2.0 - 1.0;
    nxy *= material.clearcoatNormalScale;
    float nz = sqrt(saturate(1.0 - dot(nxy, nxy)));

    float3 N = normalize(worldNormal);
    float3 tRaw = worldTangent.xyz - N * dot(N, worldTangent.xyz);
    if (dot(tRaw, tRaw) < 1e-8)
        return N;
    float3 T = normalize(tRaw);
    float3 B = cross(N, T) * worldTangent.w;
    return normalize(T * nxy.x + B * nxy.y + N * nz);
}

/// The glTF material extensions' textures over their factors, already in <c>surface</c>: each one the
/// material has scales its fields by its channels, as its extension defines. The transmission texture
/// has no field here; shading.slang reads it.
void applyExtensionTextures(float2 texcoord, float3 geometricNormal, float4 worldTangent, inout PbrSurface surface)
{
    uint textures = materialExtended.textures;
    if ((textures & MaterialClearcoatTexture) != 0u)
    {
        float2 coat = materialClearcoatTexture.Sample(baseColorSampler, transformUv(materialExtended.clearcoatUv, texcoord)).rg;
        surface.clearcoat *= coat.r;
        surface.clearcoatRoughness *= coat.g;
    }
    if ((textures & MaterialClearcoatNormalTexture) != 0u)
        surface.clearcoatNormal = sampleClearcoatNormal(texcoord, geometricNormal, worldTangent);
    if ((textures & MaterialSheenTexture) != 0u)
    {
        float4 sheen = materialSheenTexture.Sample(baseColorSampler, transformUv(materialExtended.sheenUv, texcoord));
        surface.sheenColor *= sheen.rgb;
        surface.sheenRoughness *= sheen.a;
    }
    if ((textures & MaterialAnisotropyTexture) != 0u)
    {
        float3 texel = materialAnisotropyTexture.Sample(baseColorSampler, transformUv(materialExtended.anisotropyUv, texcoord)).rgb;
        // The texture's direction, turned by the material's angle. One of no length leaves the angle alone.
        float2 direction = texel.rg * 2.0 - 1.0;
        float length2 = dot(direction, direction);
        direction = length2 > 1e-4 ? direction / sqrt(length2) : float2(1.0, 0.0);
        float2 angle = surface.anisotropyDirection;
        surface.anisotropyDirection = float2(direction.x * angle.x - direction.y * angle.y, direction.x * angle.y + direction.y * angle.x);
        surface.anisotropy *= texel.b;
    }
    if ((textures & MaterialSpecularTexture) != 0u)
    {
        float4 specular = materialSpecularTexture.Sample(baseColorSampler, transformUv(materialExtended.specularUv, texcoord));
        surface.specularColor *= specular.rgb;
        surface.specular *= specular.a;
    }
    if ((textures & MaterialIridescenceTexture) != 0u)
    {
        float2 film = materialIridescenceTexture.Sample(baseColorSampler, transformUv(materialExtended.iridescenceUv, texcoord)).rg;
        surface.iridescence *= film.r;
        surface.iridescenceThickness = lerp(material.iridescenceThicknessMinimum, material.iridescenceThicknessMaximum, film.g);
    }
}
#endif

/// The stock surface path without the alpha-mask cutout: what <c>resolvePbrSurface</c> resolves,
/// for a material that is not alpha-masked. Its fragment shaders can keep early depth testing,
/// which a <c>discard</c> anywhere in the shader may turn off even where it never runs (#506 item 8).
PbrSurface resolvePbrSurfaceUnmasked(FragmentInput input)
{
    PbrSurface surface;

    float2 baseUv = transformBaseColorUv(input.texcoord);
    float4 baseColorSample = baseColorTexture.Sample(baseColorSampler, baseUv);
    surface.baseColor = baseColorSample * material.baseColorFactor;

    float4 metallicRoughnessSample = metallicRoughnessTexture.Sample(baseColorSampler, transformMetallicRoughnessUv(input.texcoord));
    surface.metallic = saturate(material.metallicFactor * metallicRoughnessSample.b);
    surface.roughness = max(material.roughnessFactor * metallicRoughnessSample.g, 0.04); // clamp to avoid division by zero

    // Procedural material: override the sampled surface from a noise recipe (object-space, animated
    // by frame.time). The result then flows through the normal PBR lighting.
    float3 procEmissive = float3(0.0, 0.0, 0.0);
    int procKind = int(material.procParams.x + 0.5);
    if (procKind >= 1)
    {
        ProcResult pr = evalProcedural(
            procKind, input.objectPos * material.procParams.y, frame.time.x * material.procParams.z,
            material.procColorA.rgb, material.procColorB.rgb);
        surface.baseColor = float4(pr.albedo, surface.baseColor.a);
        surface.roughness = max(pr.roughness, 0.04);
        surface.metallic = pr.metallic;
        procEmissive = pr.emissive * material.procParams.w;
    }

    // Back-facing fragments shade with the negated geometric normal (Godot's double-sided
    // convention: `normal_interp * (FRONT_FACING ? 1.0 : -1.0)` before normal mapping).
    float3 geometricNormal = input.isFrontFace ? input.worldNormal : -input.worldNormal;
    surface.N = sampleNormal(input.texcoord, geometricNormal, input.worldTangent);

    float occlusionSample = occlusionTexture.Sample(baseColorSampler, transformOcclusionUv(input.texcoord)).r;
    surface.occlusion = lerp(1.0, occlusionSample, material.occlusionStrength);

    surface.emissive = emissiveTexture.Sample(baseColorSampler, transformEmissiveUv(input.texcoord)).rgb * material.emissiveFactor
                     + procEmissive;

#ifdef PARADISE_PBR_LAYERED_MATERIAL
    PbrLayers layers = materialLayers(input);
    surface.specular = layers.specular;
    surface.specularColor = layers.specularColor;
    surface.ior = layers.ior;
    surface.clearcoat = layers.clearcoat;
    surface.clearcoatRoughness = layers.clearcoatRoughness;
    surface.clearcoatNormal = layers.clearcoatNormal;
    surface.sheenColor = layers.sheenColor;
    surface.sheenRoughness = layers.sheenRoughness;
    surface.anisotropy = layers.anisotropy;
    surface.anisotropyDirection = layers.anisotropyDirection;
    surface.iridescence = layers.iridescence;
    surface.iridescenceIor = layers.iridescenceIor;
    surface.iridescenceThickness = layers.iridescenceThickness;
#endif
#if defined(PARADISE_PBR_EXTENDED_MATERIAL) && defined(PARADISE_PBR_LAYERED_MATERIAL)
    applyExtensionTextures(input.texcoord, geometricNormal, input.worldTangent, surface);
#endif

    return surface;
}

/// The stock surface path: sample the five material textures, apply the procedural override, and
/// resolve the normal map before the lighting call.
/// The stock entries no longer call it: an extension that keeps doing so draws the same image, and
/// one that calls resolvePbrSurfaceUnmasked and shadeSurfaceMasked instead stops lighting the
/// fragments its mask cuts out.
PbrSurface resolvePbrSurface(FragmentInput input)
{
    PbrSurface surface = resolvePbrSurfaceUnmasked(input);

    // Last, after every implicit-derivative sample: an alpha-masked material's cutout, the same
    // test its depth and shadow passes make.
    if (!materialCovers(surface.baseColor.a))
        discard;

    return surface;
}

/// <c>shadePbrCore</c> over a resolved surface. The struct-shaped call, so a game shader that
/// modified one field does not have to restate the remaining fields in the right order.
float4 shadeSurface(FragmentInput input, PbrSurface surface)
{
#ifdef PARADISE_PBR_LAYERED_MATERIAL
    return shadeLayered(input, surface.N, surface.baseColor, surface.metallic,
        surface.roughness, surface.occlusion, surface.emissive, surfaceLayers(surface));
#else
    return shadePbrCore(input, surface.N, surface.baseColor, surface.metallic,
        surface.roughness, surface.occlusion, surface.emissive);
#endif
}

/// shadeSurface over a surface resolved without its cutout (resolvePbrSurfaceUnmasked): an
/// alpha-masked material's fragment below its cutoff is discarded before it is lit, by the test
/// its depth and shadow passes make (see shadePbrCoreMasked).
float4 shadeSurfaceMasked(FragmentInput input, PbrSurface surface)
{
#ifdef PARADISE_PBR_LAYERED_MATERIAL
    return shadeLayeredMasked(input, surface.N, surface.baseColor, surface.metallic, surface.roughness,
        surface.occlusion, surface.emissive, surfaceLayers(surface), materialCovers(surface.baseColor.a));
#else
    return shadePbrCoreMasked(input, surface.N, surface.baseColor, surface.metallic,
        surface.roughness, surface.occlusion, surface.emissive, materialCovers(surface.baseColor.a));
#endif
}

#endif // PARADISE_PBR_SURFACE_SLANG
