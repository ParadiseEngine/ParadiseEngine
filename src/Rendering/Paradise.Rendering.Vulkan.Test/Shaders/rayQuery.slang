// Inline ray queries against a top-level structure: one ray per thread down -Z from a grid over [-1, 1]^2,
// recording the hit distance, instance ID, primitive and barycentrics, or -1 for a miss.

RaytracingAccelerationStructure rayScene;
RWStructuredBuffer<float4> rayHits;

[shader("compute")]
[numthreads(8, 1, 1)]
void rayQueryMain(uint3 id : SV_DispatchThreadID)
{
    float x = -1.0 + 2.0 * (float(id.x % 4) + 0.5) / 4.0;
    float y = -1.0 + 2.0 * (float(id.x / 4) + 0.5) / 2.0;
    RayDesc ray;
    ray.Origin = float3(x, y, 5.0);
    ray.Direction = float3(0.0, 0.0, -1.0);
    ray.TMin = 0.0;
    ray.TMax = 100.0;
    RayQuery<RAY_FLAG_FORCE_OPAQUE> query;
    query.TraceRayInline(rayScene, RAY_FLAG_NONE, 0xFF, ray);
    query.Proceed();
    if (query.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
    {
        float2 bary = query.CommittedTriangleBarycentrics();
        rayHits[id.x] = float4(query.CommittedRayT(), float(query.CommittedInstanceID()), bary.x, bary.y);
    }
    else
    {
        rayHits[id.x] = float4(-1.0, -1.0, 0.0, 0.0);
    }
}
