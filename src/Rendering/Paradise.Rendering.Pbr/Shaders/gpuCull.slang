// GPU-driven instances: lists every live instance slot in the groups of its level of detail, per
// view, so each group draws with one indexed-indirect call whose first instance is the group's
// slice of that view's visible list. Instanced shaders then read instanceDraws[visible[id]].
#include "Common/gpuDriven.slang"

struct GpuCullUniforms
{
    float4x4 viewProj;
    uint4 counts; // x: instance slots, y: groups, z: views, w: visible slots per view
};

[[vk::binding(0, 0)]] ConstantBuffer<GpuCullUniforms> cull;
[[vk::binding(1, 0)]] StructuredBuffer<GpuInstance> instances;
[[vk::binding(2, 0)]] StructuredBuffer<GpuMesh> meshes;
[[vk::binding(3, 0)]] StructuredBuffer<GpuLevel> levels;
[[vk::binding(4, 0)]] StructuredBuffer<uint> levelGroups;
[[vk::binding(5, 0)]] StructuredBuffer<GpuGroup> groups;
[[vk::binding(6, 0)]] RWStructuredBuffer<GpuInstanceDraw> instanceDraws;
// Indexed-indirect records, five words each, view-major: view * groups + group.
[[vk::binding(7, 0)]] RWStructuredBuffer<Atomic<uint>> arguments;
[[vk::binding(8, 0)]] RWStructuredBuffer<uint> visible;

static const uint CameraView = 0;
static const uint ShadowView = 1;

[shader("compute")]
[numthreads(64, 1, 1)]
void resetArguments(uint3 id : SV_DispatchThreadID)
{
    uint groupCount = cull.counts.y;
    if (id.x >= groupCount * cull.counts.z) return;
    uint view = id.x / groupCount;
    GpuGroup group = groups[id.x - view * groupCount];
    uint record = id.x * 5;
    arguments[record].store(group.indexCount);
    arguments[record + 1].store(0);
    arguments[record + 2].store(group.firstIndex);
    arguments[record + 3].store((uint)group.baseVertex);
    arguments[record + 4].store(view * cull.counts.w + group.visibleOffset);
}

void emit(uint view, uint slot, GpuInstance instance, uint level)
{
    GpuMesh mesh = meshes[instance.mesh];
    if (level >= mesh.levelCount) return;
    GpuLevel lod = levels[mesh.firstLevel + level];
    uint first = (instance.flags & GpuInstanceMirrored) != 0 ? lod.mirroredFirstGroup : lod.firstGroup;
    for (uint i = 0; i < lod.groupCount; i++)
    {
        uint group = levelGroups[first + i];
        uint n = arguments[(view * cull.counts.y + group) * 5 + 1].add(1);
        visible[view * cull.counts.w + groups[group].visibleOffset + n] = slot;
    }
}

[shader("compute")]
[numthreads(64, 1, 1)]
void cullCamera(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= cull.counts.x) return;
    GpuInstance instance = instances[id.x];
    if ((instance.flags & GpuInstanceLive) == 0) return;
    instanceDraws[id.x].mvp = mul(cull.viewProj, instanceDraws[id.x].model);
    emit(CameraView, id.x, instance, instance.levels & 0xFFFF);
}

[shader("compute")]
[numthreads(64, 1, 1)]
void cullShadows(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= cull.counts.x) return;
    GpuInstance instance = instances[id.x];
    if ((instance.flags & GpuInstanceLive) == 0) return;
    emit(ShadowView, id.x, instance, instance.levels >> 16);
}
