// The ambient pass: adds the irradiance probes' light to the HDR target the scene pass wrote, in
// frames with probes and no traced reflections (a frame with both runs a scene program that
// looks the probes up itself). Each pixel recovers the scene pass's hit from depth and folds the field there
// again for its normal and material, rather than reading them from targets of their own.
//
// The scene pass lit every surface with the sky's ambient light. Ambient light is linear in the
// irradiance and in what the mirror direction shows (sdfAmbientWeights), and fog is linear in
// color, so this pass adds the difference the probes make, through the fog; the target
// accumulates it with additive blending. Keeping the probe lookup out of the scene pass keeps it
// from slowing that pass's every pixel.

#define SDF_PROBES 1
#include "Common/sdfField.slang"

// The scene pass's device depth, 1 where its ray reached the sky.
[[vk::binding(4, 0)]] Texture2D<float> sdfDepthTexture;

struct Varyings
{
    float4 position : SV_Position;
    float2 ndc : TEXCOORD0;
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
float4 fragmentMain(Varyings input) : SV_Target
{
    float probeGain = sdfGi.params.x;
    float depth = sdfDepthTexture.Load(int3(int2(input.position.xy), 0));
    if (depth >= 1.0 || probeGain <= 0.0) return float4(0.0, 0.0, 0.0, 0.0);

    SdfEyeRay ray = sdfEyeRay(input.ndc);
    float4 hit = mul(sdfFrame.invViewProj, float4(input.ndc, depth, 1.0));
    float3 p = hit.xyz / hit.w;
    float t = max(dot(p - ray.origin, ray.direction), 0.0);
    float epsilon = sdfFrame.trace.x;

    // The shapes the eye ray's samples around its hit read: the same reach, taken at the hit.
    sdfSelectCandidates(p, ray.direction, 0.0, 2.0 * sdfFrame.occlusion.x + 4.5 * max(epsilon, 1e-4) + 4.5 * epsilon * t,
        0.0, 0.0, 0.0);
    gPlanesFrom = 0.0;
    float3 normal;
    SdfSurface surface = sceneSurfaceNormal(p, normal);
    float3 view = -ray.direction;
    float bias = 2.0 * epsilon * (1.0 + t) + 1e-3;

    // Occlusion by the scene pass's rule, which applied it only where the sky lights; the probes
    // light everywhere, so here it applies wherever it has strength. Before the probe lookup,
    // which replaces the selection.
    float ambientIntensity = sdfFrame.trace.w;
    float occlusion = 1.0;
    if (sdfFrame.trace.z > 0.0)
        occlusion = lerp(1.0, ambientOcclusion(p, normal), sdfFrame.trace.z);
    float skyOcclusion = ambientIntensity > 0.0 ? occlusion : 1.0;

    float3 mirror = reflect(-view, normal);
    float3 skyAmbient = skyIrradiance(normal) * ambientIntensity;
    float3 skySharp = skyColor(mirror) * ambientIntensity;
    SdfProbeLight probes = sdfSampleProbes(p + normal * bias, normal, sdfGi.params.y > 0.5);
    float3 irradiance = lerp(skyAmbient, sdfProbeIrradiance(probes, normal) * probeGain, probes.weight);
    float3 sharp = lerp(skySharp, sdfProbeRadiance(probes, mirror) * probeGain, probes.weight);

    float3 toIrradiance;
    float3 toSharp;
    sdfAmbientWeights(surface, normal, view, toIrradiance, toSharp);
    float3 change = toIrradiance * (irradiance * occlusion - skyAmbient * skyOcclusion)
        + toSharp * (sharp * occlusion - skySharp * skyOcclusion);
    return float4(change * (1.0 - sdfFogOpacity(ray.origin, ray.direction, t)), 0.0);
}
