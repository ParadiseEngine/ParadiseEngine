// The field cache's build (SdfFieldCacheFeature): writes the texels of the volume's bricks of
// 8x8x8, every brick or those the frame's list names, a workgroup a brick and a thread to 2x2x2
// texels. A texel holds the field of its cell's list at its centre, as a sample that belongs to no
// ray folds it, and the direction that field grows in, from the fold a hit's normal comes from
// (sceneSurfaceNormal): the field of a list of 1-Lipschitz shapes grows at about unit rate away
// from its surfaces. A texel of a cell that lists nothing, or of a far cell, both of which answer
// without a fold, is never read and is left as it was.
#define SDF_FIELD_CACHE_PASS 1
#include "sdfField.slang"

[[vk::binding(18, 0)]] [format("rgba16f")] WTexture3D<float4> sdfFieldCacheOut;
// The bricks to write, each its index in x, then y, then z order, when sdfFieldCache.bricks.w says so.
[[vk::binding(21, 0)]] StructuredBuffer<uint> sdfFieldCacheBricks;

// Workgroups a dispatch has at most along x; the brick of a workgroup is x + this * y.
static const uint SDF_CACHE_MOST_GROUPS = 65535u;

void sdfCacheTexel(uint3 texel)
{
    if (any(float3(texel) >= sdfFieldCache.dims.xyz)) return;
    float side = sdfFieldCache.dims.w;
    float3 p = sdfFieldCache.origin.xyz + (float3(texel) + 0.5) * side;
    uint start;
    uint count;
    float clear;
    sdfGridCell(p, start, count, clear);
    if (count == 0u) return;
    sceneDistance(p);
    // Bounded so a half float holds it.
    float field = min(gListDistance, 6e4);
    float3 gradient;
    sceneSurfaceNormal(p, gradient);
    // A list whose surfaces all lie far away says nothing a gradient could carry.
    if (field > 1e3) gradient = float3(0.0, 0.0, 0.0);
    sdfFieldCacheOut.Store(texel, float4(field, gradient));
}

[shader("compute")]
[numthreads(4, 4, 4)]
void cacheMain(uint3 group : SV_GroupID, uint3 local : SV_GroupThreadID)
{
    uint slot = group.x + SDF_CACHE_MOST_GROUPS * group.y;
    uint3 bricks = uint3(sdfFieldCache.bricks.xyz);
    uint listed = (uint)sdfFieldCache.bricks.w;
    uint total = bricks.x * bricks.y * bricks.z;
    if (slot >= (listed > 0u ? listed : total)) return;
    uint brick = listed > 0u ? sdfFieldCacheBricks[slot] : slot;
    uint3 at = uint3(brick % bricks.x, (brick / bricks.x) % bricks.y, brick / (bricks.x * bricks.y));

    gCandidateCount = 1;
    gPlanesFrom = 0.0;
    gBandFrom = SDF_FAR;
    gBandUntil = -SDF_FAR;
    gRayDirection = float3(0.0, 0.0, 0.0);
    gRayT = 0.0;
    uint3 first = at * 8u + local * 2u;
    for (uint k = 0u; k < 8u; k++)
        sdfCacheTexel(first + uint3(k & 1u, (k >> 1u) & 1u, k >> 2u));
}
