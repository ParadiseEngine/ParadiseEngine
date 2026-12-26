#ifndef PARADISE_PBR_INSTANCING_SLANG
#define PARADISE_PBR_INSTANCING_SLANG

#include "pbrCore.slang"

[[vk::binding(1, 0)]]
StructuredBuffer<DrawUniforms> instanceDraws;

// The instanceDraws slot each instance of a draw reads, indexed by SV_InstanceID (which includes
// the draw's first instance). The renderer fills it: consecutive slots for a CPU-batched run, the
// survivors of GPU culling otherwise, so a shader never indexes instanceDraws with SV_InstanceID.
[[vk::binding(2, 0)]]
StructuredBuffer<uint> visibleInstances;

// Keep interpolation attributes on the entry-only wrapper: Slang otherwise emits an invalid
// @interpolate without @location on the internal FragmentInput used by shading helpers.
struct InstancedFragmentInput
{
    FragmentInput surface;
    nointerpolation uint instanceDrawIndex : INSTANCEDRAWINDEX;
};

uint pbrInstanceSlot(uint instanceId)
{
    return visibleInstances[instanceId];
}

VertexOutput pbrTransformVertexInstanced(VertexInput input, uint instanceId)
{
    uint slot = pbrInstanceSlot(instanceId);
    VertexOutput output = pbrTransformVertex(input.position, input.normal, input.texcoord,
        input.tangent, instanceDraws[slot]);
    output.instanceDrawIndex = slot;
    return output;
}

// Instanced fragments must not read the ordinary single-draw uniform for model-space effects.
DrawUniforms pbrInstanceDraw(uint instanceDrawIndex)
{
    return instanceDraws[instanceDrawIndex];
}

#ifdef PARADISE_PBR_BINDLESS_MATERIAL

// A program that reads its materials from their records (material.slang) draws many materials in one call, so each
// instance says which record is its own: MaterialRecordLocation is a vertex input stepped per instance, which the
// renderer fills for every place of the visible list, and the vertex stage hands it to the fragments.
static const int MaterialRecordLocation = 4;

struct RecordVertexOutput
{
    VertexOutput surface;
    nointerpolation uint materialRecord : MATERIALRECORD;
};

/// What a fragment entry of such a program takes: it calls selectMaterialRecord(input.materialRecord) before it reads
/// the material, then shades input.surface.
struct RecordFragmentInput
{
    FragmentInput surface;
    nointerpolation uint instanceDrawIndex : INSTANCEDRAWINDEX;
    nointerpolation uint materialRecord : MATERIALRECORD;
};

RecordVertexOutput pbrTransformVertexRecord(VertexInput input, uint instanceId, uint materialRecord)
{
    RecordVertexOutput output;
    output.surface = pbrTransformVertexInstanced(input, instanceId);
    output.materialRecord = materialRecord;
    return output;
}

#endif // PARADISE_PBR_BINDLESS_MATERIAL

#endif // PARADISE_PBR_INSTANCING_SLANG
