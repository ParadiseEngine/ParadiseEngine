// A whole program whose block is larger than a record holds for a program's own (MaterialRecordParameterBytes): it
// compiles to read records too, in wideBlockFixture.bindless.slang, and registration with that record program leaves it
// on bind groups rather than refusing it (MaterialRecordTests).
#include "Common/pbrInstancing.slang"

struct Wide
{
    float4 rows[13];
    float last;
};
materialParameterBlock(7, Wide, wide);

float4 shadeWide(FragmentInput input)
{
    PbrSurface surface = resolvePbrSurfaceUnmasked(input);
    surface.emissive += materialParameters(wide).rows[12].rgb * materialParameters(wide).last;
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
    return shadeWide(input);
}

[shader("fragment")]
float4 fragmentMainInstanced(InstancedFragmentInput input) : SV_Target
{
    return shadeWide(input.surface);
}

#else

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
    return shadeWide(input.surface);
}

#endif
