// The participating medium and the light it scatters toward the eye, shared by the per-pixel
// march and the froxel scatter pass. Lights come from the frame's Forward+ grid and shadow atlas.
#ifndef PARADISE_FOG_MEDIUM_SLANG
#define PARADISE_FOG_MEDIUM_SLANG

#include "lighting.slang"
#include "fogUniforms.slang"

struct FogVolume
{
    float4x4 inverseTransform;
    float4 albedoDensity;
};
[[vk::binding(4, 0)]] StructuredBuffer<FogVolume> fogVolumes;
[[vk::binding(3, 1)]] StructuredBuffer<uint> clusterMasks;

float phase(float cosine)
{
    float g = fog.scattering.y;
    float denominator = max(1 + g * g - 2 * g * cosine, 0.0001);
    return (1 - g * g) / (4 * PI * denominator * sqrt(denominator));
}
// Participating media have no receiver surface: applying raster normal/plane bias moves
// samples across thin blockers. Hardware PCF compares the actual volume point without
// the raster depth offset either: there is no coplanar receiver to cause surface acne.
float volumeShadowView(int index, float3 position)
{
    float4 projected = mul(frameLights[index].shadowViewProj, float4(position, 1));
    if (projected.w <= 0) return 1;
    float3 ndc = projected.xyz / projected.w;
    float2 localUv = ndc.xy * float2(0.5, -0.5) + 0.5;
    if (any(localUv < 0) || any(localUv > 1) || ndc.z < 0 || ndc.z > 1) return 1;
    float4 rect = frameLights[index].shadowViewRect;
    float halfTexel = frame.shadowSettings.x * 0.5;
    float2 uv = clamp(rect.xy + localUv * rect.zw, rect.xy + halfTexel, rect.xy + rect.zw - halfTexel);
    return shadowTexture.SampleCmpLevelZero(shadowSampler, float3(uv, frameLights[index].shadowViewData.w), ndc.z);
}
float volumeShadow(SceneLight light, float3 position)
{
    if (light.spotAngles.w <= 0 || light.shadowAtlas.y <= 0 || light.spotAngles.z < 0) return 1;
    int first = (int)light.spotAngles.z, count = (int)light.shadowAtlas.y, face = 0;
    float cameraDepth = dot(position - frame.cameraPos.xyz, frame.cameraForward.xyz);
    if (light.positionAndType.w < 0.5)
    {
        if (cameraDepth > frameLights[first + count - 1].shadowViewData.z) return 1;
        for (int c = 0; c < count - 1; c++)
            if (cameraDepth > frameLights[first + c].shadowViewData.z) face = c + 1;
    }
    else if (light.positionAndType.w < 1.5)
        face = getPointShadowFace(position - light.positionAndType.xyz);
    if (face >= count) return 1;
    float visibility = volumeShadowView(first + face, position);
    if (light.positionAndType.w < 0.5)
    {
        float4 split = frameLights[first + face].shadowViewData;
        float width = (split.z - split.y) * frame.shadowFilter.y;
        float blend = saturate((cameraDepth - (split.z - width)) / max(width, 1e-5));
        if (blend > 0)
            visibility = lerp(visibility, face + 1 < count ? volumeShadowView(first + face + 1, position) : 1, blend);
    }
    return lerp(1, visibility, light.spotAngles.w);
}
float3 incidentLight(float3 position, float3 rayDirection, float2 pixel)
{
    float3 result = float3(0);
    uint2 mask = uint2(0xffffffffu);
    float viewZ = dot(position - frame.cameraPos.xyz, frame.cameraForward.xyz);
    float nearZ = frame.cameraForward.w;
    float farZ = frame.clusterParams.w;
    // Every sample has its own depth slice; using the surface's slice loses lights in front
    // of it. Fog may extend past the camera's far plane or start before its near plane.
    if (frame.clusterParams.x >= 1 && viewZ >= nearZ && viewZ <= farZ)
    {
        int tilesX = (int)frame.clusterParams.x;
        int tilesY = (int)frame.clusterParams.y;
        int tileX = clamp((int)(pixel.x / 32), 0, tilesX - 1);
        int tileY = clamp((int)(pixel.y / 32), 0, tilesY - 1);
        int zSlices = (int)frame.clusterParams.z;
        int slice = clamp((int)(log(viewZ / nearZ) / log(farZ / nearZ) * zSlices), 0, zSlices - 1);
        int froxel = ((slice * tilesY + tileY) * tilesX + tileX) * 2;
        mask = uint2(clusterMasks[froxel], clusterMasks[froxel + 1]);
    }
    for (int i = 0; i < min((int)frame.ambientEquator.w, MaxSceneLights); i++)
    {
        SceneLight light = sceneLight(i);
        if (light.positionAndType.w > 0.5 && light.directionAndRange.w > 0
            && (mask[(uint)i >> 5] & (1u << ((uint)i & 31u))) == 0u) continue;
        float3 L = normalize(light.directionAndRange.xyz);
        float attenuation = 1;
        if (light.positionAndType.w > 0.5)
        {
            float3 offset = light.positionAndType.xyz - position;
            float distance = max(length(offset), 0.001);
            L = offset / distance;
            attenuation = getDistanceAttenuation(distance, light.directionAndRange.w, light.shadowAtlas.x);
            if (light.positionAndType.w > 1.5) attenuation *= getSpotAttenuation(light, L);
        }
        if (attenuation <= 0) continue;
        float visibility = volumeShadow(light, position);
        result += light.colorAndIntensity.rgb * light.colorAndIntensity.w * attenuation * visibility
            * phase(clamp(dot(L, rayDirection), -1, 1));
    }
    return result;
}
float heightFogDensity(float3 position)
{
    return fog.colorDensity.w * exp(clamp(-(position.y - fog.heightDistance.x) * fog.heightDistance.y, -20, 20));
}
// rgb: albedo-weighted extinction, a: extinction, at one point of height fog and the local boxes
// holding it. A box thinner than the spacing between samples can fall between them.
float4 fogMediumAt(float3 position)
{
    if (fog.floor.y > 0.5 && position.y < fog.floor.x) return float4(0);
    float density = heightFogDensity(position);
    float3 albedoDensity = fog.albedo.rgb * density;
    for (int volume = 0; volume < (int)fog.scattering.w; volume++)
    {
        FogVolume local = fogVolumes[volume];
        float3 inside = mul(local.inverseTransform, float4(position, 1)).xyz;
        if (all(abs(inside) <= 0.5))
        {
            density += local.albedoDensity.w;
            albedoDensity += local.albedoDensity.rgb * local.albedoDensity.w;
        }
    }
    return float4(albedoDensity, density);
}

#endif // PARADISE_FOG_MEDIUM_SLANG
