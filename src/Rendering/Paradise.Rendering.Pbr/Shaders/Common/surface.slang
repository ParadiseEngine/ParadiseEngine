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
#include "materialSampling.slang"

/// The material's normal map at <c>texcoord</c>, through its transform, in world space.
float3 sampleNormal(float2 texcoord, float3 worldNormal, float4 worldTangent)
{
    // Normal maps are two-channel (BC5, or the RGBA fallback's swizzled equivalent): only R/G
    // carry data. Reconstruct Z from the scaled XY: z = sqrt(1 - x*x - y*y).
    float2 nxy = materialTexture(normalTexture).Sample(baseColorSampler, transformNormalUv(texcoord)).xy * 2.0 - 1.0;
    nxy *= materialUniforms().normalScale;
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
/// The two of KHR_materials_diffuse_transmission exist only where PARADISE_PBR_DIFFUSE_TRANSMISSION is defined too,
/// in the translucent variants.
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
#ifndef PARADISE_PBR_DIFFUSE_TRANSMISSION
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
#else
// The layered fields, then diffuse transmission's: a struct of its own, so that the one above stays as declared.
struct PbrSurface
{
    float3 N;
    float4 baseColor;
    float  metallic;
    float  roughness;
    float  occlusion;
    float3 emissive;
    float  specular;
    float3 specularColor;
    float  ior;
    float  clearcoat;
    float  clearcoatRoughness;
    float3 clearcoatNormal;
    float3 sheenColor;
    float  sheenRoughness;
    float  anisotropy;
    float2 anisotropyDirection;
    float  iridescence;
    float  iridescenceIor;
    float  iridescenceThickness;
    float  diffuseTransmission;      // KHR_materials_diffuse_transmission: the share of the diffuse light that crosses
    float3 diffuseTransmissionColor; // its tint
};
#endif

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
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
    layers.diffuseTransmission = surface.diffuseTransmission;
    layers.diffuseTransmissionColor = surface.diffuseTransmissionColor;
#endif
    return layers;
}
#endif

#ifdef PARADISE_PBR_EXTENDED_MATERIAL
// What resolveExtendedSurface found for the fragment, so that a surface shader does not search again.
static MaterialSampling resolvedSampling;
#endif

/// Where the stock surface read its textures, for a surface shader to read its own at the same place:
/// sampleMaterialColor(myTexture, mySampler, identityUv(), surfaceSampling(input)).
MaterialSampling surfaceSampling(FragmentInput input)
{
#ifdef PARADISE_PBR_EXTENDED_MATERIAL
    return resolvedSampling;
#else
    return materialSampling(input);
#endif
}

#if defined(PARADISE_PBR_EXTENDED_MATERIAL) && defined(PARADISE_PBR_LAYERED_MATERIAL)
/// The glTF material extensions' textures (readExtensions) over their factors, already in <c>surface</c>: each one the
/// material has scales its fields by its channels, as its extension defines. The transmission texture
/// has no field here; shading.slang takes it.
void applyExtensionTextures<let Featured : bool>(ExtensionTexels texels, inout PbrSurface surface)
{
    uint textures = materialExtendedUniforms().textures;
    if ((textures & MaterialClearcoatTexture) != 0u)
    {
        surface.clearcoat *= texels.clearcoat.r;
        surface.clearcoatRoughness *= texels.clearcoat.g;
    }
    if ((textures & MaterialClearcoatNormalTexture) != 0u)
        surface.clearcoatNormal = texels.clearcoatNormal;
    if ((textures & MaterialSheenTexture) != 0u)
    {
        surface.sheenColor *= texels.sheen.rgb;
        surface.sheenRoughness *= texels.sheen.a;
    }
    if (Featured && materialIsTriplanar() && (materialUniforms().extensions & MaterialAnisotropy) != 0u)
    {
        // Along the projections, with a texture and without, and turned by the material's angle already.
        surface.anisotropyDirection = texels.anisotropyDirection.xy;
        surface.anisotropy *= texels.anisotropy;
    }
    else if ((textures & MaterialAnisotropyTexture) != 0u)
    {
        surface.anisotropyDirection = turnedBy(texels.anisotropyDirection.xy, surface.anisotropyDirection);
        surface.anisotropy *= texels.anisotropy;
    }
    if ((textures & MaterialSpecularTexture) != 0u)
    {
        surface.specularColor *= texels.specular.rgb;
        surface.specular *= texels.specular.a;
    }
    if ((textures & MaterialIridescenceTexture) != 0u)
    {
        surface.iridescence *= texels.iridescence.r;
        surface.iridescenceThickness = lerp(materialUniforms().iridescenceThicknessMinimum, materialUniforms().iridescenceThicknessMaximum, texels.iridescence.g);
    }
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
    if ((textures & MaterialDiffuseTransmissionTexture) != 0u)
    {
        surface.diffuseTransmissionColor *= texels.diffuseTransmission.rgb;
        surface.diffuseTransmission *= texels.diffuseTransmission.a;
    }
#endif
}
#endif

/// The stock surface path without the alpha-mask cutout: what <c>resolvePbrSurface</c> resolves,
/// for a material that is not alpha-masked. Its fragment shaders can keep early depth testing,
/// which a <c>discard</c> anywhere in the shader may turn off even where it never runs (#506 item 8).
#ifdef PARADISE_PBR_EXTENDED_MATERIAL
// Featured is whether the material may use a feature (detail maps, triplanar mapping, parallax). Each value has a fragment
// entry point of its own, as a masked material has, since code for a feature costs a material that never runs it.
PbrSurface resolveExtendedSurface<let Featured : bool>(FragmentInput input)
#else
PbrSurface resolvePbrSurfaceUnmasked(FragmentInput input)
#endif
{
    PbrSurface surface;

    // The base programs read through materialSampling.slang's plain case written out, so that they compile to the same
    // code as before it.
#ifdef PARADISE_PBR_EXTENDED_MATERIAL
    MaterialSampling sampling;
    MaterialTexels texels;
    if (Featured)
    {
        sampling = materialSampling(input);
        texels = readMaterial(sampling);
    }
    else
    {
        sampling = plainSampling(input);
        texels = readPlainMaterial(sampling);
    }
    resolvedSampling = sampling;
    resolvedTransmission = 1.0;
    surface.baseColor = texels.baseColor;
    float4 metallicRoughnessSample = texels.metallicRoughness;
#else
    float2 baseUv = transformBaseColorUv(input.texcoord);
    float4 baseColorSample = materialTexture(baseColorTexture).Sample(baseColorSampler, baseUv);
    surface.baseColor = baseColorSample * materialUniforms().baseColorFactor;

    float4 metallicRoughnessSample = materialTexture(metallicRoughnessTexture).Sample(baseColorSampler, transformMetallicRoughnessUv(input.texcoord));
#endif
    surface.metallic = saturate(materialUniforms().metallicFactor * metallicRoughnessSample.b);
    surface.roughness = max(materialUniforms().roughnessFactor * metallicRoughnessSample.g, 0.04); // clamp to avoid division by zero

    // Procedural material: override the sampled surface from a noise recipe (object-space, animated
    // by frame.time). The result then flows through the normal PBR lighting.
    float3 procEmissive = float3(0.0, 0.0, 0.0);
    int procKind = int(materialUniforms().procParams.x + 0.5);
    if (procKind >= 1)
    {
        ProcResult pr = evalProcedural(
            procKind, input.objectPos * materialUniforms().procParams.y, frame.time.x * materialUniforms().procParams.z,
            materialUniforms().procColorA.rgb, materialUniforms().procColorB.rgb);
        surface.baseColor = float4(pr.albedo, surface.baseColor.a);
        surface.roughness = max(pr.roughness, 0.04);
        surface.metallic = pr.metallic;
        procEmissive = pr.emissive * materialUniforms().procParams.w;
    }

    // Back-facing fragments shade with the negated geometric normal (Godot's double-sided
    // convention: `normal_interp * (FRONT_FACING ? 1.0 : -1.0)` before normal mapping).
#ifdef PARADISE_PBR_EXTENDED_MATERIAL
    surface.N = texels.normal;
    surface.occlusion = lerp(1.0, texels.occlusion, materialUniforms().occlusionStrength);
    surface.emissive = texels.emissive * materialUniforms().emissiveFactor + procEmissive;
#else
    float3 geometricNormal = input.isFrontFace ? input.worldNormal : -input.worldNormal;
    surface.N = sampleNormal(input.texcoord, geometricNormal, input.worldTangent);

    float occlusionSample = materialTexture(occlusionTexture).Sample(baseColorSampler, transformOcclusionUv(input.texcoord)).r;
    surface.occlusion = lerp(1.0, occlusionSample, materialUniforms().occlusionStrength);

    surface.emissive = materialTexture(emissiveTexture).Sample(baseColorSampler, transformEmissiveUv(input.texcoord)).rgb * materialUniforms().emissiveFactor
                     + procEmissive;
#endif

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
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
    surface.diffuseTransmission = layers.diffuseTransmission;
    surface.diffuseTransmissionColor = layers.diffuseTransmissionColor;
#endif
#endif
#if defined(PARADISE_PBR_EXTENDED_MATERIAL) && defined(PARADISE_PBR_LAYERED_MATERIAL)
    if (readsExtensions<Featured>())
    {
        ExtensionTexels extensions = readExtensions<Featured>(sampling);
        applyExtensionTextures<Featured>(extensions, surface);
        resolvedTransmission = extensions.transmission;
    }
#endif

    return surface;
}

#ifdef PARADISE_PBR_EXTENDED_MATERIAL
// A surface shader may resolve again, whatever entry it runs under, so this one always looks for a feature. The entries
// themselves name the resolve they need.
PbrSurface resolvePbrSurfaceUnmasked(FragmentInput input)
{
    return resolveExtendedSurface<true>(input);
}
#endif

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
