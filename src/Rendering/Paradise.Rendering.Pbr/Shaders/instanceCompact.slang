// Lists the instances occlusion culling kept in their batch's slice of visibleInstances, so one
// indexed-indirect draw per batch (firstInstance = the batch's first draw slot) draws exactly the
// survivors, each reading its own draw slot.
struct InstanceCompactUniforms { uint drawCount; };
static const uint NotBatched = 0xFFFFFFFF;
[[vk::binding(0, 0)]] ConstantBuffer<InstanceCompactUniforms> compact;
// The first draw slot of the batch each opaque draw belongs to, or NotBatched.
[[vk::binding(1, 0)]] StructuredBuffer<uint> batchStarts;
// Occlusion culling's per-draw indexed-indirect records; word 1 is the instance count, 0 or 1.
[[vk::binding(2, 0)]] StructuredBuffer<uint> drawArguments;
// One indexed-indirect record per batch, at its first draw slot; instance counts arrive as zero.
[[vk::binding(3, 0)]] RWStructuredBuffer<Atomic<uint>> batchArguments;
[[vk::binding(4, 0)]] RWStructuredBuffer<uint> visibleInstances;
[shader("compute")]
[numthreads(64, 1, 1)]
void compactInstances(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= compact.drawCount) return;
    uint first = batchStarts[id.x];
    if (first == NotBatched || drawArguments[id.x * 5 + 1] == 0) return;
    uint survivor = batchArguments[first * 5 + 1].add(1);
    visibleInstances[first + survivor] = id.x;
}
