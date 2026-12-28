// Where a material's textures are read. Triplanar mapping and parallax change that for every texture of a material at
// once, the stock five, the extensions' and a surface shader's own alike, so it is answered here alone: materialSampling
// works it out for a fragment, and sampleMaterialColor and sampleMaterialNormal read a texture there.
// In a program without the material features each is a plain sample at the mesh's texture coordinate.
#ifndef PARADISE_PBR_MATERIAL_SAMPLING_SLANG
#define PARADISE_PBR_MATERIAL_SAMPLING_SLANG

#include "material.slang"
#include "uniforms.slang"

#if defined(PARADISE_PBR_EXTENDED_MATERIAL) || defined(PARADISE_PBR_COVERAGE_MATERIAL)
#define PARADISE_PBR_MAPPED_MATERIAL
#endif

/// Where one fragment reads its material's textures. Its fields are not part of the shader API.
struct MaterialSampling
{
    float2 texcoord; // the mesh's coordinate, after the parallax search
    float3 normal;   // the geometric normal, of the side the viewer sees
    float4 tangent;
#ifdef PARADISE_PBR_MAPPED_MATERIAL
    // Of the mesh's own coordinate: the shifted one jumps where the search meets another part of the map.
    float2 texcoordDdx;
    float2 texcoordDdy;
    // Triplanar mapping only.
    float3 position; // the world position in texture repeats
    float3 positionDdx;
    float3 positionDdy;
    float3 side;     // for each axis, 1 or -1: which way the surface's outside faces along it
    float3 weights;  // of the three projections, 1 in sum
#endif
};

/// The transform that moves nothing, for a texture that has none.
UvTransform identityUv()
{
    UvTransform identity;
    identity.u = float4(1.0, 0.0, 0.0, 0.0);
    identity.v = float4(0.0, 1.0, 0.0, 0.0);
    return identity;
}

/// A tangent-space normal from a two-channel map's sample.
float3 unpackNormal(float2 encoded, float scale)
{
    float2 xy = (encoded * 2.0 - 1.0) * scale;
    return float3(xy, sqrt(saturate(1.0 - dot(xy, xy))));
}

/// Reoriented normal mapping: `detail` turned from about +Z to about `base`, both in one tangent space. A flat detail
/// leaves the base and a flat base the detail.
float3 reorientNormal(float3 base, float3 detail)
{
    float3 t = base + float3(0.0, 0.0, 1.0);
    float3 u = detail * float3(-1.0, -1.0, 1.0);
    return normalize(t * (dot(t, u) / t.z) - u);
}

/// sampleNormal's tangent frame (surface.slang), which stays its own function so that the base programs do not change.
float3 tangentToWorld(float3 tangentNormal, MaterialSampling sampling)
{
    float3 N = normalize(sampling.normal);
    float3 tRaw = sampling.tangent.xyz - N * dot(N, sampling.tangent.xyz);
    if (dot(tRaw, tRaw) < 1e-8)
        return N;
    float3 T = normalize(tRaw);
    float3 B = cross(N, T) * sampling.tangent.w;
    return normalize(T * tangentNormal.x + B * tangentNormal.y + N * tangentNormal.z);
}

#ifdef PARADISE_PBR_MAPPED_MATERIAL

// Both read the uniform block alone, so that a branch on them leaves control flow uniform for implicit derivatives.
bool materialIsTriplanar()
{
    return materialExtendedUniforms().triplanar != 0u;
}

/// A triplanar material has no texture coordinate to shift: its height map is ignored.
bool materialHasParallax()
{
    return !materialIsTriplanar() && (materialExtendedUniforms().textures & MaterialHeightTexture) != 0u
        && materialExtendedUniforms().heightSteps != 0u && materialExtendedUniforms().heightScale != 0.0;
}

float2 transformUvGradient(UvTransform transform, float2 gradient)
{
    return float2(dot(transform.u.xy, gradient), dot(transform.v.xy, gradient));
}

/// A world position on the plane across `axis`, seen from outside the surface: u to the right and v down, -Z being up
/// on a floor. `side` keeps the pattern from being mirrored on the faces that look the other way.
float2 planarCoordinate(float3 position, float3 side, int axis)
{
    if (axis == 0) return float2(-position.z * side.x, -position.y);
    if (axis == 1) return float2(position.x, position.z * side.y);
    return float2(position.x * side.z, -position.y);
}

float4 samplePlane(Texture2D<float4> texture, SamplerState samplerState, UvTransform transform, MaterialSampling sampling, int axis)
{
    return texture.SampleGrad(samplerState, transformUv(transform, planarCoordinate(sampling.position, sampling.side, axis)),
        transformUvGradient(transform, planarCoordinate(sampling.positionDdx, sampling.side, axis)),
        transformUvGradient(transform, planarCoordinate(sampling.positionDdy, sampling.side, axis)));
}

float4 sampleShifted(Texture2D<float4> texture, SamplerState samplerState, UvTransform transform, MaterialSampling sampling)
{
    return texture.SampleGrad(samplerState, transformUv(transform, sampling.texcoord),
        transformUvGradient(transform, sampling.texcoordDdx), transformUvGradient(transform, sampling.texcoordDdy));
}

/// A projection's tangent-space normal, turned from about its axis to about the surface's normal.
float3 planeToWorld(float3 planeNormal, MaterialSampling sampling, int axis)
{
    float3 N = normalize(sampling.normal);
    float3 A = float3(axis == 0 ? 1.0 : 0.0, axis == 1 ? 1.0 : 0.0, axis == 2 ? 1.0 : 0.0) * (N[axis] >= 0.0 ? 1.0 : -1.0);
    float3 T = axis == 0 ? float3(0.0, 0.0, -sampling.side.x) : float3(axis == 1 ? 1.0 : sampling.side.z, 0.0, 0.0);
    float3 B = cross(A, T);
    float3 n = reorientNormal(float3(dot(N, T), dot(N, B), dot(N, A)), planeNormal);
    return T * n.x + B * n.y + A * n.z;
}

/// The texture coordinate where the view ray, entering the surface at the fragment, meets the height map below it: white
/// is the surface and black heightScale under it. heightSteps even steps find the first sample under the map, and the
/// line between it and the one before, the crossing. MaterialMapping.cs in the tests is its C# twin.
float2 parallaxTexcoord(FragmentInput input, float2 texcoordDdx, float2 texcoordDdy)
{
    float3 N = normalize(input.worldNormal);
    float3 tRaw = input.worldTangent.xyz - N * dot(N, input.worldTangent.xyz);
    if (dot(tRaw, tRaw) < 1e-8)
        return input.texcoord;
    float3 T = normalize(tRaw);
    float3 B = cross(N, T) * input.worldTangent.w;
    // The camera's direction in every pass, a shadow's too: a cutout's shadow is that of what the camera sees.
    float3 V = normalize(frame.cameraPos.xyz - input.worldPos);

    // How far the coordinate moves over the map's whole depth. v runs against the bitangent. The floor bounds the
    // shift at grazing angles, where it would grow without limit.
    float2 reach = float2(-dot(V, T), dot(V, B)) / max(abs(dot(V, N)), 0.1) * materialExtendedUniforms().heightScale;
    float2 heightDdx = transformUvGradient(materialExtendedUniforms().heightUv, texcoordDdx);
    float2 heightDdy = transformUvGradient(materialExtendedUniforms().heightUv, texcoordDdy);

    float stepDepth = 1.0 / float(materialExtendedUniforms().heightSteps);
    float above = 0.0; // how far the ray was above the map at the step before
    for (uint i = 0u; i <= materialExtendedUniforms().heightSteps; i++)
    {
        float depth = float(i) * stepDepth;
        float2 at = transformUv(materialExtendedUniforms().heightUv, input.texcoord + reach * depth);
        float gap = 1.0 - materialTexture(materialHeightTexture).SampleGrad(baseColorSampler, at, heightDdx, heightDdy).r - depth;
        if (gap <= 0.0)
        {
            float crossing = i == 0u ? 0.0 : depth - stepDepth * (gap / (gap - above));
            return input.texcoord + reach * crossing;
        }
        above = gap;
    }
    return input.texcoord + reach;
}

#endif // PARADISE_PBR_MAPPED_MATERIAL

/// materialSampling for a material that is neither triplanar nor under parallax: the mesh's own coordinate.
MaterialSampling plainSampling(FragmentInput input)
{
    MaterialSampling sampling;
    sampling.texcoord = input.texcoord;
    sampling.normal = input.isFrontFace ? input.worldNormal : -input.worldNormal;
    sampling.tangent = input.worldTangent;
#ifdef PARADISE_PBR_MAPPED_MATERIAL
    sampling.texcoordDdx = float2(0.0, 0.0);
    sampling.texcoordDdy = float2(0.0, 0.0);
    sampling.position = float3(0.0, 0.0, 0.0);
    sampling.positionDdx = float3(0.0, 0.0, 0.0);
    sampling.positionDdy = float3(0.0, 0.0, 0.0);
    sampling.side = float3(1.0, 1.0, 1.0);
    sampling.weights = float3(0.0, 0.0, 0.0);
#endif
    return sampling;
}

/// Where `input`'s fragment reads its material's textures. With parallax it runs the search: a surface shader reads what
/// the stock surface already found, surfaceSampling (surface.slang). Call it in uniform control flow: it takes derivatives.
MaterialSampling materialSampling(FragmentInput input)
{
    MaterialSampling sampling = plainSampling(input);
#ifdef PARADISE_PBR_MAPPED_MATERIAL
    if (materialIsTriplanar())
    {
        sampling.position = input.worldPos * materialExtendedUniforms().triplanarScale;
        sampling.positionDdx = ddx(sampling.position);
        sampling.positionDdy = ddy(sampling.position);
        // The outward normal, not the viewer's: both sides of a cutout have their holes in the same place.
        float3 n = input.worldNormal;
        sampling.side = float3(n.x >= 0.0 ? 1.0 : -1.0, n.y >= 0.0 ? 1.0 : -1.0, n.z >= 0.0 ? 1.0 : -1.0);
        // Over the largest component, which a high exponent then leaves at 1.
        float3 facing = abs(n) / max(max(abs(n.x), abs(n.y)), max(abs(n.z), 1e-20));
        float3 weights = pow(max(facing, 1e-4), max(materialExtendedUniforms().triplanarSharpness, 0.0));
        weights /= weights.x + weights.y + weights.z;
        // A projection too faint to show in 8 bits is not read at all.
        weights = float3(weights.x < 0.002 ? 0.0 : weights.x, weights.y < 0.002 ? 0.0 : weights.y, weights.z < 0.002 ? 0.0 : weights.z);
        sampling.weights = weights / (weights.x + weights.y + weights.z);
    }
    else if (materialHasParallax())
    {
        sampling.texcoordDdx = ddx(input.texcoord);
        sampling.texcoordDdy = ddy(input.texcoord);
        sampling.texcoord = parallaxTexcoord(input, sampling.texcoordDdx, sampling.texcoordDdy);
    }
#endif
    return sampling;
}

/// `texture` where the material's textures are read, through a transform of its own (identityUv() for none).
float4 sampleMaterialColor(Texture2D<float4> texture, SamplerState samplerState, UvTransform transform, MaterialSampling sampling)
{
#ifdef PARADISE_PBR_MAPPED_MATERIAL
    if (materialIsTriplanar())
    {
        float4 blended = float4(0.0, 0.0, 0.0, 0.0);
        [ForceUnroll]
        for (int axis = 0; axis < 3; axis++)
            if (sampling.weights[axis] > 0.0)
                blended += sampling.weights[axis] * samplePlane(texture, samplerState, transform, sampling, axis);
        return blended;
    }
    if (materialHasParallax())
        return sampleShifted(texture, samplerState, transform, sampling);
#endif
    return texture.Sample(samplerState, transformUv(transform, sampling.texcoord));
}

/// The normal map `texture` where the material's textures are read, in world space. `scale` is glTF's normal scale.
float3 sampleMaterialNormal(Texture2D<float4> texture, SamplerState samplerState, UvTransform transform, float scale, MaterialSampling sampling)
{
#ifdef PARADISE_PBR_MAPPED_MATERIAL
    if (materialIsTriplanar())
    {
        float3 blended = float3(0.0, 0.0, 0.0);
        [ForceUnroll]
        for (int axis = 0; axis < 3; axis++)
            if (sampling.weights[axis] > 0.0)
                blended += sampling.weights[axis]
                    * planeToWorld(unpackNormal(samplePlane(texture, samplerState, transform, sampling, axis).xy, scale), sampling, axis);
        return normalize(blended);
    }
#endif
    return tangentToWorld(unpackNormal(sampleMaterialColor(texture, samplerState, transform, sampling).xy, scale), sampling);
}

/// The base-color alpha there: what every pass of a masked material tests.
float materialCoverageAlpha(MaterialSampling sampling)
{
    return sampleMaterialColor(materialTexture(baseColorTexture), baseColorSampler, materialUniforms().baseColorUv, sampling).a * materialUniforms().baseColorFactor.a;
}

#ifdef PARADISE_PBR_EXTENDED_MATERIAL

/// The material's own textures as read for a fragment.
struct MaterialTexels
{
    float4 baseColor; // with the detail color over it, and the material's factor in
    float4 metallicRoughness;
    float3 normal;    // with the detail normal on it: tangent-space, then world-space
    float occlusion;
    float3 emissive;
};

static const int PlainMapping = 0;
static const int ShiftedMapping = 1;
static const int PlanarMapping = 2;

float4 readMapped<let Mapping : int>(Texture2D<float4> texture, UvTransform transform, MaterialSampling sampling, int axis)
{
    if (Mapping == PlanarMapping) return samplePlane(texture, baseColorSampler, transform, sampling, axis);
    if (Mapping == ShiftedMapping) return sampleShifted(texture, baseColorSampler, transform, sampling);
    return texture.Sample(baseColorSampler, transformUv(transform, sampling.texcoord));
}

MaterialTexels readTexels<let Mapping : int, let Detailed : bool>(MaterialSampling sampling, int axis)
{
    MaterialTexels texels;
    texels.baseColor = readMapped<Mapping>(materialTexture(baseColorTexture), materialUniforms().baseColorUv, sampling, axis) * materialUniforms().baseColorFactor;
    if (Detailed && (materialExtendedUniforms().textures & MaterialDetailColorTexture) != 0u && materialExtendedUniforms().detailColorStrength != 0.0)
    {
        float3 detail = readMapped<Mapping>(materialTexture(materialDetailColorTexture), materialExtendedUniforms().detailUv, sampling, axis).rgb;
        texels.baseColor.rgb = lerp(texels.baseColor.rgb, detail, materialExtendedUniforms().detailColorStrength);
    }
    texels.metallicRoughness = readMapped<Mapping>(materialTexture(metallicRoughnessTexture), materialUniforms().metallicRoughnessUv, sampling, axis);
    texels.normal = unpackNormal(readMapped<Mapping>(materialTexture(normalTexture), materialUniforms().normalUv, sampling, axis).xy, materialUniforms().normalScale);
    if (Detailed && (materialExtendedUniforms().textures & MaterialDetailNormalTexture) != 0u && materialExtendedUniforms().detailNormalStrength != 0.0)
    {
        float2 detail = readMapped<Mapping>(materialTexture(materialDetailNormalTexture), materialExtendedUniforms().detailUv, sampling, axis).xy;
        texels.normal = reorientNormal(texels.normal, unpackNormal(detail, materialExtendedUniforms().detailNormalStrength));
    }
    texels.occlusion = readMapped<Mapping>(materialTexture(occlusionTexture), materialUniforms().occlusionUv, sampling, axis).r;
    texels.emissive = readMapped<Mapping>(materialTexture(emissiveTexture), materialUniforms().emissiveUv, sampling, axis).rgb;
    return texels;
}

#ifdef PARADISE_PBR_LAYERED_MATERIAL

/// `direction` turned by `angle`, both units.
float2 turnedBy(float2 direction, float2 angle)
{
    return float2(direction.x * angle.x - direction.y * angle.y, direction.x * angle.y + direction.y * angle.x);
}

/// A direction in a projection's frame, along u and against v, as a world vector along the surface.
float3 planeDirectionToWorld(float2 direction, MaterialSampling sampling, int axis)
{
    float3 N = normalize(sampling.normal);
    float3 u = axis == 0 ? float3(0.0, 0.0, -sampling.side.x) : float3(axis == 1 ? 1.0 : sampling.side.z, 0.0, 0.0);
    // Never along N: there the projection weighs nothing.
    float3 T = normalize(u - N * dot(N, u));
    return T * direction.x + cross(N, T) * direction.y;
}

/// A world vector's part along the surface, in the mesh's tangent frame, which the lighting takes the anisotropy in; zero on a
/// mesh without tangents, which it lights isotropically.
float2 worldToTangent(float3 direction, MaterialSampling sampling)
{
    float3 N = normalize(sampling.normal);
    float3 tRaw = sampling.tangent.xyz - N * dot(N, sampling.tangent.xyz);
    if (dot(tRaw, tRaw) < 1e-8)
        return float2(0.0, 0.0);
    float3 T = normalize(tRaw);
    return float2(dot(direction, T), dot(direction, cross(N, T) * sampling.tangent.w));
}

/// The textures of the glTF material extensions as read for a fragment: 1, or a flat normal, for one the material lacks.
struct ExtensionTexels
{
    float2 clearcoat;
    float3 clearcoatNormal; // tangent-space, then world-space
    float4 sheen;
    float anisotropy;
    float3 anisotropyDirection; // xy a unit in the mesh's tangent frame, or in a projection's
    float4 specular;
    float2 iridescence;
    float transmission;
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
    float4 diffuseTransmission; // rgb the color, a the factor
#endif
};

/// Whether the material has any of them. A triplanar material's anisotropy runs along the projections without a texture too.
bool readsExtensions<let Featured : bool>()
{
    const uint any = MaterialClearcoatTexture | MaterialClearcoatNormalTexture | MaterialSheenTexture | MaterialAnisotropyTexture
        | MaterialSpecularTexture | MaterialIridescenceTexture | MaterialTransmissionTexture
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
        | MaterialDiffuseTransmissionTexture
#endif
        ;
    return (materialExtendedUniforms().textures & any) != 0u
        || (Featured && materialIsTriplanar() && (materialUniforms().extensions & MaterialAnisotropy) != 0u);
}

ExtensionTexels readExtensionTexels<let Mapping : int>(MaterialSampling sampling, int axis)
{
    uint textures = materialExtendedUniforms().textures;
    ExtensionTexels texels;
    texels.clearcoat = float2(1.0, 1.0);
    if ((textures & MaterialClearcoatTexture) != 0u)
        texels.clearcoat = readMapped<Mapping>(materialTexture(materialClearcoatTexture), materialExtendedUniforms().clearcoatUv, sampling, axis).rg;
    texels.clearcoatNormal = float3(0.0, 0.0, 1.0);
    if ((textures & MaterialClearcoatNormalTexture) != 0u)
        texels.clearcoatNormal = unpackNormal(readMapped<Mapping>(materialTexture(materialClearcoatNormalTexture), materialExtendedUniforms().clearcoatNormalUv, sampling, axis).xy,
            materialUniforms().clearcoatNormalScale);
    // The coated variant leaves out the lobes of the next three.
    texels.sheen = float4(1.0, 1.0, 1.0, 1.0);
#ifndef PARADISE_PBR_COATED_MATERIAL
    if ((textures & MaterialSheenTexture) != 0u)
        texels.sheen = readMapped<Mapping>(materialTexture(materialSheenTexture), materialExtendedUniforms().sheenUv, sampling, axis);
#endif
    texels.anisotropy = 1.0;
    texels.anisotropyDirection = float3(1.0, 0.0, 0.0);
#ifndef PARADISE_PBR_COATED_MATERIAL
    if ((textures & MaterialAnisotropyTexture) != 0u)
    {
        float3 texel = readMapped<Mapping>(materialTexture(materialAnisotropyTexture), materialExtendedUniforms().anisotropyUv, sampling, axis).rgb;
        texels.anisotropy = texel.b;
        // One of no length leaves the material's angle alone.
        float2 direction = texel.rg * 2.0 - 1.0;
        float length2 = dot(direction, direction);
        if (length2 > 1e-4)
            texels.anisotropyDirection = float3(direction / sqrt(length2), 0.0);
    }
#endif
    texels.specular = float4(1.0, 1.0, 1.0, 1.0);
    if ((textures & MaterialSpecularTexture) != 0u)
        texels.specular = readMapped<Mapping>(materialTexture(materialSpecularTexture), materialExtendedUniforms().specularUv, sampling, axis);
    texels.iridescence = float2(1.0, 1.0);
#ifndef PARADISE_PBR_COATED_MATERIAL
    if ((textures & MaterialIridescenceTexture) != 0u)
        texels.iridescence = readMapped<Mapping>(materialTexture(materialIridescenceTexture), materialExtendedUniforms().iridescenceUv, sampling, axis).rg;
#endif
    texels.transmission = 1.0;
    if ((textures & MaterialTransmissionTexture) != 0u)
        texels.transmission = readMapped<Mapping>(materialTexture(materialTransmissionTexture), materialExtendedUniforms().transmissionUv, sampling, axis).r;
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
    // The translucent variants' own block has no accessor, since no record holds it: they compile bound only
    // (Common/material.slang).
    texels.diffuseTransmission = float4(1.0, 1.0, 1.0, 1.0);
    if ((textures & MaterialDiffuseTransmissionTexture) != 0u)
        texels.diffuseTransmission = readMapped<Mapping>(materialTexture(materialDiffuseTransmissionTexture), materialDiffuseTransmission.uv, sampling, axis);
#endif
    return texels;
}

/// readMaterial for the extensions' textures. Apart from it, so that a material without any skips them in one branch.
ExtensionTexels readExtensions<let Featured : bool>(MaterialSampling sampling)
{
    ExtensionTexels texels;
    if (Featured && materialIsTriplanar())
    {
        // Turned in the projections' own frames, which a mirrored mesh's is not like.
        float2 angle = float2(cos(materialUniforms().anisotropyRotation), sin(materialUniforms().anisotropyRotation));
        texels.clearcoat = float2(0.0, 0.0);
        texels.clearcoatNormal = float3(0.0, 0.0, 0.0);
        texels.sheen = float4(0.0, 0.0, 0.0, 0.0);
        texels.anisotropy = 0.0;
        texels.anisotropyDirection = float3(0.0, 0.0, 0.0);
        texels.specular = float4(0.0, 0.0, 0.0, 0.0);
        texels.iridescence = float2(0.0, 0.0);
        texels.transmission = 0.0;
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
        texels.diffuseTransmission = float4(0.0, 0.0, 0.0, 0.0);
#endif
        [ForceUnroll]
        for (int axis = 0; axis < 3; axis++)
            if (sampling.weights[axis] > 0.0)
            {
                float weight = sampling.weights[axis];
                ExtensionTexels plane = readExtensionTexels<PlanarMapping>(sampling, axis);
                texels.clearcoat += weight * plane.clearcoat;
                texels.clearcoatNormal += weight * planeToWorld(plane.clearcoatNormal, sampling, axis);
                texels.sheen += weight * plane.sheen;
                texels.anisotropy += weight * plane.anisotropy;
                // A line, not an arrow: two projections whose u run against each other agree.
                float3 direction = planeDirectionToWorld(turnedBy(plane.anisotropyDirection.xy, angle), sampling, axis);
                texels.anisotropyDirection += weight * (dot(direction, texels.anisotropyDirection) < 0.0 ? -direction : direction);
                texels.specular += weight * plane.specular;
                texels.iridescence += weight * plane.iridescence;
                texels.transmission += weight * plane.transmission;
#ifdef PARADISE_PBR_DIFFUSE_TRANSMISSION
                texels.diffuseTransmission += weight * plane.diffuseTransmission;
#endif
            }
        texels.clearcoatNormal = normalize(texels.clearcoatNormal);
        texels.anisotropyDirection = float3(worldToTangent(texels.anisotropyDirection, sampling), 0.0);
        return texels;
    }
    if (Featured && materialHasParallax())
        texels = readExtensionTexels<ShiftedMapping>(sampling, 0);
    else
        texels = readExtensionTexels<PlainMapping>(sampling, 0);
    texels.clearcoatNormal = tangentToWorld(texels.clearcoatNormal, sampling);
    return texels;
}

#endif // PARADISE_PBR_LAYERED_MATERIAL

/// All of the material's own textures at once: what sampleMaterialColor and sampleMaterialNormal would read, with one branch
/// on the mapping where each of them has its own (docs/development/rendering.md has what those cost).
MaterialTexels readMaterial(MaterialSampling sampling)
{
    MaterialTexels texels;
    if (materialIsTriplanar())
    {
        texels.baseColor = float4(0.0, 0.0, 0.0, 0.0);
        texels.metallicRoughness = float4(0.0, 0.0, 0.0, 0.0);
        texels.normal = float3(0.0, 0.0, 0.0);
        texels.occlusion = 0.0;
        texels.emissive = float3(0.0, 0.0, 0.0);
        [ForceUnroll]
        for (int axis = 0; axis < 3; axis++)
            if (sampling.weights[axis] > 0.0)
            {
                float weight = sampling.weights[axis];
                MaterialTexels plane = readTexels<PlanarMapping, true>(sampling, axis);
                texels.baseColor += weight * plane.baseColor;
                texels.metallicRoughness += weight * plane.metallicRoughness;
                texels.normal += weight * planeToWorld(plane.normal, sampling, axis);
                texels.occlusion += weight * plane.occlusion;
                texels.emissive += weight * plane.emissive;
            }
        texels.normal = normalize(texels.normal);
        return texels;
    }
    if (materialHasParallax())
        texels = readTexels<ShiftedMapping, true>(sampling, 0);
    else
        texels = readTexels<PlainMapping, true>(sampling, 0);
    texels.normal = tangentToWorld(texels.normal, sampling);
    return texels;
}

/// readMaterial for a material without a feature: none of their code.
MaterialTexels readPlainMaterial(MaterialSampling sampling)
{
    MaterialTexels texels = readTexels<PlainMapping, false>(sampling, 0);
    texels.normal = tangentToWorld(texels.normal, sampling);
    return texels;
}

#endif // PARADISE_PBR_EXTENDED_MATERIAL

#endif // PARADISE_PBR_MATERIAL_SAMPLING_SLANG
