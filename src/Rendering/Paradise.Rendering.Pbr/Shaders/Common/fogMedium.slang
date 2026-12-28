// The participating medium and the light it scatters toward the eye, shared by the per-pixel
// march and the froxel scatter pass. Lights come from the frame's Forward+ grid and shadow atlas.
#ifndef PARADISE_FOG_MEDIUM_SLANG
#define PARADISE_FOG_MEDIUM_SLANG

#include "lighting.slang"
#include "froxelLights.slang"
#include "fogUniforms.slang"

struct FogVolume
{
    float4x4 inverseTransform;
    float4 albedoDensity;
};
[[vk::binding(4, 0)]] StructuredBuffer<FogVolume> fogVolumes;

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
    float4 projected = shadowViewClip(index, position);
    if (projected.w <= 0) return 1;
    float3 ndc = projected.xyz / projected.w;
    float2 localUv = ndc.xy * float2(0.5, -0.5) + 0.5;
    if (any(localUv < 0) || any(localUv > 1) || ndc.z < 0 || ndc.z > 1) return 1;
    float4 rect = shadowViewRect(index);
    float halfTexel = frame.shadowSettings.x * 0.5;
    float2 uv = clamp(rect.xy + localUv * rect.zw, rect.xy + halfTexel, rect.xy + rect.zw - halfTexel);
    return shadowTexture.SampleCmpLevelZero(shadowSampler, float3(uv, shadowViewData(index).w), ndc.z);
}
float volumeShadow(SceneLight light, float3 position)
{
    if (light.spotAngles.w <= 0 || light.shadowAtlas.y <= 0 || light.spotAngles.z < 0) return 1;
    int first = (int)light.spotAngles.z, count = (int)light.shadowAtlas.y, face = 0;
    float cameraDepth = dot(position - frame.cameraPos.xyz, frame.cameraForward.xyz);
    if (light.positionAndType.w < 0.5)
    {
        if (cameraDepth > shadowViewData(first + count - 1).z) return 1;
        for (int c = 0; c < count - 1; c++)
            if (cameraDepth > shadowViewData(first + c).z) face = c + 1;
    }
    else if (light.positionAndType.w < 1.5)
        face = getPointShadowFace(position - light.positionAndType.xyz);
    if (face >= count) return 1;
    float visibility = volumeShadowView(first + face, position);
    if (light.positionAndType.w < 0.5)
    {
        float4 split = shadowViewData(first + face);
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
    float viewZ = dot(position - frame.cameraPos.xyz, frame.cameraForward.xyz);
    // Every sample has its own depth slice; using the surface's slice loses lights in front
    // of it. Fog may extend past the camera's far plane or start before its near plane, where
    // every light shades. Inside the grid, the froxel's lights and the point and spot lights no
    // range bounds, lowest slot first, as a loop over every slot would sum them.
    LightSet none = { uint2(0u, 0u), 0u, uint2(0u, 0u) };
    LightWalk lights = lightWalk(everySceneLight(), none);
    if (frame.clusterParams.x >= 1 && viewZ >= frame.cameraForward.w && viewZ <= frame.clusterParams.w)
        lights = lightWalk(froxelLightSet(froxelAt(pixel, viewZ)), unboundedLightSet());
    uint slot;
    while (lights.next(slot))
    {
        SceneLight light = sceneLight((int)slot);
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
// The local volumes whose boxes may hold a point seen through a pixel, lowest slot first: those of the point's
// froxel in the camera's light grid, where the frame binned them a froxel; every volume outside the grid's depths,
// or without sets, as the lights above. For the froxel integration alone: a frame that marches bins them a tile.
SlotSet fogVolumesNear(float3 position, float2 pixel)
{
    SlotSet volumes = everySlot((uint)fog.scattering.w);
    float viewZ = dot(position - frame.cameraPos.xyz, frame.cameraForward.xyz);
    if (fog.volumeRecords != 0u && viewZ >= frame.cameraForward.w && viewZ <= frame.clusterParams.w)
        volumes = slotRecord(fog.volumeRecords + froxelAt(pixel, viewZ), fog.volumeLists != 0u);
    return volumes;
}
// rgb: albedo-weighted extinction, a: extinction, at one point of height fog and the local boxes
// holding it. A box thinner than the spacing between samples can fall between them. The sum runs
// in slot order over the volumes that hold the point, as a loop over every volume would add them.
float4 fogMediumAt(float3 position, float2 pixel)
{
    if (fog.floor.y > 0.5 && position.y < fog.floor.x) return float4(0);
    float density = heightFogDensity(position);
    float3 albedoDensity = fog.albedo.rgb * density;
    if (fog.scattering.w < 0.5) return float4(albedoDensity, density);
    SlotSet volumes = fogVolumesNear(position, pixel);
    uint volume;
    while (volumes.next(volume))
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
