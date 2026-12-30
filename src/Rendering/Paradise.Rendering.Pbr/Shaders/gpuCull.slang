// GPU-driven instances, camera view: selects every live instance slot's levels of detail, as
// LodSelection does on the CPU, and lists each slot the camera's frustum keeps in the groups of its
// level, so each group draws with one indexed-indirect call whose first instance is the group's
// slice of the visible list. Instanced shaders then read instanceDraws[visible[id]]. Shadow views
// are culled by gpuShadowCull.slang, at the shadow level selected here.
//
// With occlusion, two phases split the camera's shading draws. cullCamera lists the slots that were
// visible last frame (FirstPhaseView), which depth priming draws; the depth pyramid is built from
// that depth; cullOcclusion then tests every slot in the frustum against it and lists the visible
// ones not drawn yet (SecondPhaseView), remembering who was visible for the next frame.
#include "Common/gpuDriven.slang"

struct GpuCullUniforms
{
    float4x4 viewProj;
    uint slots;           // instance slots
    uint groups;
    uint views;
    uint visibleCapacity; // visible slots per view
    GpuTableOffsets tables;
    float4 lod;           // x: PbrLod.Bias, y: PbrLod.ShadowBias, z: hysteresis, w: the projection's Y scale
    // x: LodSelection.PixelScale, y: LodSelection.DepthPerUnit, z: PbrLod.MaxErrorPixels,
    // w: PbrVisibility.MinScreenPixels, or 0 to leave out nothing for its size
    float4 lodError;
    uint frustumCulling;
    uint forcedLevel;     // PbrLod.ForcedLevel, or NoForcedLevel
    uint occlusion;
    uint pyramidLevels;
    uint width;
    uint height;
    uint tilesX;          // level-0 pyramid texels across
    uint tilesY;          // and down
    uint countCulled;
    uint remembersSmall;  // whether GpuLodSmall holds the last frame's decisions
};

[[vk::binding(0, 0)]] ConstantBuffer<GpuCullUniforms> cull;
[[vk::binding(1, 0)]] StructuredBuffer<GpuInstance> instances;
[[vk::binding(2, 0)]] StructuredBuffer<uint4> tables;
[[vk::binding(3, 0)]] RWStructuredBuffer<GpuInstanceDraw> instanceDraws;
// Indexed-indirect records, five words each, view-major: view * groups + group. Then a count for each PbrCullReason.
[[vk::binding(4, 0)]] RWStructuredBuffer<Atomic<uint>> arguments;
[[vk::binding(5, 0)]] RWStructuredBuffer<uint> visible;
[[vk::binding(6, 0)]] RWStructuredBuffer<uint> lodStates;
// gpuDepthPyramid.slang's levels, read by cullOcclusion only.
[[vk::binding(7, 0)]] StructuredBuffer<float> pyramid;

#include "Common/gpuTables.slang"

// Every slot the frustum keeps: the prepass and motion vectors, and the shading passes without occlusion.
static const uint CameraView = 0;
static const uint FirstPhaseView = 1;
static const uint SecondPhaseView = 2;
static const uint NoForcedLevel = 0xFFFFFFFF;
// Visibility.DepthBias: a bound's nearest depth is pushed nearer so its own surface never hides it.
static const float DepthBias = 0.00002;
// Larger than any level's threshold: LodSelection's infinite size, which keeps level 0.
static const float UnboundedSize = 3.0e38;

static const uint CulledByFrustum = 0;
static const uint CulledBySize = 1;
static const uint CulledByOcclusion = 2;

// Counts the draws a slot would have made at a level, one a group, which reason left out.
void countCulled(GpuMesh mesh, uint level, uint reason)
{
    if (cull.countCulled == 0 || level >= mesh.levelCount) return;
    arguments[cull.groups * cull.views * 5 + reason].add(gpuLevel(mesh.firstLevel + level).groupCount);
}

[shader("compute")]
[numthreads(64, 1, 1)]
void resetArguments(uint3 id : SV_DispatchThreadID)
{
    uint groupCount = cull.groups;
    if (id.x == 0)
    {
        for (uint reason = 0; reason < 3; reason++) arguments[groupCount * cull.views * 5 + reason].store(0);
    }
    if (id.x >= groupCount * cull.views) return;
    uint view = id.x / groupCount;
    GpuGroup group = gpuGroup(id.x - view * groupCount);
    uint record = id.x * 5;
    arguments[record].store(group.indexCount);
    arguments[record + 1].store(0);
    arguments[record + 2].store(group.firstIndex);
    arguments[record + 3].store((uint)group.baseVertex);
    arguments[record + 4].store(view * cull.visibleCapacity + group.visibleOffset);
}

// LodSelection.ScreenSize: level 0's projected diameter over the view height.
float screenSize(GpuMesh mesh, float4x4 model)
{
    float3 center = mul(model, float4(mesh.lodSphere.xyz, 1.0)).xyz;
    float w = mul(cull.viewProj, float4(center, 1.0)).w;
    if (!(w > 1e-6)) return UnboundedSize;
    return mesh.lodSphere.w * gpuLargestScale(model) * abs(cull.lod.w) / w;
}

// LodSelection.PixelsPerUnit: the most pixels a length of one, in the mesh's units, covers in its sphere.
float pixelsPerUnit(GpuMesh mesh, float4x4 model)
{
    float3 center = mul(model, float4(mesh.lodSphere.xyz, 1.0)).xyz;
    float scale = gpuLargestScale(model);
    float nearest = mul(cull.viewProj, float4(center, 1.0)).w - mesh.lodSphere.w * scale * cull.lodError.y;
    if (!(nearest > 1e-6)) return UnboundedSize;
    return scale * cull.lodError.x / nearest;
}

// LodSelection.Level: leaves previous only once size is past a threshold by the hysteresis band.
uint lodLevel(GpuMesh mesh, float size, uint previous, float hysteresis)
{
    uint coarsest = mesh.levelCount - 1;
    uint level = min(previous, coarsest);
    while (level < coarsest && size < gpuLevel(mesh.firstLevel + level + 1).threshold * (1.0 - hysteresis)) level++;
    while (level > 0 && size >= gpuLevel(mesh.firstLevel + level).threshold * (1.0 + hysteresis)) level--;
    return level;
}

// LodSelection.LevelByError: the coarsest level whose error covers at most PbrLod.MaxErrorPixels.
uint lodLevelByError(GpuMesh mesh, float unitPixels, uint previous, float hysteresis)
{
    uint coarsest = mesh.levelCount - 1;
    uint level = min(previous, coarsest);
    float most = cull.lodError.z;
    while (level < coarsest && gpuLevel(mesh.firstLevel + level + 1).threshold * unitPixels <= most * (1.0 - hysteresis)) level++;
    while (level > 0 && gpuLevel(mesh.firstLevel + level).threshold * unitPixels > most * (1.0 + hysteresis)) level--;
    return level;
}

uint selectLevelsByError(uint previous, GpuInstance instance, GpuMesh mesh, float4x4 model)
{
    float unitPixels = pixelsPerUnit(mesh, model);
    if (unitPixels >= UnboundedSize) return gpuLodState(0, 0);
    unitPixels *= cull.lod.x * instance.lodBias;
    bool remembered = previous != GpuLodUnset;
    float hysteresis = remembered ? cull.lod.z : 0.0;
    return gpuLodState(lodLevelByError(mesh, unitPixels, remembered ? gpuLodCamera(previous) : 0, hysteresis),
        lodLevelByError(mesh, unitPixels * cull.lod.y, remembered ? gpuLodShadow(previous) : 0, hysteresis));
}

uint selectLevels(uint slot, GpuInstance instance, GpuMesh mesh, float4x4 model)
{
    if (cull.forcedLevel != NoForcedLevel)
    {
        uint forced = min(cull.forcedLevel, mesh.levelCount - 1);
        return gpuLodState(forced, forced);
    }
    if ((mesh.flags & GpuMeshLevelsByError) != 0) return selectLevelsByError(lodStates[slot], instance, mesh, model);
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

void emit(uint view, uint slot, GpuInstance instance, GpuMesh mesh, uint level)
{
    if (level >= mesh.levelCount) return;
    GpuLevel lod = gpuLevel(mesh.firstLevel + level);
    uint first = (instance.flags & GpuInstanceMirrored) != 0 ? lod.mirroredFirstGroup : lod.firstGroup;
    for (uint i = 0; i < lod.groupCount; i++)
    {
        uint group = gpuLevelGroup(first + i);
        uint n = arguments[(view * cull.groups + group) * 5 + 1].add(1);
        visible[view * cull.visibleCapacity + gpuGroup(group).visibleOffset + n] = slot;
    }
}

bool inFrustum(GpuMesh mesh, float4x4 mvp)
{
    return cull.frustumCulling == 0 || gpuIntersectsFrustum(mesh.boundsMin.xyz, mesh.boundsMax.xyz, mvp);
}

[shader("compute")]
[numthreads(64, 1, 1)]
void cullCamera(uint3 id : SV_DispatchThreadID)
{
    uint slot = id.x;
    if (slot >= cull.slots) return;
    GpuInstance instance = instances[slot];
    if ((instance.flags & GpuInstanceLive) == 0) return;
    float4x4 model = instanceDraws[slot].model;
    float4x4 mvp = mul(cull.viewProj, model);
    instanceDraws[slot].mvp = mvp;
    GpuMesh mesh = gpuMesh(instance.mesh);
    uint previous = lodStates[slot];
    bool wasVisible = previous != GpuLodUnset && (previous & GpuLodVisible) != 0;
    uint state = selectLevels(slot, instance, mesh, model);
    // Decided in and out of the frustum alike, as the CPU path does.
    bool small = cull.lodError.w > 0.0 && (instance.flags & GpuInstanceAnySize) == 0
        && gpuTooSmall(mesh, model, cull.viewProj, cull.lodError.x, cull.lodError.w, cull.lod.z,
            cull.remembersSmall != 0 && previous != GpuLodUnset, (previous & GpuLodSmall) != 0);
    lodStates[slot] = state | (wasVisible ? GpuLodVisible : 0) | (small ? GpuLodSmall : 0);
    uint level = gpuLodCamera(state);
    if (!inFrustum(mesh, mvp))
    {
        countCulled(mesh, level, CulledByFrustum);
        return;
    }
    if (small)
    {
        countCulled(mesh, level, CulledBySize);
        return;
    }
    emit(CameraView, slot, instance, mesh, level);
    if (cull.occlusion != 0 && wasVisible) emit(FirstPhaseView, slot, instance, mesh, level);
}

// Visibility.TryProject then Visibility.IsOccluded, on the finest pyramid level whose texels the
// bounds' rectangle spans at most two of in each direction. The level is found before any texel is
// read and the at most 2x2 texels are read without a loop, which some shader compilers hang on.
bool occluded(GpuMesh mesh, float4x4 mvp)
{
    float2 size = float2(cull.width, cull.height);
    float2 lo = float2(3.0e38, 3.0e38);
    float2 hi = float2(-3.0e38, -3.0e38);
    float nearest = 0.0;
    for (uint i = 0; i < 8; i++)
    {
        float3 corner = float3((i & 1) != 0 ? mesh.boundsMax.x : mesh.boundsMin.x,
            (i & 2) != 0 ? mesh.boundsMax.y : mesh.boundsMin.y, (i & 4) != 0 ? mesh.boundsMax.z : mesh.boundsMin.z);
        float4 p = mul(mvp, float4(corner, 1.0));
        // Clipping through the eye or near plane needs clipped edges, so such bounds stay visible.
        if (!(p.w > 1e-5) || p.z >= p.w) return false;
        float2 xy = float2((p.x / p.w * 0.5 + 0.5) * size.x, (0.5 - p.y / p.w * 0.5) * size.y);
        lo = min(lo, xy);
        hi = max(hi, xy);
        nearest = max(nearest, p.z / p.w);
    }
    if (hi.x < 0.0 || hi.y < 0.0 || lo.x >= size.x || lo.y >= size.y) return false;
    uint2 first = uint2(clamp(floor(lo - 1.0), float2(0.0, 0.0), size - 1.0)) / 8;
    uint2 last = uint2(clamp(ceil(hi + 1.0), float2(0.0, 0.0), size - 1.0)) / 8;
    nearest += DepthBias;
    uint level = 0;
    while (level + 1 < cull.pyramidLevels && max((last.x >> level) - (first.x >> level), (last.y >> level) - (first.y >> level)) > 1)
        level++;
    uint offset = 0;
    uint width = cull.tilesX;
    uint height = cull.tilesY;
    for (uint below = 0; below < level; below++)
    {
        offset += width * height;
        width = (width + 1) / 2;
        height = (height + 1) / 2;
    }
    first >>= level;
    last >>= level;
    float farthest = min(min(pyramid[offset + first.y * width + first.x], pyramid[offset + first.y * width + last.x]),
        min(pyramid[offset + last.y * width + first.x], pyramid[offset + last.y * width + last.x]));
    // Visible as soon as one texel's farthest depth is not nearer than the bounds' nearest point.
    return nearest < farthest;
}

[shader("compute")]
[numthreads(64, 1, 1)]
void cullOcclusion(uint3 id : SV_DispatchThreadID)
{
    uint slot = id.x;
    if (slot >= cull.slots) return;
    GpuInstance instance = instances[slot];
    if ((instance.flags & GpuInstanceLive) == 0) return;
    float4x4 mvp = instanceDraws[slot].mvp;
    GpuMesh mesh = gpuMesh(instance.mesh);
    uint state = lodStates[slot];
    // A slot too small to draw is not visible, so that it draws in the second phase when it returns.
    bool candidate = (state & GpuLodSmall) == 0 && inFrustum(mesh, mvp);
    bool visibleNow = candidate && !occluded(mesh, mvp);
    if ((state & GpuLodVisible) == 0)
    {
        if (visibleNow) emit(SecondPhaseView, slot, instance, mesh, gpuLodCamera(state));
        else if (candidate) countCulled(mesh, gpuLodCamera(state), CulledByOcclusion);
    }
    lodStates[slot] = (state & ~GpuLodVisible) | (visibleNow ? GpuLodVisible : 0);
}
