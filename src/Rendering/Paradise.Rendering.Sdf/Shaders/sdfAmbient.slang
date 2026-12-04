// The ambient pass: adds the irradiance probes' light to the HDR target the scene pass wrote, in
// frames with probes and no traced reflections (a frame with both runs a scene program that
// looks the probes up itself). Each pixel recovers the scene pass's hit from depth and reads its
// normal and ambient weights from the targets sdfSceneGBuffer.slang writes beside it, and weighs
// the probes' visibility by their stored distances, so nothing here folds the field.
//
// The scene pass lit every surface with the sky's ambient light. Ambient light is linear in the
// irradiance and in what the mirror direction shows (sdfAmbientWeights), and fog is linear in
// color, so the scene pass's weights, through occlusion and fog, turn the difference the probes
// make into a change of the image; the target accumulates it with additive blending. Keeping the
// probe lookup out of the scene pass keeps it from slowing that pass's every pixel.

#define SDF_PROBES 1
#include "Common/sdfField.slang"

// The scene pass's device depth, 1 where its ray reached the sky.
[[vk::binding(4, 0)]] Texture2D<float> sdfDepthTexture;
// The scene pass's ambient weights through occlusion and fog, and its normal across the alphas.
[[vk::binding(5, 0)]] Texture2D<float4> sdfToIrradianceTexture;
[[vk::binding(6, 0)]] Texture2D<float4> sdfToSharpTexture;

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
    int3 texel = int3(int2(input.position.xy), 0);
    float depth = sdfDepthTexture.Load(texel);
    if (depth >= 1.0 || probeGain <= 0.0) return float4(0.0, 0.0, 0.0, 0.0);
    float4 toIrradiance = sdfToIrradianceTexture.Load(texel);
    float4 toSharp = sdfToSharpTexture.Load(texel);

    SdfEyeRay ray = sdfEyeRay(input.ndc);
    float4 hit = mul(sdfFrame.invViewProj, float4(input.ndc, depth, 1.0));
    float3 p = hit.xyz / hit.w;
    float t = max(dot(p - ray.origin, ray.direction), 0.0);
    float3 normal = sdfOctDecode(float2(toIrradiance.a, toSharp.a));
    // The scene pass's lift past the hit threshold.
    float bias = 2.0 * sdfFrame.trace.x * (1.0 + t) + 1e-3;

    // What the scene pass lit with, the sky, and what the probes have instead.
    float ambientIntensity = sdfFrame.trace.w;
    float3 mirror = reflect(ray.direction, normal);
    float3 skyAmbient = skyIrradiance(normal) * ambientIntensity;
    float3 skySharp = skyColor(mirror) * ambientIntensity;
    SdfProbeLight probes = sdfSampleProbes(p + normal * bias, normal, sdfGi.params.y > 0.5);
    float3 irradiance = lerp(skyAmbient, sdfProbeIrradiance(probes, normal) * probeGain, probes.weight);
    float3 sharp = lerp(skySharp, sdfProbeRadiance(probes, mirror) * probeGain, probes.weight);
    return float4(toIrradiance.rgb * (irradiance - skyAmbient) + toSharp.rgb * (sharp - skySharp), 0.0);
}
