// GPU-driven shadow casters: lists every live instance slot each shadow view's frustum keeps in the
// groups of its shadow level of detail, one visible list and set of indexed-indirect records per
// view, independently of the camera's view. gpuCull.slang selected the shadow level this frame.
#include "Common/gpuDriven.slang"

struct ShadowCullUniforms
{
    uint4 counts; // x: instance slots, y: groups, z: views, w: visible slots per view
    uint4 tables; // where gpuTables.slang finds each table
    uint4 flags;  // x: frustum culling
};

[[vk::binding(0, 0)]] ConstantBuffer<ShadowCullUniforms> cull;
[[vk::binding(1, 0)]] StructuredBuffer<GpuInstance> instances;
[[vk::binding(2, 0)]] StructuredBuffer<uint4> tables;
[[vk::binding(3, 0)]] StructuredBuffer<GpuInstanceDraw> instanceDraws;
[[vk::binding(4, 0)]] StructuredBuffer<float4x4> viewProjections;
// Indexed-indirect records, five words each, view-major: view * groups + group.
[[vk::binding(5, 0)]] RWStructuredBuffer<Atomic<uint>> arguments;
[[vk::binding(6, 0)]] RWStructuredBuffer<uint> visible;
[[vk::binding(7, 0)]] StructuredBuffer<uint> lodStates;

#include "Common/gpuTables.slang"

[shader("compute")]
[numthreads(64, 1, 1)]
void resetArguments(uint3 id : SV_DispatchThreadID)
{
    uint groupCount = cull.counts.y;
    if (id.x >= groupCount * cull.counts.z) return;
    uint view = id.x / groupCount;
    GpuGroup group = gpuGroup(id.x - view * groupCount);
    uint record = id.x * 5;
    arguments[record].store(group.indexCount);
    arguments[record + 1].store(0);
    arguments[record + 2].store(group.firstIndex);
    arguments[record + 3].store((uint)group.baseVertex);
    arguments[record + 4].store(view * cull.counts.w + group.visibleOffset);
}

// One thread per instance slot (x) and shadow view (y).
[shader("compute")]
[numthreads(64, 1, 1)]
void cullShadowViews(uint3 id : SV_DispatchThreadID)
{
    uint slot = id.x;
    uint view = id.y;
    if (slot >= cull.counts.x || view >= cull.counts.z) return;
    GpuInstance instance = instances[slot];
    if ((instance.flags & GpuInstanceLive) == 0) return;
    GpuMesh mesh = gpuMesh(instance.mesh);
    if (cull.flags.x != 0
        && !gpuIntersectsFrustum(mesh.boundsMin.xyz, mesh.boundsMax.xyz, mul(viewProjections[view], instanceDraws[slot].model)))
        return;
    uint level = gpuLodShadow(lodStates[slot]);
    if (level >= mesh.levelCount) return;
    GpuLevel lod = gpuLevel(mesh.firstLevel + level);
    uint first = (instance.flags & GpuInstanceMirrored) != 0 ? lod.mirroredFirstGroup : lod.firstGroup;
    for (uint i = 0; i < lod.groupCount; i++)
    {
        uint group = gpuLevelGroup(first + i);
        uint n = arguments[(view * cull.counts.y + group) * 5 + 1].add(1);
        visible[view * cull.counts.w + gpuGroup(group).visibleOffset + n] = slot;
    }
}
