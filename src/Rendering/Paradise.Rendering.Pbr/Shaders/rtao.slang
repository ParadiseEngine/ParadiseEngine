// Ray-traced ambient occlusion against the compute tracer's BVH. Also provides a visible check of
// BVH traversal; rtaoRayQuery.slang traces the same rays with hardware ray queries.
#include "Common/bvh.slang"

bool rtaoOccluded(float3 origin, float3 dir, float tMax)
{
    return traceAny(origin, dir, tMax);
}

#include "Common/rtaoCore.slang"
