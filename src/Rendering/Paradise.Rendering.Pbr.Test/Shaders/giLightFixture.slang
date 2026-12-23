[[vk::binding(3, 0)]] StructuredBuffer<int2> nodes;
int2 giLightWord(uint index) { return nodes[index]; }
#include "Common/giLights.slang"

// Words a query: how many lights the walk found, then their slots in the order it found them.
static const uint Words = 16;

[[vk::binding(0, 0)]] RWStructuredBuffer<uint> slots;
[[vk::binding(2, 0)]] StructuredBuffer<float4> positions;

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 id : SV_DispatchThreadID)
{
    uint node = 0;
    uint slot;
    uint count = 0;
    while (nextGiLight(positions[id.x].xyz, node, slot))
    {
        if (count + 1 < Words) slots[id.x * Words + 1 + count] = slot;
        count++;
    }
    slots[id.x * Words] = count;
}
