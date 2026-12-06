// The shadow mask pass (SdfShadowMaskFeature): at half the frame's resolution, each pixel traces
// the eye ray through the middle of its 2x2 pixels as the scene pass traces its own, and at the
// surface it hits marches the shadows of the first SDF_MASK_LIGHTS shadowed lights and the
// ambient occlusion, which the scene pass's *Masked programs then read for the pixels around it
// (sdfReadShadowMask in sdfSceneMain.slang). A term the texel's surface needs none of, a light
// facing away from it or out of range, is written negative.
//
// Only scenes the grid does not serve run it (sdfShadowMask.slang): in a grid scene marching the
// eye rays again, even at half resolution, cost more than the shadows it saved.

#define SDF_SHADOW_MASK_PASS 1
#include "sdfField.slang"

#ifdef SDF_MASK_FROM_DEPTH
// MEASUREMENT (#493): in a grid scene, how far along its eye ray each full-resolution pixel hit
// (sdfEyeDepthMain.slang), -1 for the sky. A texel takes its 2x2 pixels' top-left pixel's surface.
[[vk::binding(18, 0)]] Texture2D<float> sdfEyeDepth;
#endif

struct Varyings
{
    float4 position : SV_Position;
    float2 ndc : TEXCOORD0;
};

struct MaskOutput
{
    // The shadow of each of the first SDF_MASK_LIGHTS shadowed lights, then the occlusion.
    float4 terms : SV_Target0;
    // The surface's point from the camera, so that half floats hold it as finely as near surfaces
    // need, and 1 in w; 0 where the ray reached the sky.
    float4 surfacePoint : SV_Target1;
    // The surface's normal, packed (sdfOctEncode).
    float4 surfaceNormal : SV_Target2;
#ifdef SDF_MASK_IDS
    // MEASUREMENT (#493): which light each of terms' four shadows is (its index in the frame's
    // lights, over 255), 1 for none; the occlusion then sits in surfaceNormal.z instead.
    float4 ids0 : SV_Target3;
#if SDF_MASK_ID_LIGHTS > 4
    float4 terms1 : SV_Target4;
    float4 ids1 : SV_Target5;
#endif
#endif
};

[shader("vertex")]
Varyings vertexMain(uint vertexId : SV_VertexID)
{
    float2 p = float2((vertexId << 1) & 2, vertexId & 2);
    Varyings output;
    output.position = float4(p * 2.0 - 1.0, 0.0, 1.0);
    output.ndc = p * 2.0 - 1.0;
    return output;
}

[shader("fragment")]
MaskOutput fragmentMain(Varyings input)
{
    // The eye ray as sdfSceneMain.slang traces it.
#ifdef SDF_MASK_FROM_DEPTH
    // The top-left pixel of the texel's 2x2: a quarter texel up and left, whichever way the backend
    // turns its framebuffer, since the derivatives of the linear NDC are exact.
    float2 ndc = input.ndc - 0.25 * (ddx(input.ndc) + ddy(input.ndc));
    uint depthWidth;
    uint depthHeight;
    sdfEyeDepth.GetDimensions(depthWidth, depthHeight);
    int2 pixel = min(int2(input.position.xy) * 2, int2((int)depthWidth - 1, (int)depthHeight - 1));
#else
    float2 ndc = input.ndc;
#endif
    float4 nearPoint = mul(sdfFrame.invViewProj, float4(ndc, 0.0, 1.0));
    float4 farPoint = mul(sdfFrame.invViewProj, float4(ndc, 1.0, 1.0));
    float3 origin = nearPoint.xyz / nearPoint.w;
    float3 span = farPoint.xyz / farPoint.w - origin;
    float spanLength = length(span);
    float3 direction = span / max(spanLength, 1e-6);
    float maxDistance = min(spanLength, sdfFrame.counts.w);
    float epsilon = sdfFrame.trace.x;
    sdfSelectCandidates(origin, direction, maxDistance,
        2.0 * sdfFrame.occlusion.x + 4.5 * max(epsilon, 1e-4), 4.5 * epsilon, epsilon, epsilon);

#ifdef SDF_MASK_FROM_DEPTH
    float t = sdfEyeDepth.Load(int3(pixel, 0));
    bool hit = t >= 0.0;
    gRayT = max(t, 0.0);
#else
    int maxSteps = (int)sdfFrame.counts.z;
    float t = 0.0;
    bool hit = false;
    for (int i = 0; i < maxSteps; i++)
    {
        gRayT = t;
        float clearance = sceneDistance(origin + direction * t);
        if (clearance < epsilon * (1.0 + t))
        {
            hit = true;
            break;
        }
        t = sdfAdvance(t, clearance);
        if (t > maxDistance) break;
    }
#endif

    MaskOutput output;
    output.terms = float4(-1.0, -1.0, -1.0, -1.0);
    output.surfacePoint = float4(0.0, 0.0, 0.0, 0.0);
    output.surfaceNormal = float4(0.0, 0.0, 0.0, 0.0);
#ifdef SDF_MASK_IDS
    output.ids0 = float4(1.0, 1.0, 1.0, 1.0);
#if SDF_MASK_ID_LIGHTS > 4
    output.terms1 = float4(-1.0, -1.0, -1.0, -1.0);
    output.ids1 = float4(1.0, 1.0, 1.0, 1.0);
#endif
#endif
    if (!hit) return output;

    gPlanesFrom = 0.0;
    float3 p = origin + direction * t;
    float threshold = epsilon * (1.0 + t);
    float3 normal;
    sceneSurfaceNormal(p, normal);
    output.surfacePoint = float4(p - sdfFrame.cameraPosition.xyz, 1.0);
    output.surfaceNormal = float4(sdfOctEncode(normal), 0.0, 0.0);

    // Occlusion first: it reads the eye ray's selection, which every shadow ray replaces.
#ifdef SDF_MASK_IDS
    output.surfaceNormal.z = -1.0;
    if (sdfFrame.trace.z > 0.0) output.surfaceNormal.z = ambientOcclusion(p, normal);
#else
    if (sdfFrame.trace.z > 0.0) output.terms.w = ambientOcclusion(p, normal);
#endif

    // The shadows as sdfLighting marches them, for the lights it marches them for.
    float sharpness = sdfFrame.trace.y;
    float3 shadowOrigin = p + normal * (2.0 * threshold + 1e-3);
    int lightCount = (int)sdfFrame.counts.y;
    int shadowed = 0;
#ifdef SDF_MASK_IDS
    // The first SDF_MASK_ID_LIGHTS shadowed lights that reach this surface, whichever they are.
    for (int i = 0; i < lightCount && shadowed < SDF_MASK_ID_LIGHTS; i++)
    {
        SdfLight light = sdfLights[i];
        if (light.colorShadow.w <= 0.5 || sharpness <= 0.0) continue;
        float3 axis = normalize(light.directionRange.xyz);
        float3 toLight = axis;
        float lightDistance = sdfFrame.counts.w;
        if (light.positionType.w > 0.5)
        {
            float3 offset = light.positionType.xyz - p;
            lightDistance = length(offset);
            toLight = offset / max(lightDistance, 1e-4);
            float range = light.directionRange.w;
            if (range > 0.0 && lightDistance >= range) continue;
            if (light.positionType.w > 1.5 && dot(toLight, axis) <= light.spot.x) continue;
        }
        if (dot(normal, toLight) <= 0.0) continue;
        float shadow = softShadow(shadowOrigin, toLight, lightDistance, sharpness);
        int slot = shadowed;
        shadowed++;
        float id = (float)i / 255.0;
        if (slot == 0) { output.terms.x = shadow; output.ids0.x = id; }
        else if (slot == 1) { output.terms.y = shadow; output.ids0.y = id; }
        else if (slot == 2) { output.terms.z = shadow; output.ids0.z = id; }
        else if (slot == 3) { output.terms.w = shadow; output.ids0.w = id; }
#if SDF_MASK_ID_LIGHTS > 4
        else if (slot == 4) { output.terms1.x = shadow; output.ids1.x = id; }
        else if (slot == 5) { output.terms1.y = shadow; output.ids1.y = id; }
        else if (slot == 6) { output.terms1.z = shadow; output.ids1.z = id; }
        else { output.terms1.w = shadow; output.ids1.w = id; }
#endif
    }
#else
    for (int i = 0; i < lightCount && shadowed < SDF_MASK_LIGHTS; i++)
    {
        SdfLight light = sdfLights[i];
        if (light.colorShadow.w <= 0.5) continue;
        int index = shadowed;
        shadowed++;
        if (sharpness <= 0.0) continue;
        float3 axis = normalize(light.directionRange.xyz);
        float3 toLight = axis;
        float attenuation = 1.0;
        float lightDistance = sdfFrame.counts.w;
        if (light.positionType.w > 0.5)
        {
            float3 offset = light.positionType.xyz - p;
            lightDistance = length(offset);
            toLight = offset / max(lightDistance, 1e-4);
            float range = light.directionRange.w;
            if (range > 0.0 && lightDistance >= range) continue;
            if (light.positionType.w > 1.5 && dot(toLight, axis) <= light.spot.x) continue;
        }
        if (dot(normal, toLight) <= 0.0) continue;
        float shadow = softShadow(shadowOrigin, toLight, lightDistance, sharpness);
        if (index == 0) output.terms.x = shadow;
        else if (index == 1) output.terms.y = shadow;
        else output.terms.z = shadow;
    }
#endif
    return output;
}
