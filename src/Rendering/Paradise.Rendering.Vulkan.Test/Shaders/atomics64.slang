// 64-bit atomics on a storage buffer: every thread adds a value past 32 bits and records the largest.

RWStructuredBuffer<uint64_t> atomicTotals;

[shader("compute")]
[numthreads(64, 1, 1)]
void atomicMain(uint3 id : SV_DispatchThreadID)
{
    uint64_t value = (uint64_t(1) << 33) + id.x;
    InterlockedAdd(atomicTotals[0], value);
    InterlockedMax(atomicTotals[1], value);
}
