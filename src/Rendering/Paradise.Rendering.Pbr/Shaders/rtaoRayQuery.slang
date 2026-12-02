// Ray-traced ambient occlusion with inline ray queries: rtao.slang's rays, traced against the scene's
// top-level acceleration structure. SPIR-V only, for backends with SupportsRayQuery.

[[vk::binding(0, 1)]]
RaytracingAccelerationStructure traceScene;

bool rtaoOccluded(float3 origin, float3 dir, float tMax)
{
    RayDesc ray;
    ray.Origin = origin;
    ray.Direction = dir;
    ray.TMin = 0.0;
    ray.TMax = tMax;
    RayQuery<RAY_FLAG_FORCE_OPAQUE | RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH> query;
    query.TraceRayInline(traceScene, RAY_FLAG_NONE, 0xFF, ray);
    query.Proceed();
    return query.CommittedStatus() == COMMITTED_TRIANGLE_HIT;
}

#include "Common/rtaoCore.slang"
