// Gathers the instances occlusion culling kept into their batch's slice, so one indexed-indirect
// draw per batch (firstInstance = the batch's first draw slot) draws exactly the survivors.
struct InstanceCompactUniforms { uint drawCount; uint drawWords; uint2 padding; };
static const uint NotBatched = 0xFFFFFFFF;
[[vk::binding(0, 0)]] ConstantBuffer<InstanceCompactUniforms> compact;
// The first draw slot of the batch each opaque draw belongs to, or NotBatched.
[[vk::binding(1, 0)]] StructuredBuffer<uint> batchStarts;
// Occlusion culling's per-draw indexed-indirect records; word 1 is the instance count, 0 or 1.
[[vk::binding(2, 0)]] StructuredBuffer<uint> drawArguments;
[[vk::binding(3, 0)]] StructuredBuffer<uint> instances;
// One indexed-indirect record per batch, at its first draw slot; instance counts arrive as zero.
[[vk::binding(4, 0)]] RWStructuredBuffer<Atomic<uint>> batchArguments;
[[vk::binding(5, 0)]] RWStructuredBuffer<uint> culledInstances;
[shader("compute")]
[numthreads(64, 1, 1)]
void compactInstances(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= compact.drawCount) return;
    uint first = batchStarts[id.x];
    if (first == NotBatched || drawArguments[id.x * 5 + 1] == 0) return;
    uint survivor = batchArguments[first * 5 + 1].add(1);
    uint source = id.x * compact.drawWords;
    uint target = (first + survivor) * compact.drawWords;
    for (uint word = 0; word < compact.drawWords; word++)
        culledInstances[target + word] = instances[source + word];
}
