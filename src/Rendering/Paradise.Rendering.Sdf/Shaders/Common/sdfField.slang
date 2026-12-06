// The scene's field as every SDF pass reads it: the frame binding, per-ray shape selection, the
// fold, marched shadows, direct lighting, probe lookups and traced reflections. The shapes, their
// binding and the whole-list fold are in sdfShapes.slang, which SdfField.cs mirrors on the CPU;
// SdfUniforms.cs mirrors the layouts.
//
// Every ray first selects the shapes it can come near, once, and its samples fold only those:
// walking the whole list per sample was most of the frame. Ground planes join a ray's field only
// from where the ray reaches them, so the march flies there instead of creeping down to them.
//
// A program defines SDF_PROBES before including this to light from the irradiance probes. Code
// that marches the field costs frame time even where a uniform switches it off, so what a
// program does not use is compiled out rather than branched around.
#ifndef PARADISE_SDF_FIELD_SLANG
#define PARADISE_SDF_FIELD_SLANG

#include "sdfShapes.slang"
#include "sdfGi.slang"

static const int SDF_SHADOW_STEPS = 64;
static const int SDF_PROBE_STEPS = 64;
static const float SDF_PI = 3.14159265358979;

// A ray near more shapes than this folds the whole list, as if nothing were selected.
static const int SDF_MAX_CANDIDATES = 32;

// Up to this many shapes a ray tests them in a list; past it, it walks their hierarchy.
static const int SDF_LIST_SHAPES = 64;

// Past SdfGrid.MinShapes shapes the renderer runs the programs that define SDF_GRID, whose samples
// fold the list of their cell in the scene's grid instead of their ray's selection.

// The reach ambient occlusion was tuned at: its samples' heights and weight scale with the
// frame's reach relative to this, so a scene built at another scale occludes alike.
static const float SDF_AO_REACH = 0.13;

struct SdfLight
{
    float4 positionType;   // xyz position, w: 0 directional / 1 point / 2 spot
    float4 directionRange; // xyz surface-to-light (directional) or toward the light along a spot's axis, w range (0 = unbounded)
    float4 colorShadow;    // rgb linear color x intensity, w: 1 casts shadows
    float4 spot;           // x cosine of the outer cone angle, y of the inner
};

struct SdfFrameUniforms
{
    float4x4 invViewProj; // NDC -> world, for the eye ray
    float4x4 viewProj;    // world -> clip, for the hit's device depth
    float4 counts;        // x shapes, y lights, z max steps, w max distance
    float4 trace;         // x surface epsilon, y shadow sharpness (0 = off), z AO strength, w ambient intensity
    float4 skyZenith;
    float4 skyHorizon;
    float4 skyGround;
    float4 fogColor;      // rgb linear color, a density (0 = no fog)
    float4 fogShape;      // x height falloff (0 = uniform), y base height, z start distance, w max opacity
    float4 reflections;   // x roughest surface that traces its reflection (negative = none), y steps, z longest ray, w 1 = shadowed
    float4 cameraPosition; // xyz the eye, or a point on an orthographic camera's plane
    float4 occlusion;      // x how far ambient occlusion reaches from a surface, 0 where it does not run
};

[[vk::binding(0, 0)]] ConstantBuffer<SdfFrameUniforms> sdfFrame;
// The scene's lights, counts.y of them, in a buffer that grows with the scene. Programs that
// light no surface leave it out of their layout.
[[vk::binding(7, 0)]] StructuredBuffer<SdfLight> sdfLights;

// The bounding hierarchy a ray walks to select its shapes (SdfHierarchy.cs), depth first: an inner
// node's first child follows it, and link.x is the node after its subtree, -1 after the last.
struct SdfBvhNode
{
    float4 sphere; // a leaf: its shape's bounds; an inner node: a sphere holding every shape below with its margin
    int4 link;     // x the node after this subtree, y the leaf's shape or -1
};
#ifndef SDF_GRID
[[vk::binding(8, 0)]] StructuredBuffer<SdfBvhNode> sdfBvh;
#endif

#ifdef SDF_GRID
// The grid of shape lists of a large scene (SdfGrid.cs): a header (dims xyz, kept count, origin
// xyz, cell size, guard, the kept list's start), four uints a cell (list start, list length,
// 1 where its shapes blend, clearance), then the lists, in fold order. Declared, like all that
// reads it, only in the programs that serve scenes of more than SDF_GRID_SHAPES shapes.
[[vk::binding(9, 0)]] StructuredBuffer<uint> sdfGrid;
#endif

#ifdef SDF_INSTANCES
// Groups placed by instances (SdfScene.Instances), read only by the programs of scenes that place
// some: each instance's shapes fold in its own space and union, hard, after the scene's shapes.
struct SdfInstance
{
    float4x4 worldToLocal; // world -> the group's space, scale included
    float4 bounds;         // xyz world center, w world radius past which no shape or blend of the group reaches
    float4 group;          // x first shape in sdfGroupShapes, y their count, z uniform scale
};
[[vk::binding(11, 0)]] StructuredBuffer<SdfInstance> sdfInstances;
[[vk::binding(12, 0)]] StructuredBuffer<SdfShape> sdfGroupShapes;
static const uint SDF_INSTANCE_BIT = 0x80000000u;
#endif
#ifdef SDF_PROBES
// Irradiance probes, read with Load only. Declared, like everything that reads them, only for
// the programs that light from probes.
[[vk::binding(2, 0)]] Texture2D<float4> sdfProbes;
[[vk::binding(3, 0)]] ConstantBuffer<SdfGiUniforms> sdfGi;
// Each probe's distances to the surfaces around it (sdfGi.slang), for visibility.
[[vk::binding(10, 0)]] Texture2D<float4> sdfProbeDistances;
#endif

// The current ray's selection, in list order because the fold is ordered. Module scope rather
// than parameters: every field sample reads it, and an array passed by value is copied per call.
static int gCandidateCount = -1; // negative: fold every shape
static int gCandidates[SDF_MAX_CANDIDATES];
// Union planes take part in a sample only at or past gPlanesFrom, where the ray reaches them, or
// between gBandFrom and gBandUntil, where it passes shapes that could blend with them.
static float gPlanesFrom = 0.0;
static float gBandFrom = 0.0;
static float gBandUntil = 0.0;
static float gRayT = 0.0;
#ifdef SDF_GRID
// The direction of the ray being marched, set when it selects; and from the last sample, the
// field of its list alone and how far along that direction a step may go before it could reach a
// shape the list leaves out: to where the ray leaves the cell, and the cell's clearance beyond.
static float3 gRayDirection = float3(0.0, 0.0, 0.0);
static float gListDistance = 0.0;
static float gStepLimit = 0.0;
// Whether the current grid cell's shapes blend, so that union planes take part there as beside
// a selected blending shape. Always false outside the grid.
static bool gCellBlends = false;
#ifdef SDF_GRID
// Whether the last sample's cell is far from every surface its list holds (sdfGridBuild.slang's
// pruneCells): its listed shapes then lie at least gFarValue from any point of it, which the sample
// answers instead of folding them. Shapes the list leaves out lie past the guard, still the cell's
// clearance.
static bool gFarCell = false;
static float gFarValue = 0.0;
#endif
#ifdef SDF_CONE_PASS
// The cone prepass's (sdfConeMain.slang): how far every shape the last sample's list leaves out
// lies from its cell, which sceneDistance folds into what it answers.
static float gCellClear = 0.0;
#endif

#if defined(SDF_FIELD_CACHE) || defined(SDF_FIELD_CACHE_PASS)
struct SdfFieldCacheUniforms
{
    float4 origin; // xyz the volume's low corner, w a texel's side
    float4 scale;  // xyz 1 / the volume's extent, w how far along a shadow ray the exact field gives way to the cache
    float4 dims;   // xyz texels
    float4 tuning; // x near, y margin, z mode (0 far part, 1 skip), w 1 steps by the list field
};
[[vk::binding(20, 0)]] ConstantBuffer<SdfFieldCacheUniforms> sdfFieldCache;
#endif
#ifdef SDF_FIELD_CACHE
[[vk::binding(18, 0)]] Texture3D<float4> sdfFieldCacheVolume;
[[vk::binding(19, 0)]] SamplerState sdfFieldCacheSampler;
[[vk::binding(21, 0)]] Texture3D<float4> sdfFieldCacheParity;

// The cached field at p, trilinear between texel centres, where p lies within the volume: x the
// field of the lists, y that within the cells' clearance.
bool sdfCachedDistance(float3 p, out float2 distance)
{
    float3 uvw = (p - sdfFieldCache.origin.xyz) * sdfFieldCache.scale.xyz;
    distance = float2(0.0, 0.0);
    if (any(uvw < 0.0) || any(uvw > 1.0)) return false;
    distance = sdfFieldCacheVolume.SampleLevel(sdfFieldCacheSampler, uvw, 0.0).xy;
    return true;
}

// The cached list field extrapolated from the texel nearest p along its gradient.
bool sdfCachedTaylor(float3 p, out float distance)
{
    float h = sdfFieldCache.origin.w;
    float3 at = (p - sdfFieldCache.origin.xyz) / h;
    distance = 0.0;
    if (any(at < 0.0) || any(at >= sdfFieldCache.dims.xyz)) return false;
    if (sdfFieldCache.tuning.z > 6.5)
    {
        // The trilinear blend of the eight texels' extrapolations, from two filtered fetches:
        // sum w (d + g.(p - x)) = d' + h sum_j (g'_j f_j - sum w g_j o_j), where o_j is a
        // texel's offset from the lowest of the eight, its index parity or the opposite.
        float3 uvw = at / sdfFieldCache.dims.xyz;
        float4 a = sdfFieldCacheVolume.SampleLevel(sdfFieldCacheSampler, uvw, 0.0);
        float3 b = sdfFieldCacheParity.SampleLevel(sdfFieldCacheSampler, uvw, 0.0).xyz;
        float3 local = at - 0.5;
        float3 low = floor(local);
        float3 f = local - low;
        float3 odd = low - 2.0 * floor(low * 0.5);
        float3 offsets = lerp(b, a.yzw - b, odd);
        distance = a.x + h * dot(a.yzw * f - offsets, float3(1.0, 1.0, 1.0));
        return true;
    }
    if (sdfFieldCache.tuning.z > 5.5)
    {
        // Each of the eight texels around p extrapolates to it along its gradient, blended trilinearly.
        float3 local = at - 0.5;
        int3 base = int3(floor(local));
        float3 f = local - float3(base);
        int3 top = int3(sdfFieldCache.dims.xyz) - 1;
        float sum = 0.0;
        for (int k = 0; k < 8; k++)
        {
            int3 o = int3(k & 1, (k >> 1) & 1, k >> 2);
            int3 texel = clamp(base + o, int3(0, 0, 0), top);
            float4 value = sdfFieldCacheVolume.Load(int4(texel, 0));
            float3 w3 = lerp(1.0 - f, f, float3(o));
            sum += (value.x + dot(value.yzw, (at - (float3(texel) + 0.5)) * h)) * (w3.x * w3.y * w3.z);
        }
        distance = sum;
        return true;
    }
    int3 texel = int3(at);
    float4 value = sdfFieldCacheVolume.Load(int4(texel, 0));
    distance = value.x + dot(value.yzw, (at - (float3(texel) + 0.5)) * h);
    return true;
}
#endif

// The list a sample at p folds in a grid scene, and how far p is from every shape the list leaves
// out: no farther than that does the list's field answer for the whole field.
void sdfGridCell(float3 p, out uint start, out uint count, out float clear)
{
    uint3 dims = uint3(sdfGrid[0], sdfGrid[1], sdfGrid[2]);
    float3 origin = asfloat(uint3(sdfGrid[4], sdfGrid[5], sdfGrid[6]));
    float cell = asfloat(sdfGrid[7]);
    float3 at = (p - origin) / max(cell, 1e-30);
    if (dims.x == 0u || any(at < 0.0) || any(at >= float3(dims)))
    {
        // Outside the grid, which holds every grown bound: only the shapes every ray keeps.
        start = sdfGrid[10];
        count = sdfGrid[3];
        gCellBlends = false;
        gFarCell = false;
        float3 outside = max(max(origin - p, p - (origin + float3(dims) * cell)), float3(0.0, 0.0, 0.0));
        clear = dims.x == 0u ? SDF_FAR : asfloat(sdfGrid[8]) + length(outside);
        gStepLimit = clear;
#ifdef SDF_CONE_PASS
        gCellClear = clear;
#endif
        return;
    }
    uint3 index = uint3(at);
    uint record = 16u + 4u * (index.x + dims.x * (index.y + dims.y * index.z));
    start = sdfGrid[record];
    count = sdfGrid[record + 1u];
    uint flags = sdfGrid[record + 2u];
    gCellBlends = (flags & 1u) != 0u;
    clear = asfloat(sdfGrid[record + 3u]);
    gFarCell = (flags & 2u) != 0u;
    if (gFarCell)
    {
        gFarValue = clear;
        clear = asfloat(sdfGrid[8]);
        count = 0u;
    }
    // Every shape the list leaves out is farther than clear from the cell, so a ray is safe to
    // where it leaves the cell and clear beyond it. A direction of zero leaves only clear.
    float3 boxMin = origin + float3(index) * cell;
    float3 exits = float3(
        gRayDirection.x > 0.0 ? (boxMin.x + cell - p.x) / gRayDirection.x : gRayDirection.x < 0.0 ? (boxMin.x - p.x) / gRayDirection.x : SDF_FAR,
        gRayDirection.y > 0.0 ? (boxMin.y + cell - p.y) / gRayDirection.y : gRayDirection.y < 0.0 ? (boxMin.y - p.y) / gRayDirection.y : SDF_FAR,
        gRayDirection.z > 0.0 ? (boxMin.z + cell - p.z) / gRayDirection.z : gRayDirection.z < 0.0 ? (boxMin.z - p.z) / gRayDirection.z : SDF_FAR);
    float exit = max(min(exits.x, min(exits.y, exits.z)), 0.0);
    gStepLimit = clear + (exit < SDF_FAR ? exit : 0.0);
#ifdef SDF_CONE_PASS
    gCellClear = clear;
#endif
}
#endif

// Whether a ray from origin along direction, up to reach, stays farther than margin from shape
// index's local box: the shape within it, grown by margin, which holds everything within margin of
// the shape. A bounding sphere many times wider than a long, thin shape lets rays select it that
// pass far from it; this tests them against the shape's own extent. Spheres and planes, whose
// bounds are already their extent, always pass.
bool sdfMissesExtent(int index, float3 origin, float3 direction, float reach, float margin)
{
    float4 params = sdfShapes[index].params;
    float4 size = sdfShapes[index].size;
    float3 extent;
    // Spheres, planes and the kinds after them are tested against their bounding spheres alone.
    if (params.x < 0.5 || params.x > 4.5) return false;
    else if (params.x < 1.5) extent = size.xyz;
    else if (params.x < 2.5) extent = float3(size.x, size.x + size.y, size.x);
    else if (params.x < 3.5) extent = float3(size.x, size.y, size.x);
    else extent = float3(size.x + size.y, size.y, size.x + size.y);
    extent += margin / params.w;
    // In local space a unit of t is still a unit along the ray, scaled by 1 / scale.
    float3 from = mul(sdfShapes[index].worldToLocal, float4(origin, 1.0)).xyz;
    float3 along = mul(sdfShapes[index].worldToLocal, float4(direction, 0.0)).xyz;
    // Never exactly zero, so no slab bound is 0 x infinity.
    float3 inverse = 1.0 / float3(
        along.x < 0.0 ? min(along.x, -1e-12) : max(along.x, 1e-12),
        along.y < 0.0 ? min(along.y, -1e-12) : max(along.y, 1e-12),
        along.z < 0.0 ? min(along.z, -1e-12) : max(along.z, 1e-12));
    float3 near = (-extent - from) * inverse;
    float3 far = (extent - from) * inverse;
    float3 enter = min(near, far);
    float3 leave = max(near, far);
    float first = max(max(enter.x, enter.y), max(enter.z, 0.0));
    float last = min(min(leave.x, leave.y), min(leave.z, reach));
    return first > last;
}

// An eye ray: from the near plane through a point of the screen, as far as the far plane or the
// tracing distance allows. The scene pass builds the same ray from its fragment's NDC.
struct SdfEyeRay
{
    float3 origin;
    float3 direction;
    float reach;
};

SdfEyeRay sdfEyeRay(float2 ndc)
{
    float4 nearPoint = mul(sdfFrame.invViewProj, float4(ndc, 0.0, 1.0));
    float4 farPoint = mul(sdfFrame.invViewProj, float4(ndc, 1.0, 1.0));
    SdfEyeRay ray;
    ray.origin = nearPoint.xyz / nearPoint.w;
    float3 span = farPoint.xyz / farPoint.w - ray.origin;
    float spanLength = length(span);
    ray.direction = span / max(spanLength, 1e-6);
    ray.reach = min(spanLength, sdfFrame.counts.w);
    return ray;
}

// Selects the shapes a ray can read, and where its union planes begin to matter.
//
// A sample at ray parameter t reads surfaces within pad + slope * t of it: the hit threshold of a
// primary ray, the penumbra cone of a shadow ray. A shape is left out when the ray stays farther
// than that, plus the shape's own margin, from its bounding sphere or, once inside the sphere,
// from its local box. The margin (cull.x, 2.5 times the largest blend radius that can reach the
// shape, SdfField.Reach) is the distance at which a blend with a later shape can no longer carry
// the shape's influence to a surface. Leaving a shape out only ever lengthens steps through space
// the ray never touches the shape in, so the hit is unchanged.
//
// planePad + planeSlope * t is the same reach for the march alone. A union plane is infinite, so
// it is always selected, but a ray above it reads it in only two places: where the ray descends
// to within that reach of it, and beside selected shapes whose margin says a blend can raise the
// ground toward them. The march stops at the start of each rather than stepping past.
void sdfSelectCandidates(float3 origin, float3 direction, float reach, float pad, float slope, float planePad, float planeSlope)
{
#ifdef SDF_GRID
    {
        // Every sample folds its cell's list, so the ray selects nothing; nonzero, so a shadow
        // ray still marches. Its union planes still join where it reaches them, or in cells whose
        // shapes blend, which take the place of the band beside blending shapes.
        gCandidateCount = 1;
        gBandFrom = SDF_FAR;
        gBandUntil = -SDF_FAR;
        gRayDirection = direction;
        uint keptStart = sdfGrid[10];
        uint kept = sdfGrid[3];
        float planesFrom = SDF_FAR;
        int planeCount = 0;
        float planeBlends = 0.0;
        for (uint k = 0u; k < kept; k++)
        {
            int i = (int)sdfGrid[keptStart + k];
            float4 params = sdfShapes[i].params;
            if (abs(params.x - 5.0) >= 0.5) continue;
            planeCount++;
            planeBlends = max(planeBlends, params.z);
            if (params.y > 0.5) continue;
            float height = mul(sdfShapes[i].worldToLocal, float4(origin, 1.0)).y * params.w;
            float climb = mul(sdfShapes[i].worldToLocal, float4(direction, 0.0)).y * params.w;
            float gap = height - planePad;
            float closing = planeSlope - climb;
            if (gap <= 0.0) planesFrom = 0.0;
            else if (closing > 1e-6) planesFrom = min(planesFrom, gap / closing);
        }
        if (planeCount > 1 && planeBlends > 0.0) planesFrom = 0.0;
        gPlanesFrom = planesFrom;
    }
#else

    int count = (int)sdfFrame.counts.x;
    // The closest approach of a cone of this slope to a point, relative to that of its axis.
    float narrow = slope < 1.0 ? sqrt(1.0 - slope * slope) : 0.0;
    int selected = 0;
    if (count <= SDF_LIST_SHAPES)
    {
        for (int i = 0; i < count; i++)
        {
            float4 bounds = sdfShapes[i].bounds;
            float4 cull = sdfShapes[i].cull;
            float3 toCenter = bounds.xyz - origin;
            float along = clamp(dot(toCenter, direction), 0.0, reach);
            float away = length(toCenter - direction * along);
            if (cull.y < 0.5 && away * narrow - bounds.w >= cull.x + pad + slope * along) continue;
            if (selected == SDF_MAX_CANDIDATES)
            {
                gCandidateCount = -1;
                gPlanesFrom = 0.0;
                gBandFrom = SDF_FAR;
                gBandUntil = -SDF_FAR;
                return;
            }
            gCandidates[selected] = i;
            selected++;
        }
    }
    else
    {
    // The hierarchy rather than the list: a subtree is left out whole where every shape in it
    // would be, and a leaf tests its shape's own bounds as the list did, so the same shapes are
    // selected. It has at most 2 count - 1 nodes, and the walk visits each at most once.
    int node = count > 0 ? 0 : -1;
    for (int visit = 0; visit < 2 * count && node >= 0; visit++)
    {
        float4 sphere = sdfBvh[node].sphere;
        int4 link = sdfBvh[node].link;
        float3 toCenter = sphere.xyz - origin;
        float along = clamp(dot(toCenter, direction), 0.0, reach);
        float away = length(toCenter - direction * along);
        int i = link.y;
        if (i < 0)
        {
            // The distance to the ray segment and the clamped way along it change no faster than
            // the point does, so a shape within sphere.w of the center, its margin included, misses
            // the cone by at least what the center does less sphere.w * (1 + slope).
            node = away * narrow - slope * along - pad >= sphere.w * (1.0 + slope) ? link.x : node + 1;
            continue;
        }
        node = link.x;
        float4 cull = sdfShapes[i].cull;
        if (cull.y < 0.5 && away * narrow - sphere.w >= cull.x + pad + slope * along) continue;
        if (selected == SDF_MAX_CANDIDATES)
        {
            // Every shape and every plane, with no band left over from an earlier ray.
            gCandidateCount = -1;
            gPlanesFrom = 0.0;
            gBandFrom = SDF_FAR;
            gBandUntil = -SDF_FAR;
            return;
        }
        gCandidates[selected] = i;
        selected++;
    }
    // The walk finds shapes in space; the fold reads them in list order.
    for (int sorted = 1; sorted < selected; sorted++)
    {
        int key = gCandidates[sorted];
        int at = sorted - 1;
        while (at >= 0 && gCandidates[at] > key)
        {
            gCandidates[at + 1] = gCandidates[at];
            at--;
        }
        gCandidates[at + 1] = key;
    }
    }

    // The sphere test keeps rays that pass far from a long, thin shape inside a wide sphere.
    int kept = 0;
    for (int n = 0; n < selected; n++)
    {
        int i = gCandidates[n];
        float4 bounds = sdfShapes[i].bounds;
        float4 cull = sdfShapes[i].cull;
        float along = clamp(dot(bounds.xyz - origin, direction), 0.0, reach);
        // The farthest a ray can be along when it comes within reach of anything in the bounds.
        float last = slope < 1.0 ? (along + bounds.w + cull.x + pad) / (1.0 - slope) : reach;
        if (cull.y < 0.5 && sdfMissesExtent(i, origin, direction, reach, cull.x + pad + slope * min(reach, last))) continue;
        gCandidates[kept] = i;
        kept++;
    }
    selected = kept;
    gCandidateCount = selected;

    float planesFrom = SDF_FAR;
    float bandFrom = SDF_FAR;
    float bandUntil = -SDF_FAR;
    int planes = 0;
    float planeBlend = 0.0;
    for (int n = 0; n < selected; n++)
    {
        int i = gCandidates[n];
        float4 params = sdfShapes[i].params;
        float4 cull = sdfShapes[i].cull;
        if (abs(params.x - 5.0) < 0.5)
        {
            planes++;
            planeBlend = max(planeBlend, params.z);
            if (params.y > 0.5) continue;
            float height = mul(sdfShapes[i].worldToLocal, float4(origin, 1.0)).y * params.w;
            float climb = mul(sdfShapes[i].worldToLocal, float4(direction, 0.0)).y * params.w;
            // height + climb * t falls to planePad + planeSlope * t at gap / closing.
            float gap = height - planePad;
            float closing = planeSlope - climb;
            if (gap <= 0.0) planesFrom = 0.0;
            else if (closing > 1e-6) planesFrom = min(planesFrom, gap / closing);
            continue;
        }
        // No margin: no blend reaches this shape, so the ground beside it is flat.
        if (cull.x <= 0.0) continue;
        float4 bounds = sdfShapes[i].bounds;
        float3 toCenter = bounds.xyz - origin;
        float along = clamp(dot(toCenter, direction), 0.0, reach);
        float away = length(toCenter - direction * along);
        // The stretch of the ray inside the sphere it was selected by, widened as the reach grows across it.
        float inner = bounds.w + cull.x + pad;
        float radius = inner + slope * (along + inner);
        float halfChord = sqrt(max(radius * radius - away * away, 0.0));
        bandFrom = min(bandFrom, along - halfChord);
        bandUntil = max(bandUntil, along + halfChord);
    }
    // A blending plane meets the others along lines, not beside bounds: they all take part throughout.
    if (planes > 1 && planeBlend > 0.0) planesFrom = 0.0;
    gPlanesFrom = planesFrom;
    gBandFrom = bandFrom;
    gBandUntil = bandUntil;
#endif
}

// Whether the fold leaves this shape out of the current sample: a union plane the ray is neither
// at nor beside a blending shape of, or a union too far to change the accumulated distance.
bool sdfLeftOut(int index, float4 params, float3 p, float accumulated)
{
#ifdef SDF_GRID
    if (abs(params.x - 5.0) < 0.5 && params.y < 0.5 && gRayT < gPlanesFrom && !gCellBlends) return true;
#else
    if (abs(params.x - 5.0) < 0.5 && params.y < 0.5 && gRayT < gPlanesFrom && (gRayT < gBandFrom || gRayT > gBandUntil)) return true;
#endif
    return sdfCanSkip(index, p, accumulated, params.z);
}

#ifdef SDF_INSTANCES
// A list entry with SDF_INSTANCE_BIT is one shape of one instance: the instance in the bits above
// SDF_INSTANCE_SHAPE_BITS, the shape's place in its group below. A cell lists an instance's shapes
// as it lists the scene's, those whose grown bounds come near it, together and in group order, after
// every scene shape: a run, which folds in the instance's space and unions hard with the rest.
static const uint SDF_INSTANCE_SHAPE_BITS = 13u;
static const uint SDF_INSTANCE_SHAPE_MASK = (1u << SDF_INSTANCE_SHAPE_BITS) - 1u;
static const uint SDF_NO_INSTANCE = 0xffffffffu;

// The run open in a fold: its instance, the sample in the group's space, the group's first shape and
// the instance's scale.
struct SdfRun
{
    uint instance;
    float4x4 toGroup;
    float3 q;
    int first;
    float scale;
};

SdfRun sdfOpenRun(uint instance, float3 p)
{
    SdfRun run;
    run.instance = instance;
    run.toGroup = sdfInstances[instance].worldToLocal;
    run.q = mul(run.toGroup, float4(p, 1.0)).xyz;
    float4 group = sdfInstances[instance].group;
    run.first = (int)group.x;
    run.scale = group.z;
    return run;
}

// Whether a run's union shape is too far to change what the run, or the fold it joins, holds:
// beyond its own blend of the run so far, or farther than the fold outside the run (in the group's
// units) by its ray margin, the reach of every later sibling's blend that can carry it. Past the
// fold by its own blend radius alone is not enough: a shape too far to beat the scene can still
// blend into a later sibling that does (SdfField.RunCanSkip is the twin).
bool sdfRunSkips(float4 params, float4 bounds, float4 cull, float3 q, float local, float outside)
{
    return params.y < 0.5 && length(q - bounds.xyz) - bounds.w >= min(local + params.z, outside + cull.x);
}
#endif

// In a grid program the sample folds its cell's list and answers no more than the cell's
// clearance, within which the list's field is the whole field's: so a step never passes a shape
// the list leaves out, and a penumbra or an occlusion read from it is never lighter than the field's.
float sceneDistance(float3 p)
{
    float accumulated = SDF_FAR;
#ifdef SDF_GRID
    uint start;
    uint count;
    float clear;
    sdfGridCell(p, start, count, clear);
#ifdef SDF_INSTANCES
    SdfRun run;
    run.instance = SDF_NO_INSTANCE;
    float local = SDF_FAR;
#endif
    for (uint n = 0u; n < count; n++)
    {
#ifdef SDF_INSTANCES
        uint entry = sdfGrid[start + n];
        if (entry >= SDF_INSTANCE_BIT)
        {
            uint instance = (entry - SDF_INSTANCE_BIT) >> SDF_INSTANCE_SHAPE_BITS;
            if (instance != run.instance)
            {
                if (run.instance != SDF_NO_INSTANCE) accumulated = min(accumulated, local * run.scale);
                run = sdfOpenRun(instance, p);
                local = SDF_FAR;
            }
            int j = run.first + (int)(entry & SDF_INSTANCE_SHAPE_MASK);
            float4 shapeParams = sdfGroupShapes[j].params;
            if (sdfRunSkips(shapeParams, sdfGroupShapes[j].bounds, sdfGroupShapes[j].cull, run.q, local, accumulated / run.scale)) continue;
            float3 s = mul(sdfGroupShapes[j].worldToLocal, float4(run.q, 1.0)).xyz;
            float shapeWeight;
            local = sdfCombine(shapeParams.y, local, sdfPrimitive(shapeParams.x, s, sdfGroupShapes[j].size) * shapeParams.w, shapeParams.z, shapeWeight);
            continue;
        }
        int i = (int)entry;
#else
        int i = (int)sdfGrid[start + n];
#endif
#else
    bool every = gCandidateCount < 0;
    int count = every ? (int)sdfFrame.counts.x : gCandidateCount;
    for (int n = 0; n < count; n++)
    {
        int i = every ? n : gCandidates[n];
#endif
        float4 params = sdfShapes[i].params;
        if (sdfLeftOut(i, params, p, accumulated)) continue;
        float weight;
        accumulated = sdfCombine(params.y, accumulated, sdfEvaluate(i, p), params.z, weight);
    }
#ifdef SDF_GRID
#ifdef SDF_INSTANCES
    if (run.instance != SDF_NO_INSTANCE) accumulated = min(accumulated, local * run.scale);
#endif
    if (gFarCell) accumulated = gFarValue;
    gListDistance = accumulated;
    return min(accumulated, clear);
#else
    return accumulated;
#endif
}

// The blended material and the field's unit gradient at p in one fold, for a surface hit: each
// shape's closed-form gradient, turned to world space, mixed by the same factor that mixes the
// distances. SdfField.Gradient is the CPU twin.
SdfSurface sceneSurfaceNormal(float3 p, out float3 normal)
{
    float accumulated = SDF_FAR;
    float3 gradient = float3(0.0, 1.0, 0.0);
    float4 albedoRoughness = float4(0.0, 0.0, 0.0, 0.0);
    float4 emissiveMetallic = float4(0.0, 0.0, 0.0, 0.0);
#ifdef SDF_GRID
    uint start;
    uint count;
    float clear;
    sdfGridCell(p, start, count, clear);
#ifdef SDF_INSTANCES
    SdfRun run;
    run.instance = SDF_NO_INSTANCE;
    float runDistance = SDF_FAR;
    float3 runGradient = float3(0.0, 1.0, 0.0);
    float4 runAlbedo = float4(0.0, 0.0, 0.0, 0.0);
    float4 runEmissive = float4(0.0, 0.0, 0.0, 0.0);
    for (uint n = 0u; n <= count; n++)
    {
        uint entry = n < count ? sdfGrid[start + n] : SDF_NO_INSTANCE;
        // A run closes where another instance's begins or the list ends: its surface replaces the
        // fold's where it is the nearer.
        uint instance = entry >= SDF_INSTANCE_BIT ? (entry - SDF_INSTANCE_BIT) >> SDF_INSTANCE_SHAPE_BITS : SDF_NO_INSTANCE;
        if (run.instance != SDF_NO_INSTANCE && (instance != run.instance || n == count))
        {
            if (runDistance * run.scale < accumulated)
            {
                accumulated = runDistance * run.scale;
                gradient = mul(runGradient, (float3x3)run.toGroup) * run.scale;
                albedoRoughness = runAlbedo;
                emissiveMetallic = runEmissive;
            }
            run.instance = SDF_NO_INSTANCE;
        }
        if (n == count) break;
        if (entry >= SDF_INSTANCE_BIT)
        {
            if (run.instance == SDF_NO_INSTANCE)
            {
                run = sdfOpenRun(instance, p);
                runDistance = SDF_FAR;
                runGradient = float3(0.0, 1.0, 0.0);
                runAlbedo = float4(0.0, 0.0, 0.0, 0.0);
                runEmissive = float4(0.0, 0.0, 0.0, 0.0);
            }
            int j = run.first + (int)(entry & SDF_INSTANCE_SHAPE_MASK);
            float4 shapeParams = sdfGroupShapes[j].params;
            if (sdfRunSkips(shapeParams, sdfGroupShapes[j].bounds, sdfGroupShapes[j].cull, run.q, runDistance, accumulated / run.scale)) continue;
            float3 s = mul(sdfGroupShapes[j].worldToLocal, float4(run.q, 1.0)).xyz;
            float runShape = sdfPrimitive(shapeParams.x, s, sdfGroupShapes[j].size) * shapeParams.w;
            float3 runShapeGradient = mul(sdfPrimitiveGradient(shapeParams.x, s, sdfGroupShapes[j].size), (float3x3)sdfGroupShapes[j].worldToLocal) * shapeParams.w;
            float runWeight;
            float runCombined = sdfCombine(shapeParams.y, runDistance, runShape, shapeParams.z, runWeight);
            float runToward = sdfGradientWeight(shapeParams.y, runDistance, runShape, shapeParams.z, runWeight);
            bool runCarves = shapeParams.y > 0.5 && shapeParams.y < 1.5;
            runGradient = lerp(runGradient, runCarves ? -runShapeGradient : runShapeGradient, runToward);
            runDistance = runCombined;
            runAlbedo = runAlbedo * (1.0 - runWeight) + sdfGroupShapes[j].albedoRoughness * runWeight;
            runEmissive = runEmissive * (1.0 - runWeight) + sdfGroupShapes[j].emissiveMetallic * runWeight;
            continue;
        }
        int i = (int)entry;
#else
    for (uint n = 0u; n < count; n++)
    {
        int i = (int)sdfGrid[start + n];
#endif
#else
    bool every = gCandidateCount < 0;
    int count = every ? (int)sdfFrame.counts.x : gCandidateCount;
    for (int n = 0; n < count; n++)
    {
        int i = every ? n : gCandidates[n];
#endif
        float4 params = sdfShapes[i].params;
        if (sdfLeftOut(i, params, p, accumulated)) continue;
        float3 local = mul(sdfShapes[i].worldToLocal, float4(p, 1.0)).xyz;
        float shape = sdfPrimitive(params.x, local, sdfShapes[i].size) * params.w;
        // The transpose of worldToLocal's linear part turns a local gradient back; it carries
        // 1 / scale, which the uniform scale undoes.
        float3 shapeGradient = mul(sdfPrimitiveGradient(params.x, local, sdfShapes[i].size), (float3x3)sdfShapes[i].worldToLocal) * params.w;
        float weight;
        float combined = sdfCombine(params.y, accumulated, shape, params.z, weight);
        float toward = sdfGradientWeight(params.y, accumulated, shape, params.z, weight);
        bool carves = params.y > 0.5 && params.y < 1.5;
        gradient = lerp(gradient, carves ? -shapeGradient : shapeGradient, toward);
        accumulated = combined;
        albedoRoughness = albedoRoughness * (1.0 - weight) + sdfShapes[i].albedoRoughness * weight;
        emissiveMetallic = emissiveMetallic * (1.0 - weight) + sdfShapes[i].emissiveMetallic * weight;
    }
    normal = sdfDirection(gradient);
    SdfSurface surface;
    surface.albedo = albedoRoughness.rgb;
    surface.roughness = albedoRoughness.a;
    surface.emissive = emissiveMetallic.rgb;
    surface.metallic = emissiveMetallic.a;
    return surface;
}

float3 skyColor(float3 direction)
{
    float up = direction.y;
    if (up >= 0.0) return lerp(sdfFrame.skyHorizon.rgb, sdfFrame.skyZenith.rgb, sqrt(saturate(up)));
    return lerp(sdfFrame.skyHorizon.rgb, sdfFrame.skyGround.rgb, sqrt(saturate(-up)));
}

// A hemisphere blend standing in for the cosine-convolved sky.
float3 skyIrradiance(float3 normal)
{
    float3 upper = 0.5 * (sdfFrame.skyZenith.rgb + sdfFrame.skyHorizon.rgb);
    float3 lower = 0.5 * (sdfFrame.skyGround.rgb + sdfFrame.skyHorizon.rgb);
    return lerp(lower, upper, normal.y * 0.5 + 0.5);
}

// Where the march goes after a sample: forward by the clearance, but no farther than the next
// point where the ray's planes join the field.
float sdfAdvance(float t, float clearance)
{
#ifdef SDF_GRID
    // The sample answered no more than its cell's clearance; along the ray the list's own field
    // holds as far as the step limit.
    float next = t + max(clearance, min(gListDistance, gStepLimit));
#else
    float next = t + clearance;
#endif
    if (t < gBandFrom && next > gBandFrom) next = gBandFrom;
    if (t < gPlanesFrom && next > gPlanesFrom) next = gPlanesFrom;
    return next;
}

// The closest approach of the field to the shadow ray, relative to distance travelled, bounds
// the penumbra: a near miss far from the receiver darkens less than one close to it.
//
// The closest approach usually lies between two samples, so it is estimated where the empty
// spheres around this sample and the previous one meet nearest the ray (Aaltonen, GDC 2018): taken
// at the samples alone, the penumbra bands with where the steps happen to land.
float softShadow(float3 origin, float3 direction, float maxDistance, float sharpness)
{
    // A sample at t is darkened by anything within t / sharpness of it, which is the cone the
    // selection tests; the fixed part covers the blocker threshold below. The estimate between
    // samples takes no sample of its own: it combines the clearances of the two around it.
    sdfSelectCandidates(origin, direction, maxDistance, 0.001, 1.0 / sharpness, 0.001, 1.0 / sharpness);
    if (gCandidateCount == 0) return 1.0;

    float visibility = 1.0;
    float t = 0.02;
    // The previous sample's clearance, or SDF_FAR where it says nothing about the field here: at the
    // first sample and where planes have joined the field since.
    float previous = SDF_FAR;
    float stepped = 0.0;
    for (int i = 0; i < SDF_SHADOW_STEPS; i++)
    {
        if (t >= maxDistance) break;
        gRayT = t;
#ifdef SDF_FIELD_CACHE
        float clearance;
        float2 cached;
        bool fromCache = t >= sdfFieldCache.tuning.x;
        float taylor;
        if (sdfFieldCache.tuning.z > 3.5)
        {
            fromCache = fromCache && sdfCachedTaylor(origin + direction * t, taylor);
            if (sdfFieldCache.tuning.z < 4.5 || sdfFieldCache.tuning.z > 5.5 && sdfFieldCache.tuning.z < 7.5) fromCache = fromCache && taylor >= sdfFieldCache.tuning.y;
            cached = float2(taylor, taylor);
        }
        else if (fromCache && sdfFieldCache.tuning.z > 2.5)
        {
            uint cellStart;
            uint cellCount;
            float cellClear;
            sdfGridCell(origin + direction * t, cellStart, cellCount, cellClear);
            fromCache = cellCount > 0u;
        }
        if (sdfFieldCache.tuning.z < 3.5) fromCache = fromCache && sdfCachedDistance(origin + direction * t, cached);
        if (sdfFieldCache.tuning.z > 3.5) {}
        else if (fromCache && sdfFieldCache.tuning.z > 1.5)
        {
            fromCache = cached.y >= sdfFieldCache.tuning.y;
        }
        else if (fromCache && sdfFieldCache.tuning.z > 0.5)
        {
            cached -= sdfFieldCache.tuning.y;
            fromCache = cached.y * sharpness >= t;
        }
        if (fromCache)
        {
            clearance = min(cached.x, cached.y);
            gListDistance = sdfFieldCache.tuning.z > 0.5 && sdfFieldCache.tuning.z < 1.5 ? cached.y : cached.x;
            gStepLimit = sdfFieldCache.tuning.w > 0.5 ? cached.x : cached.y;
        }
        else clearance = sceneDistance(origin + direction * t);
#else
        float clearance = sceneDistance(origin + direction * t);
#endif
        if (clearance < 0.0005) return 0.0;
#ifdef SDF_GRID
        float field = clearance;
        // The penumbra reads the field of the sample's own list. The cell's clearance bounds a
        // step, and read as a distance it darkened every shadow ray that ran far through narrow
        // cells (a crowd's, in dark blocks). A step goes no farther than the list's field, so two
        // samples' spheres still meet; only a shape the ray never comes within a cell's guard of
        // goes unread, at the far edge of its penumbra.
        clearance = min(gListDistance, SDF_FAR * 0.5);
#endif
        // The two spheres' circle of intersection lies back from t along the ray and gap from it.
        // It means something only between the two samples. Spheres that do not meet in a circle
        // there leave only this sample's own estimate: a minimum step longer than both
        // clearances, a field that grew where planes left it, or a ray leaving a flat face along
        // its normal, whose spheres touch only behind the ray's origin.
        float back = 0.0;
        if (previous < SDF_FAR)
        {
            float meet = (clearance * clearance + stepped * stepped - previous * previous) / (2.0 * stepped);
            if (meet < clearance && meet < stepped) back = max(meet, 0.0);
        }
        float gap = sqrt(clearance * clearance - back * back);
        visibility = min(visibility, sharpness * gap / max(t - back, 1e-4));
#ifdef SDF_GRID
        float next = sdfAdvance(t, max(field, 0.01));
#else
        float next = sdfAdvance(t, max(clearance, 0.01));
#endif
        bool joins = (t < gBandFrom && next >= gBandFrom) || (t < gPlanesFrom && next >= gPlanesFrom);
        previous = joins ? SDF_FAR : clearance;
        stepped = next - t;
        t = next;
    }
    return saturate(visibility);
}

#if defined(SDF_SHADOW_MASK) || defined(SDF_SHADOW_MASK_PASS)
// The shadowed lights whose shadows the half-resolution mask holds (SdfShadowMaskFeature), the
// first of the frame's in light order; its alpha holds the ambient occlusion.
static const int SDF_MASK_LIGHTS = 3;
#endif

#ifdef SDF_SHADOW_MASK
// The eye ray's surface's shadows and occlusion as the mask gives them, and which of them it gives
// (a bit each, occlusion the fourth), set by sdfSceneMain.slang for the eye ray's surface alone:
// everything else lit, a reflection's surface say, marches its own.
static float4 gMask = float4(0.0, 0.0, 0.0, 0.0);
static uint gMaskValid = 0u;

// The shadow of the index-th shadowed light, from the mask where it gives it, marched otherwise.
float sdfMaskedShadow(int index, float3 origin, float3 direction, float maxDistance, float sharpness)
{
    if (index < SDF_MASK_LIGHTS && (gMaskValid & (1u << (uint)index)) != 0u)
        return index == 0 ? gMask.x : index == 1 ? gMask.y : gMask.z;
    return softShadow(origin, direction, maxDistance, sharpness);
}
#endif

// Compares the field along the normal with the free-space distance it would have there, at five
// heights up to the frame's reach. It reads occluders as far again.
float ambientOcclusion(float3 p, float3 normal)
{
    float stretch = sdfFrame.occlusion.x / SDF_AO_REACH;
    float occlusion = 0.0;
    float scale = 1.0;
    for (int i = 0; i < 5; i++)
    {
        float height = (0.01 + 0.03 * (float)i) * stretch;
        occlusion += (height - sceneDistance(p + normal * height)) * scale;
        scale *= 0.95;
    }
    return saturate(1.0 - 3.0 * occlusion / stretch);
}

float distributionGgx(float nDotH, float roughness)
{
    float alpha = roughness * roughness;
    float alpha2 = alpha * alpha;
    float denominator = nDotH * nDotH * (alpha2 - 1.0) + 1.0;
    return alpha2 / (SDF_PI * denominator * denominator);
}

// Direct light from every light at a surface point. asDiffuse treats the whole albedo as a matte
// reflector and drops the specular lobe: what a bounce or a reflection of the surface carries.
// Each shadowed light replaces the ray selection.
float3 sdfLighting(float3 p, float3 normal, float3 view, SdfSurface surface, float bias, bool shadows, bool asDiffuse)
{
    float3 diffuseColor = asDiffuse ? surface.albedo : surface.albedo * (1.0 - surface.metallic);
    float3 f0 = lerp(float3(0.04, 0.04, 0.04), surface.albedo, surface.metallic);
    float roughness = surface.roughness;
    float alpha = roughness * roughness;
    float nDotV = max(dot(normal, view), 1e-4);
    float sharpness = sdfFrame.trace.y;
    float3 shadowOrigin = p + normal * bias;

    float3 color = float3(0.0, 0.0, 0.0);
    int lightCount = (int)sdfFrame.counts.y;
#ifdef SDF_SHADOW_MASK
    int shadowed = 0;
#endif
    for (int i = 0; i < lightCount; i++)
    {
        SdfLight light = sdfLights[i];
#ifdef SDF_SHADOW_MASK
        // Counted before any light is passed over, as the mask pass counts them.
        int maskIndex = shadowed;
        if (light.colorShadow.w > 0.5) shadowed++;
#endif
        float3 axis = normalize(light.directionRange.xyz);
        float3 toLight = axis;
        float attenuation = 1.0;
        float lightDistance = sdfFrame.counts.w;
        if (light.positionType.w > 0.5)
        {
            float3 offset = light.positionType.xyz - p;
            lightDistance = length(offset);
            toLight = offset / max(lightDistance, 1e-4);
            // Inverse square, windowed to reach zero at the range.
            attenuation = 1.0 / max(lightDistance * lightDistance, 1e-4);
            float range = light.directionRange.w;
            if (range > 0.0)
            {
                float ratio = lightDistance / range;
                float window = saturate(1.0 - ratio * ratio * ratio * ratio);
                attenuation *= window * window;
            }
            if (light.positionType.w > 1.5)
                attenuation *= smoothstep(light.spot.x, light.spot.y, dot(toLight, axis));
        }

        float nDotL = saturate(dot(normal, toLight));
        if (nDotL <= 0.0 || attenuation <= 0.0) continue;
        float shadow = 1.0;
        if (shadows && sharpness > 0.0 && light.colorShadow.w > 0.5)
#ifdef SDF_SHADOW_MASK
            shadow = sdfMaskedShadow(maskIndex, shadowOrigin, toLight, lightDistance, sharpness);
#else
            shadow = softShadow(shadowOrigin, toLight, lightDistance, sharpness);
#endif
        if (shadow <= 0.0) continue;

        float3 lobe = diffuseColor;
        if (!asDiffuse)
        {
            // Matches the PBR path's light units: Lambert omits 1/pi and the specular lobe keeps pi.
            float3 halfVector = normalize(view + toLight);
            float nDotH = saturate(dot(normal, halfVector));
            float lDotH = saturate(dot(toLight, halfVector));
            float visibility = 0.5 / max(lerp(2.0 * nDotL * nDotV, nDotL + nDotV, alpha), 1e-4);
            float grazing = 1.0 - lDotH;
            float grazing2 = grazing * grazing;
            float3 fresnel = f0 + (1.0 - f0) * (grazing2 * grazing2 * grazing);
            lobe += distributionGgx(nDotH, roughness) * visibility * fresnel * SDF_PI;
        }
        color += lobe * light.colorShadow.rgb * (attenuation * nDotL * shadow);
    }
    return color;
}

// How much ambient light a surface reflects, before occlusion: the ambient term is
// toIrradiance * irradiance + toSharp * sharp, its diffuse share and the specular share that
// blurs from what the mirror direction shows (sharp) toward the irradiance as roughness grows.
// Linear in both, which lets the ambient pass add a change of either to what the scene pass wrote.
void sdfAmbientWeights(SdfSurface surface, float3 normal, float3 view, out float3 toIrradiance, out float3 toSharp)
{
    float3 diffuseColor = surface.albedo * (1.0 - surface.metallic);
    float3 f0 = lerp(float3(0.04, 0.04, 0.04), surface.albedo, surface.metallic);
    float roughness = surface.roughness;
    float nDotV = max(dot(normal, view), 1e-4);
    float away = 1.0 - nDotV;
    float away2 = away * away;
    float3 fresnel = f0 + (max(float3(1.0 - roughness, 1.0 - roughness, 1.0 - roughness), f0) - f0) * (away2 * away2 * away);
    toIrradiance = diffuseColor + fresnel * roughness;
    toSharp = fresnel * (1.0 - roughness);
}

#ifdef SDF_PROBES
// The light the probes around a surface point hold, as a linear function of direction.
struct SdfProbeLight
{
    float3 mean;    // mean radiance around the point
    float3 momentX; // three times the mean of radiance x direction, per axis
    float3 momentY;
    float3 momentZ;
    float weight;   // 0 where no probe reaches the point, 1 inside the volume
};

// A probe stores the mean radiance m around it and three times the mean of radiance x direction,
// v; radiance toward w is then about m + v . w.
float3 sdfProbeRadiance(SdfProbeLight light, float3 direction)
{
    return max(light.mean + light.momentX * direction.x + light.momentY * direction.y + light.momentZ * direction.z,
        float3(0.0, 0.0, 0.0));
}

// Irradiance over pi: the cosine-weighted mean of m + v . w about the normal is m + 2/3 v . n.
float3 sdfProbeIrradiance(SdfProbeLight light, float3 normal)
{
    return sdfProbeRadiance(light, normal * (2.0 / 3.0));
}

// A probe's mean distance to the nearest surface toward a direction, and the mean of its square,
// read bilinearly from the four texels of its tile around the direction.
float2 sdfProbeDistanceMoments(int probe, int perRow, float3 direction)
{
    // Interior texel i (from 1) covers [i, i + 1) of the tile; less a half for texel centers.
    float2 at = (sdfOctEncode(direction) * 0.5 + 0.5) * (float)SDF_PROBE_DISTANCE_TEXELS + 0.5;
    float2 corner = floor(at);
    float2 f = at - corner;
    int2 texel = sdfProbeDistanceTile(probe, perRow) + int2(corner);
    float2 m00 = sdfProbeDistances.Load(int3(texel, 0)).rg;
    float2 m10 = sdfProbeDistances.Load(int3(texel + int2(1, 0), 0)).rg;
    float2 m01 = sdfProbeDistances.Load(int3(texel + int2(0, 1), 0)).rg;
    float2 m11 = sdfProbeDistances.Load(int3(texel + int2(1, 1), 0)).rg;
    return lerp(lerp(m00, m10, f.x), lerp(m01, m11, f.x), f.y);
}

// Blends the eight probes around a surface point. They are weighed trilinearly, by how far they
// sit in front of the surface, by their validity, and with visibility by what each probe's rays
// found toward the point (Majercik et al. 2019): with mean distance m and variance s^2 there, a
// point at d > m is seen with probability at most s^2 / (s^2 + (d - m)^2) (Chebyshev), weighed
// cubed. A probe behind a wall it traced weighs almost nothing, so its light does not leak
// through; a wall thinner than the normal bias, seen at a grazing angle, can still let some by.
SdfProbeLight sdfSampleProbes(float3 p, float3 normal, bool visibility)
{
    SdfProbeLight light;
    light.mean = float3(0.0, 0.0, 0.0);
    light.momentX = float3(0.0, 0.0, 0.0);
    light.momentY = float3(0.0, 0.0, 0.0);
    light.momentZ = float3(0.0, 0.0, 0.0);
    light.weight = 0.0;

    float spacing = sdfGi.origin.w;
    float3 counts = sdfGi.counts.xyz;
    int perRow = (int)sdfGi.counts.w;
    float3 biased = p + normal * sdfGi.params.z;
    float3 grid = (biased - sdfGi.origin.xyz) / spacing;
    float3 base = clamp(floor(grid), float3(0.0, 0.0, 0.0), counts - 2.0);
    float3 along = saturate(grid - base);
    // Outside the volume the probes fade out over one cell.
    float3 outside = max(max(-grid, grid - (counts - 1.0)), float3(0.0, 0.0, 0.0));
    float inside = saturate(1.0 - max(outside.x, max(outside.y, outside.z)));
    if (inside <= 0.0) return light;

    float total = 0.0;
    for (int corner = 0; corner < 8; corner++)
    {
        float3 offset = float3((float)(corner & 1), (float)((corner >> 1) & 1), (float)((corner >> 2) & 1));
        float3 cell = base + offset;
        float3 trilinear = lerp(1.0 - along, along, offset);
        int probe = (int)(cell.x + counts.x * (cell.z + counts.z * cell.y));
        float3 toProbe = sdfGi.origin.xyz + cell * spacing - biased;
        float distance_ = length(toProbe);
        float facing = dot(toProbe / max(distance_, 1e-4), normal) * 0.5 + 0.5;
        float weight = trilinear.x * trilinear.y * trilinear.z * (facing * facing + 0.2)
            * sdfProbes.Load(int3(sdfProbeTexel(probe, 4, perRow), 0)).r;
        if (weight <= 0.0) continue;
        if (visibility)
        {
            // The atlas holds distances in probe spacings.
            float2 moments = sdfProbeDistanceMoments(probe, perRow, -toProbe / max(distance_, 1e-4));
            float cells = distance_ / spacing;
            if (cells > moments.x)
            {
                float variance = abs(moments.y - moments.x * moments.x);
                float beyond = cells - moments.x;
                float seen = variance / max(variance + beyond * beyond, 1e-8);
                weight *= seen * seen * seen;
            }
        }
        light.mean += weight * sdfProbes.Load(int3(sdfProbeTexel(probe, 0, perRow), 0)).rgb;
        light.momentX += weight * sdfProbes.Load(int3(sdfProbeTexel(probe, 1, perRow), 0)).rgb;
        light.momentY += weight * sdfProbes.Load(int3(sdfProbeTexel(probe, 2, perRow), 0)).rgb;
        light.momentZ += weight * sdfProbes.Load(int3(sdfProbeTexel(probe, 3, perRow), 0)).rgb;
        total += weight;
    }
    // No probe can see the point: the caller's sky is the best remaining guess.
    if (total < 1e-4) return light;

    light.mean /= total;
    light.momentX /= total;
    light.momentY /= total;
    light.momentZ /= total;
    light.weight = inside;
    return light;
}
#endif // SDF_PROBES

// Ambient irradiance over pi at a surface point: the sky's, or inside the probe volume the
// probes' scaled by gain, which carry the sky as geometry occludes it and the light surfaces
// bounce. A gain of zero reads no probe.
float3 sdfAmbientIrradiance(float3 p, float3 normal, float gain)
{
    float3 irradiance = skyIrradiance(normal) * sdfFrame.trace.w;
#ifdef SDF_PROBES
    if (gain > 0.0)
    {
        SdfProbeLight light = sdfSampleProbes(p, normal, sdfGi.params.y > 0.5);
        irradiance = lerp(irradiance, sdfProbeIrradiance(light, normal) * gain, light.weight);
    }
#endif
    return irradiance;
}

// Marches a ray that starts on a surface or in free space and returns the distance to what it
// hits, or a negative number. The threshold is twice the eye ray's: what a bounce or a reflection
// shows is seen through a blur of its own. Replaces the ray selection.
float sdfTraceRay(float3 origin, float3 direction, float reach, int steps)
{
    float epsilon = sdfFrame.trace.x;
    // Planes join where they come within this ray's hit threshold, twice the eye ray's.
    sdfSelectCandidates(origin, direction, reach, 9.0 * max(epsilon, 1e-4), 9.0 * epsilon, 2.0 * epsilon, 2.0 * epsilon);
    float t = 0.0;
    for (int i = 0; i < steps; i++)
    {
        gRayT = t;
#ifdef SDF_FIELD_CACHE
        // Far from every surface the cache stands in for the field; near one the march folds it.
        float cached;
        if (sdfFieldCache.tuning.z > 3.5 && sdfCachedTaylor(origin + direction * t, cached) && cached >= sdfFieldCache.dims.w)
        {
            float next = t + cached;
            if (t < gPlanesFrom && next > gPlanesFrom) next = gPlanesFrom;
            t = next;
            if (t > reach) break;
            continue;
        }
#endif
        float clearance = sceneDistance(origin + direction * t);
        if (clearance < 2.0 * epsilon * (1.0 + t)) return t;
        t = sdfAdvance(t, clearance);
        if (t > reach) break;
    }
    return -1.0;
}

#ifdef SDF_PROBE_RAY_DISTANCE
// The probe trace defines SDF_PROBE_RAY_DISTANCE to learn how far its ray went: what
// sdfTraceRay returned for the last secondary ray. No other program carries it.
static float gSecondaryT = -1.0;
#endif

// The light arriving along a secondary ray: the sky, or the surface it reaches, lit as a matte
// reflector. With ambient the surface also returns the ambient light it receives, the probes'
// scaled by probeGain. Replaces the ray selection.
float3 sdfSecondaryRadiance(float3 origin, float3 direction, float reach, int steps, bool shadows, bool ambient, float probeGain)
{
    float t = sdfTraceRay(origin, direction, reach, steps);
#ifdef SDF_PROBE_RAY_DISTANCE
    gSecondaryT = t;
#endif
    if (t < 0.0) return skyColor(direction) * sdfFrame.trace.w;

    // Samples around the hit point belong to no march: every selected plane takes part.
    gPlanesFrom = 0.0;
    float3 p = origin + direction * t;
    float threshold = 2.0 * sdfFrame.trace.x * (1.0 + t);
    float3 normal;
    SdfSurface surface = sceneSurfaceNormal(p, normal);
    float bias = 2.0 * threshold + 1e-3;
    float3 color = surface.emissive + sdfLighting(p, normal, -direction, surface, bias, shadows, true);
    if (ambient)
        color += surface.albedo * sdfAmbientIrradiance(p + normal * bias, normal, probeGain);
    return color;
}

// What a mirror ray sees.
float3 sdfTraceReflection(float3 origin, float3 direction)
{
#ifdef SDF_PROBES
    float probeGain = sdfGi.params.x;
#else
    float probeGain = 0.0;
#endif
    return sdfSecondaryRadiance(origin, direction, sdfFrame.reflections.z, (int)sdfFrame.reflections.y,
        sdfFrame.reflections.w > 0.5, true, probeGain);
}

// How much exponential fog covers a point t along a ray that starts at origin. With a height
// falloff the density is density * exp(-falloff * (y - base)), integrated along the ray in closed
// form. SdfMath.FogOpacity is the CPU twin.
float sdfFogOpacity(float3 origin, float3 direction, float t)
{
    float density = sdfFrame.fogColor.a;
    if (density <= 0.0) return 0.0;
    // From the eye, or an orthographic camera's plane, to where the ray starts on the near plane.
    float lead = dot(origin - sdfFrame.cameraPosition.xyz, direction);
    float start = sdfFrame.fogShape.z;
    float travelled = max(t + lead - start, 0.0);
    float depth = density * travelled;
    float falloff = sdfFrame.fogShape.x;
    if (falloff > 0.0)
    {
        float height = origin.y + direction.y * (start - lead) - sdfFrame.fogShape.y;
        // Along the ray the density is its value at the start times exp(-rate * s), whose
        // integral is the distance itself for a level ray.
        float rate = falloff * direction.y;
        float rise = rate * travelled;
        float thickness = abs(rise) > 1e-4 ? (1.0 - exp(-clamp(rise, -60.0, 60.0))) / rate : travelled;
        depth = density * exp(clamp(-falloff * height, -60.0, 60.0)) * thickness;
    }
    return min(1.0 - exp(-depth), sdfFrame.fogShape.w);
}

float3 sdfApplyFog(float3 color, float3 origin, float3 direction, float t)
{
    return lerp(color, sdfFrame.fogColor.rgb, sdfFogOpacity(origin, direction, t));
}

// sdfOctEncode and sdfOctDecode, which pack the G-buffer's normals, are in sdfGi.slang.

#endif // PARADISE_SDF_FIELD_SLANG
