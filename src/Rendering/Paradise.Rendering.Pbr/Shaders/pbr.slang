// Built-in PBR entry points over Common/pbrCore.slang. fragmentMain returns linear color for sRGB
// targets; fragmentMainSrgb applies the OETF for non-sRGB targets. Pick one encoding path per
// pipeline.

#include "Common/pbrCore.slang"
#include "Common/depthPrime.slang"

[shader("vertex")]
VertexOutput vertexMain(VertexInput input)
{
    return pbrTransformVertex(input, float3(0.0, 0.0, 0.0));
}

/// Blend one vertex by its four joint weights. Returns the bind-pose matrix (identity) when the
/// weights sum to nothing, preserving the bind-pose fallback — an unweighted vertex
/// otherwise collapses to the origin, which reads as an exploded mesh rather than a rigging bug.
/// SkinBounds.cs bounds the positions this blend and its twins (pbrInstanced, depthNormalPrepass,
/// shadow, motionVectors) produce, for culling: change its weights, threshold or indexing with it.
float4x4 skinMatrix(float4 joints, float4 weights)
{
    float total = weights.x + weights.y + weights.z + weights.w;
    if (total <= 0.0001 || draw.highlight.y < 0.0)
    {
        return float4x4(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1);
    }

    uint base = (uint)draw.highlight.y;
    return jointMatrices[base + (uint)joints.x] * weights.x
         + jointMatrices[base + (uint)joints.y] * weights.y
         + jointMatrices[base + (uint)joints.z] * weights.z
         + jointMatrices[base + (uint)joints.w] * weights.w;
}

/// Skinned twin of vertexMain. Skinning happens in OBJECT space, before mvp/model, so everything
/// downstream — including objectPos, which procedural materials ride — behaves exactly as it does
/// for a rigid mesh.
[shader("vertex")]
VertexOutput vertexMainSkinned(VertexInputSkinned input)
{
    float4x4 skin = skinMatrix(input.joints, input.weights);
    float3 position = mul(skin, float4(input.position, 1.0)).xyz;
    // 3x3 of the blended matrix for directions. A weighted sum of rigid transforms is not exactly
    // rigid, so this is only correct up to the non-uniform scale a blend can introduce; the shader
    // renormalizes in the fragment stage as it already does for interpolated normals.
    float3 normal = mul((float3x3)skin, input.normal);
    float3 tangent = mul((float3x3)skin, input.tangent.xyz);

    return pbrTransformVertex(position, normal, input.texcoord, float4(tangent, input.tangent.w));
}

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

// For *UnormSrgb swapchain formats: return linear, the hardware encodes on store.
[shader("fragment")]
float4 fragmentMain(FragmentInput input) : SV_Target
{
    return shadePbr(input);
}

// fragmentMain for an opaque material that is not alpha-masked: no discard, so early depth testing
// stays on (#506 item 8).
[shader("fragment")]
float4 fragmentMainUnmasked(FragmentInput input) : SV_Target
{
    return shadePbrUnmasked(input);
}

// For non-sRGB-only surfaces (e.g. D3D12 swapchains): encode in-shader.
[shader("fragment")]
float4 fragmentMainSrgb(FragmentInput input) : SV_Target
{
    float4 color = shadePbr(input);
    return float4(linearToSrgb(color.rgb), color.a);
}

#ifdef PARADISE_PBR_EXTENDED_MATERIAL
// Both for a material that uses detail maps, triplanar mapping or parallax: the ones above hold none of their code.
[shader("fragment")]
float4 fragmentMainFeatured(FragmentInput input) : SV_Target
{
    return shadePbrFeatured(input);
}

[shader("fragment")]
float4 fragmentMainUnmaskedFeatured(FragmentInput input) : SV_Target
{
    return shadePbrUnmaskedFeatured(input);
}
#endif
