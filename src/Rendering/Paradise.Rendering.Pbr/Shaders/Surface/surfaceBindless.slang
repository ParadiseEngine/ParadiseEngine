// The record program of a surface shader marked Bindless="true" (#604): what pbrBindless.slang is to pbrInstanced.slang.
// The GPU-driven path draws through it where the backend has bindless tables, reading each instance's material from its
// record, so the surface's file must read the material through the accessors (Common/material.slang). That path takes
// no surface with a vertex hook, so the vertices are the stock ones. SPIR-V alone.
#include "Surface/surfaceCommon.slang"
#include "Common/pbrInstancing.slang"

[shader("vertex")]
RecordVertexOutput vertexMain(VertexInput input, [[vk::location(MaterialRecordLocation)]] uint materialRecord : MATERIALRECORD,
    uint instanceId : SV_InstanceID)
{
    return pbrTransformVertexRecord(input, instanceId, materialRecord);
}

[shader("fragment")]
float4 fragmentMainUnmasked(RecordFragmentInput input) : SV_Target
{
    selectMaterialRecord(input.materialRecord);
    return shadeSurface(input.surface, surfaceOf(input.surface));
}

#ifdef PARADISE_PBR_EXTENDED_MATERIAL
[shader("fragment")]
float4 fragmentMainUnmaskedFeatured(RecordFragmentInput input) : SV_Target
{
    selectMaterialRecord(input.materialRecord);
    return shadeSurface(input.surface, surfaceOfExtended<true>(input.surface));
}
#endif
