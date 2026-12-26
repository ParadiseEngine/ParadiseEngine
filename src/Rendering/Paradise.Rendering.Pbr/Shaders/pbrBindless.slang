// pbrInstanced.slang for the GPU-driven path where the backend has bindless tables (#604): its rigid vertex entry and its
// fragment entries without the cutout, which is all that path draws, reading each instance's material from its record
// (Common/material.slang) so that one multi-draw spans materials. SPIR-V alone: WGSL has no unbounded texture array.
#define PARADISE_PBR_BINDLESS_MATERIAL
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
    return shadePbrUnmasked(input.surface);
}

#ifdef PARADISE_PBR_EXTENDED_MATERIAL
[shader("fragment")]
float4 fragmentMainUnmaskedFeatured(RecordFragmentInput input) : SV_Target
{
    selectMaterialRecord(input.materialRecord);
    return shadePbrUnmaskedFeatured(input.surface);
}
#endif
