// The main-pass program of a surface shader: pbr.slang's and pbrInstanced.slang's entry points over
// the game's surface and vertex hook, under the same names, with an "Instanced" suffix for the
// instanced ones. A surface that changes nothing computes what the stock program does.
#include "Surface/surfaceCommon.slang"
#include "Common/pbrInstancing.slang"
#include "Common/depthPrime.slang"

[shader("vertex")]
VertexOutput vertexMain(VertexInput input)
{
#ifdef PARADISE_SURFACE_DISPLACES
    return surfaceTransform(surfaceDisplaced(surfaceVertex(input.position, input.normal, input.texcoord,
        input.tangent, frame.time.x)), draw);
#else
    return pbrTransformVertex(input, float3(0.0, 0.0, 0.0));
#endif
}

[shader("vertex")]
VertexOutput vertexMainSkinned(VertexInputSkinned input)
{
    float4x4 skin = surfaceSkin(input.joints, input.weights, draw.highlight.y);
    return surfaceTransform(surfaceDisplaced(surfaceSkinned(input, skin, frame.time.x)), draw);
}

[shader("vertex")]
VertexOutput vertexMainInstanced(VertexInput input, uint instanceId : SV_InstanceID)
{
#ifdef PARADISE_SURFACE_DISPLACES
    uint slot = pbrInstanceSlot(instanceId);
    VertexOutput output = surfaceTransform(surfaceDisplaced(surfaceVertex(input.position, input.normal,
        input.texcoord, input.tangent, frame.time.x)), instanceDraws[slot]);
    output.instanceDrawIndex = slot;
    return output;
#else
    return pbrTransformVertexInstanced(input, instanceId);
#endif
}

[shader("vertex")]
VertexOutput vertexMainSkinnedInstanced(VertexInputSkinned input, uint instanceId : SV_InstanceID)
{
    uint slot = pbrInstanceSlot(instanceId);
    DrawUniforms instance = instanceDraws[slot];
    float4x4 skin = surfaceSkinInstanced(input.joints, input.weights, instance.highlight.y);
    VertexOutput output = surfaceTransform(surfaceDisplaced(surfaceSkinned(input, skin, frame.time.x)), instance);
    output.instanceDrawIndex = slot;
    return output;
}

// Depth priming of a displacing surface's draws: the shading transform with depth pushed back, as
// depthPrime.slang does for the stock program. A surface that does not displace primes with the
// stock program.
[shader("vertex")]
VertexOutput vertexDepthPrime(VertexInput input)
{
    return depthPrimed(vertexMain(input));
}

[shader("vertex")]
VertexOutput vertexDepthPrimeSkinned(VertexInputSkinned input)
{
    return depthPrimed(vertexMainSkinned(input));
}

[shader("vertex")]
VertexOutput vertexDepthPrimeInstanced(VertexInput input, uint instanceId : SV_InstanceID)
{
    return depthPrimed(vertexMainInstanced(input, instanceId));
}

[shader("vertex")]
VertexOutput vertexDepthPrimeSkinnedInstanced(VertexInputSkinned input, uint instanceId : SV_InstanceID)
{
    return depthPrimed(vertexMainSkinnedInstanced(input, instanceId));
}

// For blended and alpha-masked materials: a masked one is discarded where the surface's opacity is
// below its cutoff, before it is lit.
[shader("fragment")]
float4 fragmentMain(SurfaceInput input) : SV_Target
{
    return shadeSurfaceMasked(input, surfaceOf(input));
}

// For opaque materials that are not alpha-masked: no discard, so early depth testing stays on.
[shader("fragment")]
float4 fragmentMainUnmasked(SurfaceInput input) : SV_Target
{
    return shadeSurface(input, surfaceOf(input));
}

#ifdef PARADISE_PBR_EXTENDED_MATERIAL
// Both for a material that uses detail maps, triplanar mapping or parallax: the ones above hold none of their code.
[shader("fragment")]
float4 fragmentMainFeatured(SurfaceInput input) : SV_Target
{
    return shadeSurfaceMasked(input, surfaceOfExtended<true>(input));
}

[shader("fragment")]
float4 fragmentMainUnmaskedFeatured(SurfaceInput input) : SV_Target
{
    return shadeSurface(input, surfaceOfExtended<true>(input));
}
#endif
