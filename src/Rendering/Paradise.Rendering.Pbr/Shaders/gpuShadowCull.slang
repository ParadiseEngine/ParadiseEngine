// GPU-driven shadow casters: lists every live instance slot each shadow view's frustum keeps in the
// groups of its shadow level of detail, one visible list and set of indexed-indirect records per
// view, independently of the camera's view. gpuCull.slang selected the shadow level this frame.
#include "Common/gpuDriven.slang"

struct ShadowCullUniforms
{
    uint slots;           // instance slots
    uint groups;
    uint views;
    uint visibleCapacity; // visible slots per view
    GpuTableOffsets tables;
    uint frustumCulling;
    float minTexels;   // PbrVisibility.MinShadowTexels, or 0 to leave out nothing for its size
    float hysteresis;
    uint frame;        // GpuInstance.firstFrame of a slot filled this frame
    uint smallWords;   // words of a view's row in smallSlots
    uint countCulled;
};

struct ShadowCullView
{
    float4x4 viewProj;
    float texelScale;  // LodSelection.PixelScale in the view's texels
    uint smallRow;     // the view's row in smallSlots, which it keeps from frame to frame
    uint remembers;    // whether the row holds what the view last decided
    uint local;        // a spot light's or a point light's face, not a cascade
};

[[vk::binding(0, 0)]] ConstantBuffer<ShadowCullUniforms> cull;
[[vk::binding(1, 0)]] StructuredBuffer<GpuInstance> instances;
[[vk::binding(2, 0)]] StructuredBuffer<uint4> tables;
[[vk::binding(3, 0)]] StructuredBuffer<GpuInstanceDraw> instanceDraws;
[[vk::binding(4, 0)]] StructuredBuffer<ShadowCullView> cullViews;
// Indexed-indirect records, five words each, view-major: view * groups + shadowRecord(group). Then the counts of
// what cascades left out for the frustum and for its size, and what local views did.
[[vk::binding(5, 0)]] RWStructuredBuffer<Atomic<uint>> arguments;
[[vk::binding(6, 0)]] RWStructuredBuffer<uint> visible;
[[vk::binding(7, 0)]] StructuredBuffer<uint> lodStates;
// A bit a slot in a row a view: the slots the view left out for their size, in the frustum.
[[vk::binding(8, 0)]] RWStructuredBuffer<Atomic<uint>> smallSlots;

#include "Common/gpuTables.slang"

// A group's place among each view's records (GpuScene.ShadowOrder), packed four to a uint4 after the groups.
uint shadowRecord(uint group)
{
    return tables[cull.tables.groups + cull.groups + group / 4][group % 4];
}

[shader("compute")]
[numthreads(64, 1, 1)]
void resetArguments(uint3 id : SV_DispatchThreadID)
{
    uint groupCount = cull.groups;
    if (id.x == 0)
    {
        for (uint count = 0; count < 4; count++) arguments[groupCount * cull.views * 5 + count].store(0);
    }
    if (id.x >= groupCount * cull.views) return;
    uint view = id.x / groupCount;
    uint index = id.x - view * groupCount;
    GpuGroup group = gpuGroup(index);
    uint record = (view * groupCount + shadowRecord(index)) * 5;
    arguments[record].store(group.indexCount);
    arguments[record + 1].store(0);
    arguments[record + 2].store(group.firstIndex);
    arguments[record + 3].store((uint)group.baseVertex);
    arguments[record + 4].store(view * cull.visibleCapacity + group.visibleOffset);
}

// Whether the view leaves the slot out for its size, which the slot's bit then remembers.
bool tooSmall(ShadowCullView view, uint slot, GpuInstance instance, GpuMesh mesh, float4x4 model, bool inside)
{
    uint word = view.smallRow * cull.smallWords + slot / 32;
    uint bit = 1u << (slot % 32);
    bool was = (smallSlots[word].load() & bit) != 0;
    bool small = inside && (instance.flags & GpuInstanceAnySize) == 0
        && gpuTooSmall(mesh, model, view.viewProj, view.texelScale, cull.minTexels, cull.hysteresis,
            view.remembers != 0 && instance.firstFrame != cull.frame, was);
    if (small && !was) smallSlots[word].or(bit);
    else if (!small && was) smallSlots[word].and(~bit);
    return small;
}

// One thread per instance slot (x) and shadow view (y).
[shader("compute")]
[numthreads(64, 1, 1)]
void cullShadowViews(uint3 id : SV_DispatchThreadID)
{
    uint slot = id.x;
    uint view = id.y;
    if (slot >= cull.slots || view >= cull.views) return;
    GpuInstance instance = instances[slot];
    if ((instance.flags & GpuInstanceLive) == 0) return;
    GpuMesh mesh = gpuMesh(instance.mesh);
    ShadowCullView cullView = cullViews[view];
    float4x4 model = instanceDraws[slot].model;
    bool inside = cull.frustumCulling == 0
        || gpuIntersectsFrustum(mesh.boundsMin.xyz, mesh.boundsMax.xyz, mul(cullView.viewProj, model));
    bool small = cull.minTexels > 0.0 && tooSmall(cullView, slot, instance, mesh, model, inside);
    bool drawn = inside && !small;
    if (!drawn && cull.countCulled == 0) return;
    uint level = gpuLodShadow(lodStates[slot]);
    if (level >= mesh.levelCount) return;
    GpuLevel lod = gpuLevel(mesh.firstLevel + level);
    if (!drawn)
    {
        arguments[cull.groups * cull.views * 5 + cullView.local * 2 + (small ? 1 : 0)].add(lod.groupCount);
        return;
    }
    uint first = (instance.flags & GpuInstanceMirrored) != 0 ? lod.mirroredFirstGroup : lod.firstGroup;
    for (uint i = 0; i < lod.groupCount; i++)
    {
        uint group = gpuLevelGroup(first + i);
        uint n = arguments[(view * cull.groups + shadowRecord(group)) * 5 + 1].add(1);
        visible[view * cull.visibleCapacity + gpuGroup(group).visibleOffset + n] = slot;
    }
}
