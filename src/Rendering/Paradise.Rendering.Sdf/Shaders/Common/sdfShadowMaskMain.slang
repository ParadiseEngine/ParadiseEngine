// The shadow mask pass (SdfShadowMaskFeature): one texel for every square of sdfMaskScale() pixels
// a side. Each texel takes the surface of one of its pixels (sdfMaskSamplePixel), where the
// eye-depth pass (sdfEyeDepthMain.slang) found it, and marches the shadows of the first
// SDF_MASK_LIGHTS shadowed lights and the ambient occlusion there, which the scene pass's *Masked
// programs then read for the pixels around it (sdfReadShadowMask in sdfSceneMain.slang). A term
// the texel's surface needs none of, a light facing away from it or out of range, is written
// negative.
//
// Included by one entry file per field variant: sdfShadowMask, *Grid and *Instanced.

#define SDF_SHADOW_MASK_PASS 1
#include "sdfField.slang"

// How far along its eye ray each pixel hit, -1 for the sky.
[[vk::binding(18, 0)]] Texture2D<float> sdfEyeDepth;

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
    // The eye ray of the pixel the texel takes its surface from, as sdfSceneMain.slang traces it:
    // the NDC of that pixel's middle in the frame. The mask is the frame divided by its scale and
    // rounded up, so the texel's own NDC is not on the frame's pixel grid; only the sign of each
    // axis is taken from it, which holds whichever way the backend turns its framebuffer.
    uint width;
    uint height;
    sdfEyeDepth.GetDimensions(width, height);
    int2 pixel = sdfMaskSamplePixel(int2(input.position.xy), int2((int)width, (int)height));
    float2 across = ((float2)pixel + 0.5) / float2((float)width, (float)height) * 2.0 - 1.0;
    float2 ndc = float2(ddx(input.ndc).x < 0.0 ? -across.x : across.x, ddy(input.ndc).y < 0.0 ? -across.y : across.y);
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

    float t = sdfEyeDepth.Load(int3(pixel, 0));

    MaskOutput output;
    output.terms = float4(-1.0, -1.0, -1.0, -1.0);
    output.surfacePoint = float4(0.0, 0.0, 0.0, 0.0);
    output.surfaceNormal = float4(0.0, 0.0, 0.0, 0.0);
    if (t < 0.0) return output;
    gRayT = t;

    gPlanesFrom = 0.0;
    float3 p = origin + direction * t;
    float threshold = epsilon * (1.0 + t);
    float3 normal;
    sceneSurfaceNormal(p, normal);
    output.surfacePoint = float4(p - sdfFrame.cameraPosition.xyz, 1.0);
    output.surfaceNormal = float4(sdfOctEncode(normal), 0.0, 0.0);

    // Occlusion first: it reads the eye ray's selection, which every shadow ray replaces.
    if (sdfFrame.trace.z > 0.0) output.terms.w = ambientOcclusion(p, normal);

    // The shadows as sdfLighting marches them, for the lights it marches them for.
    float sharpness = sdfFrame.trace.y;
    float3 shadowOrigin = p + normal * (2.0 * threshold + 1e-3);
    int lightCount = (int)sdfFrame.counts.y;
    int shadowed = 0;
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
    return output;
}
