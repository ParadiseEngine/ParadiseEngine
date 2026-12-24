#include "Common/pbrInstancing.slang"
#include "Common/depthPrime.slang"

[shader("vertex")]
VertexOutput vertexMain(VertexInput input, uint instanceId : SV_InstanceID)
{
    return pbrTransformVertexInstanced(input, instanceId);
}

[shader("vertex")]
VertexOutput vertexMainSkinned(VertexInputSkinned input, uint instanceId : SV_InstanceID)
{
    uint slot = pbrInstanceSlot(instanceId);
    DrawUniforms instance = instanceDraws[slot];
    float4x4 skin = float4x4(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1);
    if (instance.highlight.y >= 0.0 && dot(input.weights, float4(1, 1, 1, 1)) > 0.0001)
    {
        uint base = (uint)instance.highlight.y;
        skin = jointMatrices[base + (uint)input.joints.x] * input.weights.x
             + jointMatrices[base + (uint)input.joints.y] * input.weights.y
             + jointMatrices[base + (uint)input.joints.z] * input.weights.z
             + jointMatrices[base + (uint)input.joints.w] * input.weights.w;
    }
    VertexOutput output = pbrTransformVertex(mul(skin, float4(input.position, 1)).xyz,
        mul((float3x3)skin, input.normal), input.texcoord,
        float4(mul((float3x3)skin, input.tangent.xyz), input.tangent.w), instance);
    output.instanceDrawIndex = slot;
    return output;
}

[shader("vertex")]
VertexOutput vertexDepthPrime(VertexInput input, uint instanceId : SV_InstanceID)
{
    return depthPrimed(vertexMain(input, instanceId));
}

[shader("vertex")]
VertexOutput vertexDepthPrimeSkinned(VertexInputSkinned input, uint instanceId : SV_InstanceID)
{
    return depthPrimed(vertexMainSkinned(input, instanceId));
}

[shader("fragment")]
float4 fragmentMain(FragmentInput input) : SV_Target
{
    return shadePbr(input);
}

// fragmentMain for a material that is not alpha-masked: no discard (#506 item 8).
[shader("fragment")]
float4 fragmentMainUnmasked(FragmentInput input) : SV_Target
{
    return shadePbrUnmasked(input);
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
