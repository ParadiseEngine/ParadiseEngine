// GPU-driven instances, camera view: selects every live instance slot's levels of detail, as
// LodSelection does on the CPU, and lists each slot the camera's frustum keeps in the groups of its
// level, so each group draws with one indexed-indirect call whose first instance is the group's
// slice of the visible list. Instanced shaders then read instanceDraws[visible[id]]. Shadow views
// are culled by gpuShadowCull.slang, at the shadow level selected here.
#include "Common/gpuDriven.slang"

struct GpuCullUniforms
{
    float4x4 viewProj;
    uint4 counts; // x: instance slots, y: groups, z: views, w: visible slots per view
    uint4 tables; // where gpuTables.slang finds each table
    float4 lod;   // x: PbrLod.Bias, y: PbrLod.ShadowBias, z: hysteresis, w: the projection's Y scale
    uint4 flags;  // x: frustum culling, y: PbrLod.ForcedLevel, or NoForcedLevel
};

[[vk::binding(0, 0)]] ConstantBuffer<GpuCullUniforms> cull;
[[vk::binding(1, 0)]] StructuredBuffer<GpuInstance> instances;
[[vk::binding(2, 0)]] StructuredBuffer<uint4> tables;
[[vk::binding(3, 0)]] RWStructuredBuffer<GpuInstanceDraw> instanceDraws;
// Indexed-indirect records, five words each, view-major: view * groups + group.
[[vk::binding(4, 0)]] RWStructuredBuffer<Atomic<uint>> arguments;
[[vk::binding(5, 0)]] RWStructuredBuffer<uint> visible;
[[vk::binding(6, 0)]] RWStructuredBuffer<uint> lodStates;

#include "Common/gpuTables.slang"

static const uint CameraView = 0;
static const uint NoForcedLevel = 0xFFFFFFFF;
// Larger than any level's threshold: LodSelection's infinite size, which keeps level 0.
static const float UnboundedSize = 3.0e38;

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

// LodSelection.ScreenSize: level 0's projected diameter over the view height.
float screenSize(GpuMesh mesh, float4x4 model)
{
    float3 center = mul(model, float4(mesh.lodSphere.xyz, 1.0)).xyz;
    float3 x = float3(model[0][0], model[1][0], model[2][0]);
    float3 y = float3(model[0][1], model[1][1], model[2][1]);
    float3 z = float3(model[0][2], model[1][2], model[2][2]);
    float scale = sqrt(max(dot(x, x), max(dot(y, y), dot(z, z))));
    float w = mul(cull.viewProj, float4(center, 1.0)).w;
    if (!(w > 1e-6)) return UnboundedSize;
    return mesh.lodSphere.w * scale * abs(cull.lod.w) / w;
}

// LodSelection.Level: leaves previous only once size is past a threshold by the hysteresis band.
uint lodLevel(GpuMesh mesh, float size, uint previous, float hysteresis)
{
    uint coarsest = mesh.levelCount - 1;
    uint level = min(previous, coarsest);
    while (level < coarsest && size < gpuLevel(mesh.firstLevel + level + 1).screenSize * (1.0 - hysteresis)) level++;
    while (level > 0 && size >= gpuLevel(mesh.firstLevel + level).screenSize * (1.0 + hysteresis)) level--;
    return level;
}

uint selectLevels(uint slot, GpuInstance instance, GpuMesh mesh, float4x4 model)
{
    if (cull.flags.y != NoForcedLevel)
    {
        uint forced = min(cull.flags.y, mesh.levelCount - 1);
        return gpuLodState(forced, forced);
    }
    float size = screenSize(mesh, model) * cull.lod.x * instance.lodBias;
    float shadowSize = size * cull.lod.y;
    float hysteresis = cull.lod.z;
    uint previous = lodStates[slot];
    uint camera;
    uint shadow;
    if (previous == GpuLodUnset)
    {
        camera = lodLevel(mesh, size, 0, 0.0);
        shadow = lodLevel(mesh, shadowSize, 0, 0.0);
        hysteresis = 0.0;
    }
    else
    {
        camera = gpuLodCamera(previous);
        shadow = gpuLodShadow(previous);
    }
    return gpuLodState(lodLevel(mesh, size, camera, hysteresis), lodLevel(mesh, shadowSize, shadow, hysteresis));
}

[shader("compute")]
[numthreads(64, 1, 1)]
void cullCamera(uint3 id : SV_DispatchThreadID)
{
    uint slot = id.x;
    if (slot >= cull.counts.x) return;
    GpuInstance instance = instances[slot];
    if ((instance.flags & GpuInstanceLive) == 0) return;
    float4x4 model = instanceDraws[slot].model;
    float4x4 mvp = mul(cull.viewProj, model);
    instanceDraws[slot].mvp = mvp;
    GpuMesh mesh = gpuMesh(instance.mesh);
    uint state = selectLevels(slot, instance, mesh, model);
    lodStates[slot] = state;
    if (cull.flags.x != 0 && !gpuIntersectsFrustum(mesh.boundsMin.xyz, mesh.boundsMax.xyz, mvp)) return;
    uint level = gpuLodCamera(state);
    if (level >= mesh.levelCount) return;
    GpuLevel lod = gpuLevel(mesh.firstLevel + level);
    uint first = (instance.flags & GpuInstanceMirrored) != 0 ? lod.mirroredFirstGroup : lod.firstGroup;
    for (uint i = 0; i < lod.groupCount; i++)
    {
        uint group = gpuLevelGroup(first + i);
        uint n = arguments[(CameraView * cull.counts.y + group) * 5 + 1].add(1);
        visible[CameraView * cull.counts.w + gpuGroup(group).visibleOffset + n] = slot;
    }
}
