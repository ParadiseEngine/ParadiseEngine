// Subgroup arithmetic, ballot and broadcast: every lane writes its subgroup's sum, active count and first lane's value.

RWStructuredBuffer<uint4> subgroupResults;

[shader("compute")]
[numthreads(64, 1, 1)]
void subgroupMain(uint3 id : SV_DispatchThreadID)
{
    uint value = id.x + 1;
    subgroupResults[id.x] = uint4(WaveActiveSum(value), WaveActiveCountBits(true), WaveReadLaneFirst(value), WaveGetLaneCount());
}
