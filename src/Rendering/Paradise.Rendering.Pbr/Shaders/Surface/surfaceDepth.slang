// The depth program of a surface shader, for the depth + normal prepass and the shadow casters of
// its draws that displace or are cut out: depthNormalPrepass.slang and shadow.slang over the
// game's vertex hook and opacity. The prepass binds the camera's draw uniforms and the shadow pass
// draw uniforms whose mvp is the light's, so one vertex path serves both.
#include "Surface/surfaceCommon.slang"

// The engine's own depth program of a stock material reads less than a whole surface (depthCoverage.slang).
// The extended one draws only materials whose features move their opacity.
#ifndef SURFACE_OPACITY
#ifdef PARADISE_PBR_EXTENDED_MATERIAL
#define SURFACE_OPACITY(input) surfaceOfExtended<true>(input).baseColor.a
#else
#define SURFACE_OPACITY(input) surfaceOf(input).baseColor.a
#endif
#endif

// The compact draws of an instanced batch, indexed by instance. pbrCore's `draw` holds binding 0,
// where the stock depth programs keep theirs.
[[vk::binding(3, 0)]]
StructuredBuffer<DrawUniforms> surfaceDepthDraws;

VertexOutput surfaceDepthVertex(VertexInput input, DrawUniforms instance)
{
    return surfaceTransform(surfaceDisplaced(surfaceVertex(input.position, input.normal, input.texcoord,
        input.tangent, frame.time.x)), instance);
}

VertexOutput surfaceDepthVertexSkinned(VertexInputSkinned input, DrawUniforms instance)
{
    float4x4 skin = surfaceSkin(input.joints, input.weights, instance.highlight.y);
    return surfaceTransform(surfaceDisplaced(surfaceSkinned(input, skin, frame.time.x)), instance);
}

[shader("vertex")]
VertexOutput vertexMain(VertexInput input)
{
    return surfaceDepthVertex(input, draw);
}

[shader("vertex")]
VertexOutput vertexMainSkinned(VertexInputSkinned input)
{
    return surfaceDepthVertexSkinned(input, draw);
}

[shader("vertex")]
VertexOutput vertexMainInstanced(VertexInput input, uint instanceId : SV_InstanceID)
{
    return surfaceDepthVertex(input, surfaceDepthDraws[instanceId]);
}

[shader("vertex")]
VertexOutput vertexMainSkinnedInstanced(VertexInputSkinned input, uint instanceId : SV_InstanceID)
{
    return surfaceDepthVertexSkinned(input, surfaceDepthDraws[instanceId]);
}

/// The prepass's normal: the geometric one, front-face corrected as the shading pass sees it.
float4 surfacePrepassNormal(SurfaceInput input)
{
    float3 n = normalize(input.worldNormal);
    return float4(input.isFrontFace ? n : -n, 1.0);
}

[shader("fragment")]
float4 fragmentMain(SurfaceInput input) : SV_Target
{
    return surfacePrepassNormal(input);
}

// Of the surface only its opacity is read here: what it does for the rest is dead code to the
// downstream compilers.
[shader("fragment")]
float4 fragmentCutout(SurfaceInput input) : SV_Target
{
    if (!materialCovers(SURFACE_OPACITY(input)))
        discard;
    return surfacePrepassNormal(input);
}

// Writes no colour: a shadow caster's depth survives only where the surface covers it.
[shader("fragment")]
void fragmentShadowCutout(SurfaceInput input)
{
    if (!materialCovers(SURFACE_OPACITY(input)))
        discard;
}
