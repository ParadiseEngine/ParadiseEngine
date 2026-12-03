// EXPERIMENT (#472): the ambient pass adding the probes' light (SDF_PROBES) and the traced
// mirror reflections (SDF_REFLECTIONS) to the sky-lit image the scene pass wrote with its
// G-buffer (sdfExpScene*.slang). Where the reflection is traced the scene pass negated the
// mirror weights. The normal comes from the half-float targets' alphas, from a full-precision
// target (SDF_NORMAL_EXACT), or, where the reflection is traced, from folding the field again at
// the hit depth recovers (SDF_NORMAL_REFOLD).

#include "sdfField.slang"

[[vk::binding(4, 0)]] Texture2D<float> sdfDepthTexture;
#ifdef SDF_NORMAL_EXACT
// Rgba32Float: packed normal, toIrradiance.b, toSharp.b.
[[vk::binding(5, 0)]] Texture2D<float4> sdfExpSurfaceTexture;
// Rgba16Float: toIrradiance.rg, toSharp.rg.
[[vk::binding(6, 0)]] Texture2D<float4> sdfExpWeightsTexture;
#else
[[vk::binding(5, 0)]] Texture2D<float4> sdfToIrradianceTexture;
[[vk::binding(6, 0)]] Texture2D<float4> sdfToSharpTexture;
#endif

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
    int3 texel = int3(int2(input.position.xy), 0);
#ifdef SDF_NORMAL_EXACT
    float4 surfaceTexel = sdfExpSurfaceTexture.Load(texel);
    float4 weightsTexel = sdfExpWeightsTexture.Load(texel);
    float3 toIrradiance = float3(weightsTexel.rg, surfaceTexel.b);
    float3 toSharp = float3(weightsTexel.ba, surfaceTexel.a);
    float2 packedNormal = surfaceTexel.rg;
#else
    float4 toSharpTexel = sdfToSharpTexture.Load(texel);
    float3 toSharp = toSharpTexel.rgb;
#endif
    bool traced = toSharp.r < 0.0 || toSharp.g < 0.0 || toSharp.b < 0.0;
#ifdef SDF_PROBES
    float probeGain = sdfGi.params.x;
#else
    float probeGain = 0.0;
#endif
    if (!traced && probeGain <= 0.0) return float4(0.0, 0.0, 0.0, 0.0);
    float depth = sdfDepthTexture.Load(texel);
    if (depth >= 1.0) return float4(0.0, 0.0, 0.0, 0.0);
#ifndef SDF_NORMAL_EXACT
    float4 toIrradianceTexel = sdfToIrradianceTexture.Load(texel);
    float3 toIrradiance = toIrradianceTexel.rgb;
    float2 packedNormal = float2(toIrradianceTexel.a, toSharpTexel.a);
#endif

    SdfEyeRay ray = sdfEyeRay(input.ndc);
    float4 hit = mul(sdfFrame.invViewProj, float4(input.ndc, depth, 1.0));
    float3 p = hit.xyz / hit.w;
    float t = max(dot(p - ray.origin, ray.direction), 0.0);
    float epsilon = sdfFrame.trace.x;
    float3 normal = sdfOctDecode(packedNormal);
#ifdef SDF_NORMAL_REFOLD
    if (traced)
    {
        // The shapes the eye ray's hit reads, as the scene pass selected them for its march.
        sdfSelectCandidates(p, ray.direction, 0.0, 4.5 * max(epsilon, 1e-4) + 4.5 * epsilon * t, 0.0, 0.0, 0.0);
        gPlanesFrom = 0.0;
        sceneSurfaceNormal(p, normal);
    }
#endif
    float bias = 2.0 * epsilon * (1.0 + t) + 1e-3;

    float ambientIntensity = sdfFrame.trace.w;
    float3 mirror = reflect(ray.direction, normal);
    float3 skySharp = skyColor(mirror) * ambientIntensity;
    float3 irradianceChange = float3(0.0, 0.0, 0.0);
    float3 sharp = skySharp;
#ifdef SDF_PROBES
    if (probeGain > 0.0)
    {
        SdfProbeLight probes = sdfSampleProbes(p + normal * bias, normal, sdfGi.params.y > 0.5);
        float3 skyAmbient = skyIrradiance(normal) * ambientIntensity;
        irradianceChange = lerp(skyAmbient, sdfProbeIrradiance(probes, normal) * probeGain, probes.weight) - skyAmbient;
        sharp = lerp(skySharp, sdfProbeRadiance(probes, mirror) * probeGain, probes.weight);
    }
#endif
    if (traced) sharp = sdfTraceReflection(p + normal * bias, mirror);
    return float4(toIrradiance * irradianceChange + abs(toSharp) * (sharp - skySharp), 0.0);
}
