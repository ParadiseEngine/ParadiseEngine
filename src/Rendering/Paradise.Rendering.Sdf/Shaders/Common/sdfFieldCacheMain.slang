// The field cache's build (SdfFieldCacheFeature): one thread per texel of a volume over the grid
// folds the field at the texel's centre, as a sample that belongs to no ray does.
#define SDF_FIELD_CACHE_PASS 1
#include "sdfField.slang"

[[vk::binding(18, 0)]] [format("rgba16f")] WTexture3D<float4> sdfFieldCacheOut;
[[vk::binding(21, 0)]] [format("rgba16f")] WTexture3D<float4> sdfFieldCacheParityOut;

// The field of the list of p's cell, which a shadow ray's penumbra reads.
float sdfListField(float3 p)
{
    sceneDistance(p);
    return min(gListDistance, 6e4);
}

[shader("compute")]
[numthreads(4, 4, 4)]
void cacheMain(uint3 id : SV_DispatchThreadID)
{
    if (any(float3(id) >= sdfFieldCache.dims.xyz)) return;
    float3 p = sdfFieldCache.origin.xyz + (float3(id) + 0.5) * sdfFieldCache.origin.w;
    gCandidateCount = 1;
    gPlanesFrom = 0.0;
    gBandFrom = SDF_FAR;
    gBandUntil = -SDF_FAR;
    gRayDirection = float3(0.0, 0.0, 0.0);
    gRayT = 0.0;
    float clearance = sceneDistance(p);
    float list = min(gListDistance, 6e4);
    if (sdfFieldCache.tuning.z > 3.5)
    {
        // The list field's gradient from four taps, so a sample can extrapolate from its nearest texel.
        float e = 1e-3;
        float a = sdfListField(p + float3(e, -e, -e));
        float b = sdfListField(p + float3(-e, -e, e));
        float c = sdfListField(p + float3(-e, e, -e));
        float d = sdfListField(p + float3(e, e, e));
        float3 gradient = (float3(a - b - c + d, -a - b + c + d, -a + b - c + d)) / (4.0 * e);
        if (list > 1e3 || any(isnan(gradient))) gradient = float3(0.0, 0.0, 0.0);
        sdfFieldCacheOut.Store(id, float4(list, gradient));
        // Each gradient component where the texel's index along it is odd, so that a trilinear
        // fetch of both volumes gives the blend of the eight texels' extrapolations.
        sdfFieldCacheParityOut.Store(id, float4(gradient * float3(id & 1u), 0.0));
        return;
    }
    // As a shadow ray reads a sample: its penumbra from the field of the sample's own list, and its
    // step no farther than the cell's clearance where it has no direction.
    sdfFieldCacheOut.Store(id, float4(list, clearance, 0.0, 0.0));
}
