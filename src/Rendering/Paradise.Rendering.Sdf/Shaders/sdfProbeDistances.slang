// Folds this frame's probe rays into the probes' distance atlas (sdfGi.slang): each texel of a
// probe's tile keeps the mean distance its rays travelled near the texel's direction, and the mean
// of its square, which the probe lookup weighs visibility by. Rays are weighed by how near they
// run to the texel's direction, cos^SDF_PROBE_DISTANCE_SHARPNESS, so a texel follows the rays
// nearest it and depth edges stay sharp; a frame's few rays reach every texel, if faintly, and the
// rotation of the ray set from frame to frame fills in between. Blended with last frame's atlas
// as the light atlas is. A border texel computes the interior texel across the edge.

#include "Common/sdfGi.slang"

[[vk::binding(0, 0)]] Texture2D<float4> probeRayDistances;
[[vk::binding(1, 0)]] Texture2D<float4> distanceHistory;
[[vk::binding(2, 0)]] ConstantBuffer<SdfGiUniforms> sdfGi;

struct Varyings
{
    float4 position : SV_Position;
};

[shader("vertex")]
Varyings vertexMain(uint vertexId : SV_VertexID)
{
    float2 p = float2((vertexId << 1) & 2, vertexId & 2);
    Varyings output;
    output.position = float4(p * 2.0 - 1.0, 0.0, 1.0);
    return output;
}

[shader("fragment")]
float4 fragmentMain(Varyings input) : SV_Target
{
    int2 texel = int2(input.position.xy);
    int perRow = (int)sdfGi.counts.w;
    int2 tile = texel / SDF_PROBE_DISTANCE_TILE;
    int probe = tile.y * perRow + tile.x;
    int probes = (int)(sdfGi.counts.x * sdfGi.counts.y * sdfGi.counts.z);
    if (tile.x >= perRow || probe >= probes) return float4(0.0, 0.0, 0.0, 0.0);

    int2 source = sdfProbeDistanceSource(texel - tile * SDF_PROBE_DISTANCE_TILE);
    float3 axis = sdfOctDecode((float2(source - 1) + 0.5) / (float)SDF_PROBE_DISTANCE_TEXELS * 2.0 - 1.0);
    // In probe spacings, so that the squares fit half floats at any scale.
    float perSpacing = 1.0 / max(sdfGi.origin.w, 1e-6);
    float cap = SDF_PROBE_DISTANCE_REACH;
    int rays = (int)sdfGi.params.w;
    float2 sum = float2(0.0, 0.0);
    float total = 0.0;
    for (int ray = 0; ray < rays; ray++)
    {
        float along = max(dot(axis, sdfGiRayDirection(ray, rays, sdfGi.rayRotation)), 0.0);
        float weight = pow(along, SDF_PROBE_DISTANCE_SHARPNESS);
        float distance_ = min(probeRayDistances.Load(int3(ray, probe, 0)).r * perSpacing, cap);
        sum += weight * float2(distance_, distance_ * distance_);
        total += weight;
    }
    // Rays cover the sphere, so only a texel facing away from every one of them sees nothing.
    float2 current = total > 0.0 ? sum / total : float2(cap, cap * cap);
    float2 history = distanceHistory.Load(int3(texel, 0)).rg;
    return float4(lerp(history, current, sdfGi.update.x), 0.0, 1.0);
}
