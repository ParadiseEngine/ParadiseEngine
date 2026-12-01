// GPU-driven instances, camera view: lists every live instance slot the camera's frustum keeps in
// the groups of its level of detail, so each group draws with one indexed-indirect call whose first
// instance is the group's slice of the visible list. Instanced shaders then read
// instanceDraws[visible[id]]. Shadow views are culled by gpuShadowCull.slang.
#include "Common/gpuDriven.slang"

struct GpuCullUniforms
{
    float4x4 viewProj;
    uint4 counts; // x: instance slots, y: groups, z: views, w: visible slots per view
    uint4 tables; // where gpuTables.slang finds each table
    uint4 flags;  // x: frustum culling
};

[[vk::binding(0, 0)]] ConstantBuffer<GpuCullUniforms> cull;
[[vk::binding(1, 0)]] StructuredBuffer<GpuInstance> instances;
[[vk::binding(2, 0)]] StructuredBuffer<uint4> tables;
[[vk::binding(3, 0)]] RWStructuredBuffer<GpuInstanceDraw> instanceDraws;
// Indexed-indirect records, five words each, view-major: view * groups + group.
[[vk::binding(4, 0)]] RWStructuredBuffer<Atomic<uint>> arguments;
[[vk::binding(5, 0)]] RWStructuredBuffer<uint> visible;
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

void emit(uint view, uint slot, GpuInstance instance, GpuMesh mesh, uint level)
{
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

static const uint CameraView = 0;

[shader("compute")]
[numthreads(64, 1, 1)]
void cullCamera(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= cull.counts.x) return;
    GpuInstance instance = instances[id.x];
    if ((instance.flags & GpuInstanceLive) == 0) return;
    float4x4 mvp = mul(cull.viewProj, instanceDraws[id.x].model);
    instanceDraws[id.x].mvp = mvp;
    GpuMesh mesh = gpuMesh(instance.mesh);
    if (cull.flags.x != 0 && !gpuIntersectsFrustum(mesh.boundsMin.xyz, mesh.boundsMax.xyz, mvp)) return;
    emit(CameraView, id.x, instance, mesh, instance.levels & 0xFFFF);
}
