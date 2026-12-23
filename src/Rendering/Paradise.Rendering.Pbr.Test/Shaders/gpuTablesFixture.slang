// Decodes every record of GpuScene's packed tables into typed buffers, so a test can check both the
// records' layout (by reflection) and gpuTables.slang's decoding (by value).
#include "Common/gpuDriven.slang"

struct TablesFixtureUniforms
{
    GpuTableOffsets tables;
    uint4 counts; // x: meshes, y: levels, z: level groups, w: groups
};

[[vk::binding(0, 0)]] ConstantBuffer<TablesFixtureUniforms> cull;
[[vk::binding(1, 0)]] StructuredBuffer<uint4> tables;
[[vk::binding(2, 0)]] RWStructuredBuffer<GpuMesh> meshes;
[[vk::binding(3, 0)]] RWStructuredBuffer<GpuLevel> levels;
[[vk::binding(4, 0)]] RWStructuredBuffer<uint> levelGroups;
[[vk::binding(5, 0)]] RWStructuredBuffer<GpuGroup> groups;

#include "Common/gpuTables.slang"

[shader("compute")]
[numthreads(64, 1, 1)]
void decode(uint3 id : SV_DispatchThreadID)
{
    uint i = id.x;
    if (i < cull.counts.x) meshes[i] = gpuMesh(i);
    if (i < cull.counts.y) levels[i] = gpuLevel(i);
    if (i < cull.counts.z) levelGroups[i] = gpuLevelGroup(i);
    if (i < cull.counts.w) groups[i] = gpuGroup(i);
}
