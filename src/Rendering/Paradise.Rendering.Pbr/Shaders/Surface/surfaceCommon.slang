// What the generated programs of a surface shader share: the vertex hook applied to a vertex, the
// skinning blends of the stock programs, and the surface resolved for a fragment. Each program's
// template includes it after the game's file (see SlangSurfaceShaders.targets).
#ifndef PARADISE_SURFACE_COMMON_SLANG
#define PARADISE_SURFACE_COMMON_SLANG

#include "Common/surfaceShader.slang"

SurfaceVertex surfaceVertex(float3 position, float3 normal, float2 texcoord, float4 tangent, float time)
{
    SurfaceVertex v;
    v.position = position;
    v.normal = normal;
    v.tangent = tangent;
    v.texcoord = texcoord;
    v.time = time;
    return v;
}

/// The vertex after the game's hook. The build defines PARADISE_SURFACE_DISPLACES where the file
/// has one; without it the stock vertex passes through untouched, so the programs compute exactly
/// what the stock ones do.
SurfaceVertex surfaceDisplaced(SurfaceVertex v)
{
#ifdef PARADISE_SURFACE_DISPLACES
    displace(v);
#endif
    return v;
}

/// The surface of a fragment: the stock one, then the game's.
#ifndef PARADISE_PBR_EXTENDED_MATERIAL
PbrSurface surfaceOf(SurfaceInput input)
{
    PbrSurface s = resolvePbrSurfaceUnmasked(input);
    surface(input, s);
    return s;
}
#else
/// Featured is whether the material may use a feature (resolveExtendedSurface).
PbrSurface surfaceOfExtended<let Featured : bool>(SurfaceInput input)
{
    PbrSurface s = resolveExtendedSurface<Featured>(input);
    // The lighting takes the fragment's own, whatever else the surface resolves.
    float transmission = resolvedTransmission;
    surface(input, s);
    resolvedTransmission = transmission;
    return s;
}

PbrSurface surfaceOf(SurfaceInput input)
{
    return surfaceOfExtended<false>(input);
}
#endif

/// pbr.slang's skinMatrix: the bind pose below a weight sum of 0.0001 or without a palette.
float4x4 surfaceSkin(float4 joints, float4 weights, float paletteBase)
{
    float total = weights.x + weights.y + weights.z + weights.w;
    if (total <= 0.0001 || paletteBase < 0.0)
    {
        return float4x4(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1);
    }

    uint base = (uint)paletteBase;
    return jointMatrices[base + (uint)joints.x] * weights.x
         + jointMatrices[base + (uint)joints.y] * weights.y
         + jointMatrices[base + (uint)joints.z] * weights.z
         + jointMatrices[base + (uint)joints.w] * weights.w;
}

/// pbrInstanced.slang's blend, which tests its weights by a dot product.
float4x4 surfaceSkinInstanced(float4 joints, float4 weights, float paletteBase)
{
    float4x4 skin = float4x4(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1);
    if (paletteBase >= 0.0 && dot(weights, float4(1, 1, 1, 1)) > 0.0001)
    {
        uint base = (uint)paletteBase;
        skin = jointMatrices[base + (uint)joints.x] * weights.x
             + jointMatrices[base + (uint)joints.y] * weights.y
             + jointMatrices[base + (uint)joints.z] * weights.z
             + jointMatrices[base + (uint)joints.w] * weights.w;
    }
    return skin;
}

/// A skinned vertex posed by <paramref name="skin"/>, as the stock skinned entries pose it.
SurfaceVertex surfaceSkinned(VertexInputSkinned input, float4x4 skin, float time)
{
    return surfaceVertex(mul(skin, float4(input.position, 1.0)).xyz, mul((float3x3)skin, input.normal),
        input.texcoord, float4(mul((float3x3)skin, input.tangent.xyz), input.tangent.w), time);
}

VertexOutput surfaceTransform(SurfaceVertex v, DrawUniforms instance)
{
    return pbrTransformVertex(v.position, v.normal, v.texcoord, v.tangent, instance);
}

#endif // PARADISE_SURFACE_COMMON_SLANG
