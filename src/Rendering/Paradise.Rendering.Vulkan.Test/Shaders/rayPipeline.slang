// A ray-tracing pipeline: the ray generation shader traces one ray per launch index down -Z; the closest-hit shader
// reports the instance ID plus one and the miss shader zero.

RaytracingAccelerationStructure pipelineScene;
RWStructuredBuffer<uint> pipelineHits;

struct Payload
{
    uint value;
};

[shader("raygeneration")]
void rayGenMain()
{
    uint index = DispatchRaysIndex().x;
    RayDesc ray;
    ray.Origin = float3(-1.0 + 2.0 * (float(index) + 0.5) / 8.0, 0.0, 5.0);
    ray.Direction = float3(0.0, 0.0, -1.0);
    ray.TMin = 0.0;
    ray.TMax = 100.0;
    Payload payload;
    payload.value = 0;
    TraceRay(pipelineScene, RAY_FLAG_FORCE_OPAQUE, 0xFF, 0, 1, 0, ray, payload);
    pipelineHits[index] = payload.value;
}

[shader("miss")]
void missMain(inout Payload payload)
{
    payload.value = 0;
}

[shader("closesthit")]
void closestHitMain(inout Payload payload, BuiltInTriangleIntersectionAttributes attributes)
{
    payload.value = InstanceID() + 1;
}
