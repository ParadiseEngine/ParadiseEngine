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

#endif // PARADISE_PBR_INSTANCING_SLANG
