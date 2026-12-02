// GPU-driven draws with an indirect count (SupportsMultiDrawIndirectCount): for each view and segment
// (consecutive groups every pass draws with one pipeline, material and pair of buffers), copies the
// segment's records that draw instances to its front, in group order, and writes how many there are,
// so a count draw skips the groups the cull left empty. gpuCull.slang wrote the records.

struct CompactUniforms
{
    uint4 counts; // x: groups, y: views, z: segments
};

[[vk::binding(0, 0)]] ConstantBuffer<CompactUniforms> compact;
// Indexed-indirect records, five words each, view-major: view * groups + group.
[[vk::binding(1, 0)]] StructuredBuffer<uint> culledArguments;
// x: a segment's first group, y: its group count.
[[vk::binding(2, 0)]] StructuredBuffer<uint2> segments;
// Laid out as culledArguments; each segment's drawing records first.
[[vk::binding(3, 0)]] RWStructuredBuffer<uint> countedArguments;
// One count per view and segment: view * segments + segment.
[[vk::binding(4, 0)]] RWStructuredBuffer<uint> drawCounts;

[shader("compute")]
[numthreads(64, 1, 1)]
void compactArguments(uint3 id : SV_DispatchThreadID)
{
    uint segmentCount = compact.counts.z;
    if (id.x >= segmentCount * compact.counts.y) return;
    uint view = id.x / segmentCount;
    uint segment = id.x - view * segmentCount;
    uint2 range = segments[segment];
    uint first = view * compact.counts.x + range.x;
    uint kept = 0;
    for (uint i = 0; i < range.y; i++)
    {
        uint source = (first + i) * 5;
        if (culledArguments[source + 1] == 0) continue;
        uint target = (first + kept) * 5;
        for (uint word = 0; word < 5; word++) countedArguments[target + word] = culledArguments[source + word];
        kept++;
    }
    drawCounts[view * segmentCount + segment] = kept;
}
