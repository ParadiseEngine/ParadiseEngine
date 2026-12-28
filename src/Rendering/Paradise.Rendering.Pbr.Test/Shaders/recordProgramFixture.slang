// A whole program that reads its material, and a block and a texture of its own, through the accessors of shader API 6
// (Common/material.slang), so that it compiles bound here and, in recordProgramFixture.bindless.slang, to read records:
// its materials draw the same image both ways through the generated RecordProgramFixtureParameters (MaterialRecordTests).
#include "Common/pbrInstancing.slang"
#include "Common/materialParameters.slang"

struct Stripe
{
    [Default3(1.0, 1.0, 1.0)] float3 tint;
    [Range(0.0, 64.0)] float frequency;
};
materialParameterBlock(7, Stripe, stripe);
materialParameterTexture(8, stripeMap);

float4 shadeStripes(FragmentInput input)
{
    PbrSurface surface = resolvePbrSurfaceUnmasked(input);
    float wave = 0.5 + 0.5 * sin(input.objectPos.y * materialParameters(stripe).frequency);
    float3 map = materialTexture(stripeMap).Sample(baseColorSampler, input.texcoord).rgb;
    surface.emissive += materialParameters(stripe).tint * wave * map + materialUniforms().procColorA.rgb * 0.25;
    return shadeSurface(input, surface);
}

#ifndef PARADISE_PBR_BINDLESS_MATERIAL

[shader("vertex")]
VertexOutput vertexMain(VertexInput input)
{
    return pbrTransformVertex(input, float3(0));
}

[shader("vertex")]
VertexOutput vertexMainInstanced(VertexInput input, uint instanceId : SV_InstanceID)
{
    return pbrTransformVertexInstanced(input, instanceId);
}

[shader("fragment")]
float4 fragmentMain(FragmentInput input) : SV_Target
{
    return shadeStripes(input);
}

[shader("fragment")]
float4 fragmentMainInstanced(InstancedFragmentInput input) : SV_Target
{
    return shadeStripes(input.surface);
}

#else // PARADISE_PBR_BINDLESS_MATERIAL: the record program's entries

[shader("vertex")]
RecordVertexOutput vertexMain(VertexInput input, [[vk::location(MaterialRecordLocation)]] uint materialRecord : MATERIALRECORD,
    uint instanceId : SV_InstanceID)
{
    return pbrTransformVertexRecord(input, instanceId, materialRecord);
}

[shader("fragment")]
float4 fragmentMain(RecordFragmentInput input) : SV_Target
{
    selectMaterialRecord(input.materialRecord);
    return shadeStripes(input.surface);
}

#endif
