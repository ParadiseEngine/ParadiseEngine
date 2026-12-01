// Froxel pass 1: the medium and the light it scatters toward the eye, once per cell of a
// camera-aligned grid, blended with last frame's grid reprojected to this frame's cells.
#include "Common/fogMedium.slang"

[[vk::binding(0, 0)]] Texture3D<float4> historyScattering;
[[vk::binding(1, 0)]] SamplerState historySampler;
[[vk::binding(2, 0)]] [format("rgba16f")] WTexture3D<float4> scatteringOut;

// rgb: radiance scattered toward the eye times extinction, a: extinction. Both scale with density,
// so filtering between cells, or blending with history, never brightens a thin cell with a dense
// neighbour's colour.
float4 cellScattering(float3 position, float3 direction, float2 pixel)
{
    float4 medium = fogMediumAt(position);
    if (medium.a <= 0.000001) return float4(0);
    float3 radiance = fog.colorDensity.rgb * medium.a;
    if (fog.scattering.z > 0.5) radiance += medium.rgb * incidentLight(position, direction, pixel);
    return float4(radiance, medium.a);
}

// Where last frame's grid held this point, as a texture coordinate; false where it held no cell.
bool previousCell(float3 position, out float3 coordinate)
{
    coordinate = float3(0);
    float4 clip = mul(fog.previousViewProj, float4(position, 1));
    if (clip.w <= 0) return false;
    float2 ndc = clip.xy / clip.w;
    float3 origin = fog.previousCameraPos.xyz;
    if (fog.screen.z < 0.5)
    {
        float4 nearPoint = mul(fog.previousInvViewProj, float4(ndc, 1, 1));
        origin = nearPoint.xyz / nearPoint.w;
    }
    float distance = length(position - origin);
    coordinate = float3(ndc * float2(0.5, -0.5) + 0.5, fogSliceCoordinate(distance));
    return all(coordinate.xy >= 0) && all(coordinate.xy <= 1)
        && distance >= fog.heightDistance.z && distance <= fog.heightDistance.w;
}

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 id : SV_DispatchThreadID)
{
    if (any(float3(id) >= fog.froxels.xyz)) return;
    float3 cell = (float3(id) + fog.jitter.xyz) / fog.froxels.xyz;
    FogRay ray = fogRay(fog.invViewProj, cell.xy, fog.albedo.w > 0.5, fog.cameraPos.xyz);
    float3 position = ray.origin + ray.direction * fogSliceDistance(cell.z);
    float4 scattering = cellScattering(position, ray.direction, cell.xy * fog.screen.xy);
    float3 previous;
    if (fog.froxels.w > 0 && previousCell(position, previous))
        scattering = lerp(scattering, historyScattering.SampleLevel(historySampler, previous, 0), fog.froxels.w);
    scatteringOut.Store(int3(id), scattering);
}
