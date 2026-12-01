// Samples the field of Common/sdfShapes.slang at a list of points, as a game's compute pass would.
// The shapes move to binding 2 to exercise SDF_SHAPES_BINDING.
#define SDF_SHAPES_BINDING 2
#include "Common/sdfShapes.slang"

struct FieldQuery
{
    float4 counts; // x shapes, y points, z normal epsilon
};

[[vk::binding(0, 0)]] ConstantBuffer<FieldQuery> fieldQuery;
[[vk::binding(1, 0)]] StructuredBuffer<float4> fieldPoints;
// Three per point: how far sdfFieldDistance strays from sdfFieldSurface's distance and the normal;
// albedo and roughness; emission and the distance.
[[vk::binding(3, 0)]] RWStructuredBuffer<float4> fieldResults;

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= uint(fieldQuery.counts.y)) return;
    int count = int(fieldQuery.counts.x);
    float3 p = fieldPoints[id.x].xyz;
    SdfSurface surface;
    float distance = sdfFieldSurface(p, count, surface);
    float3 normal = sdfFieldNormal(p, count, fieldQuery.counts.z);
    fieldResults[id.x * 3u] = float4(sdfFieldDistance(p, count) - distance, normal);
    fieldResults[id.x * 3u + 1u] = float4(surface.albedo, surface.roughness);
    fieldResults[id.x * 3u + 2u] = float4(surface.emissive, distance);
}
