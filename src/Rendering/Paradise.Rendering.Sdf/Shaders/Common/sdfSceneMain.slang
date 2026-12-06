// The scene pass: sphere-traces the scene's analytic distance field from a fullscreen triangle
// into linear HDR and device depth. Lighting reads the same field: marched soft shadows,
// short-range ambient occlusion, and ambient light from the sky.
//
// Included by one entry file per program: sdfScene.slang lit by the sky, sdfSceneReflections.slang
// with SDF_REFLECTIONS, which traces mirror reflections, and sdfSceneProbesReflections.slang with
// SDF_PROBES as well, which lights from the irradiance probes. A frame with probes and no
// reflections runs sdfSceneGBuffer.slang, with SDF_GBUFFER: lit by the sky, it also writes what
// the ambient pass (sdfAmbient.slang) needs of each surface to add the probes' light.
// Code that marches the field costs frame time even where it does not run, so a frame runs the
// program with only what it uses. sdfField.slang holds the field and what every pass shares.

#include "sdfField.slang"

#ifdef SDF_CONE
// Where the eye rays of each 8x8 tile may start (sdfConeMain.slang): a program of the grid scenes
// that the cone prepass ran for, a program of its own (the *Cone entry files) so that a frame
// without the prepass runs the programs it always did.
#include "sdfCone.slang"
[[vk::binding(13, 0)]] Texture2D<float> sdfConeStarts;
[[vk::binding(14, 0)]] ConstantBuffer<SdfConeUniforms> sdfCone;
#endif

#ifdef SDF_SHADOW_MASK
// The shadows and occlusion the mask pass marched at the mask's resolution (sdfShadowMaskMain.slang),
// and where each of its texels' surfaces lies and faces: the *Masked programs, which the frames
// the mask pass runs in run (SdfShadowMaskFeature). Their eye rays the eye-depth pass marched
// (sdfEyeDepthMain.slang): they shade where it hit, without marching.
[[vk::binding(18, 0)]] Texture2D<float> sdfEyeDepth;
[[vk::binding(15, 0)]] Texture2D<float4> sdfMaskTerms;
[[vk::binding(16, 0)]] Texture2D<float4> sdfMaskPoints;
[[vk::binding(17, 0)]] Texture2D<float4> sdfMaskNormals;

// The mask's shadows and occlusion at the pixel whose center is at pixel, whose surface p faces
// normal: of the four texels around the pixel, bilinearly weighted, those whose surface lies on
// this one's tangent plane and faces its way, and of those for each term the texels that marched
// it. A term none of them gives is marched here, as the programs without the mask march it: at
// silhouettes, creases and the edges of what a light reaches.
void sdfReadShadowMask(float2 pixel, float3 p, float3 normal, float threshold)
{
    uint width;
    uint height;
    sdfMaskTerms.GetDimensions(width, height);
    // A texel holds the surface of the pixel sdfMaskSamplePixel picks: there it weighs 1.
    float scale = (float)sdfMaskScale();
    float2 at = (pixel - 0.5 - max(floor(scale * 0.5) - 1.0, 0.0)) / scale;
    int2 base = int2(floor(at));
    float2 fraction = at - float2(base);
    float4 sum = float4(0.0, 0.0, 0.0, 0.0);
    float4 weight = float4(0.0, 0.0, 0.0, 0.0);
    for (int k = 0; k < 4; k++)
    {
        int2 offset = int2(k & 1, k >> 1);
        int3 texel = int3(clamp(base + offset, int2(0, 0), int2((int)width - 1, (int)height - 1)), 0);
        float4 there = sdfMaskPoints.Load(texel);
        // A texel whose ray reached the sky.
        if (there.w <= 0.0) continue;
        float3 toThere = there.xyz - (p - sdfFrame.cameraPosition.xyz);
        if (abs(dot(toThere, normal)) > 4.0 * threshold + 0.05 * length(toThere)) continue;
        if (dot(sdfOctDecode(sdfMaskNormals.Load(texel).xy), normal) < 0.9) continue;
        float2 bilinear = lerp(1.0 - fraction, fraction, float2(offset));
        float4 terms = sdfMaskTerms.Load(texel);
        // Negative where the texel marched no such term: a light that does not reach it.
        float4 marched = step(float4(0.0, 0.0, 0.0, 0.0), terms);
        sum += terms * marched * (bilinear.x * bilinear.y);
        weight += marched * (bilinear.x * bilinear.y);
    }
    gMask = sum / max(weight, float4(1e-6, 1e-6, 1e-6, 1e-6));
    gMaskValid = (weight.x > 0.0 ? 1u : 0u) | (weight.y > 0.0 ? 2u : 0u) | (weight.z > 0.0 ? 4u : 0u) | (weight.w > 0.0 ? 8u : 0u);
}
#endif

struct Varyings
{
    float4 position : SV_Position;
    float2 ndc : TEXCOORD0;
};

#ifndef SDF_FALLBACK_PASS
struct SceneOutput
{
    float4 color : SV_Target0;
#ifdef SDF_GBUFFER
    // What the ambient pass needs of the surface: how much of the ambient irradiance and of what
    // the mirror direction shows it reflects, through occlusion and fog (the change the probes
    // make is linear in both), and its normal across the two alphas.
    float4 toIrradiance : SV_Target1;
    float4 toSharp : SV_Target2;
#endif
#ifdef SDF_DEFER_FALLBACK
    // The pixel's slot in the fallback pass's list, plus one, or 0 for a pixel it does not shade:
    // where the resolve pass (sdfSceneFallbackResolve.slang) writes what that pass shaded.
#ifdef SDF_GBUFFER
    float fallbackSlot : SV_Target3;
#else
    float fallbackSlot : SV_Target1;
#endif
#endif
    float depth : SV_Depth;
};
#endif

#ifdef SDF_GBUFFER
// shadeSurface's ambient weights, through occlusion, for the targets.
static float3 gToIrradiance = float3(0.0, 0.0, 0.0);
static float3 gToSharp = float3(0.0, 0.0, 0.0);
#endif

#ifdef SDF_SHADOW_MASK
// The eye ray's surface's occlusion, from the mask where it gives it, marched otherwise.
float sdfMaskedOcclusion(float3 p, float3 normal)
{
    if ((gMaskValid & 8u) != 0u) return gMask.w;
#ifdef SDF_DEFER_FALLBACK
    // The fallback pass shades the pixel again, marching this.
    if (sdfDefersFallback()) return 1.0;
#endif
    return ambientOcclusion(p, normal);
}
#endif

float3 shadeSurface(float3 p, float3 normal, float3 view, SdfSurface surface, float bias)
{
    float ambientIntensity = sdfFrame.trace.w;
#ifdef SDF_PROBES
    float probeGain = sdfGi.params.x;
#elif defined(SDF_GBUFFER)
    // A frame that runs this program lights from the probes, whose light the ambient pass adds:
    // the ambient term is lit, and occluded, even where the sky's is dark.
    float probeGain = 1.0;
#else
    float probeGain = 0.0;
#endif
#ifdef SDF_REFLECTIONS
    bool traced = surface.roughness <= sdfFrame.reflections.x;
#else
    bool traced = false;
#endif
    bool ambient = ambientIntensity > 0.0 || probeGain > 0.0;

    // Before anything else: occlusion reads the primary ray's selection, which every ray below
    // replaces. The ambient pass recomputes it by the same rule.
    float occlusion = 1.0;
    if (ambient && sdfFrame.trace.z > 0.0)
#ifdef SDF_SHADOW_MASK
        occlusion = lerp(1.0, sdfMaskedOcclusion(p, normal), sdfFrame.trace.z);
#else
        occlusion = lerp(1.0, ambientOcclusion(p, normal), sdfFrame.trace.z);
#endif

    float3 color = surface.emissive + sdfLighting(p, normal, view, surface, bias, true, false);
#ifdef SDF_SHADOW_MASK
    // The mask is the eye ray's surface's: a reflection's marches its own.
    gMaskValid = 0u;
#ifdef SDF_DEFER_FALLBACK
    // And so does a reflection's of a pixel that needed nothing marched: only the eye ray's
    // surface goes to the fallback pass.
    if (gFallback == 0) gFallback = -1;
#endif
#endif
    if (!ambient && !traced) return color;

    // Smooth surfaces show what lies in the mirror direction: the scene where it is traced,
    // otherwise the sky, or under probes their light from that side. Rough ones blur toward the
    // irradiance.
    float3 mirror = reflect(-view, normal);
    float3 irradiance = skyIrradiance(normal) * ambientIntensity;
    float3 sharp = skyColor(mirror) * ambientIntensity;
#ifdef SDF_PROBES
    if (probeGain > 0.0)
    {
        SdfProbeLight probes = sdfSampleProbes(p + normal * bias, normal, sdfGi.params.y > 0.5);
        irradiance = lerp(irradiance, sdfProbeIrradiance(probes, normal) * probeGain, probes.weight);
        sharp = lerp(sharp, sdfProbeRadiance(probes, mirror) * probeGain, probes.weight);
    }
#endif
#ifdef SDF_REFLECTIONS
    if (traced) sharp = sdfTraceReflection(p + normal * bias, mirror);
#endif
    float3 toIrradiance;
    float3 toSharp;
    sdfAmbientWeights(surface, normal, view, toIrradiance, toSharp);
#ifdef SDF_GBUFFER
    // The sky's light here; the ambient pass adds the difference the probes make.
    gToIrradiance = toIrradiance * occlusion;
    gToSharp = toSharp * occlusion;
#endif
    return color + (toIrradiance * irradiance + toSharp * sharp) * occlusion;
}

// What the scene pass writes at a pixel, without the fragment's semantics, so the fallback pass's
// compute program can return it too: WGSL takes a semantic as a location there, and two clash.
struct SdfScenePixel
{
    float4 color;
#ifdef SDF_GBUFFER
    float4 toIrradiance;
    float4 toSharp;
#endif
    float depth;
};

// The pixel whose center is at position, through ndc: what the scene pass writes there.
SdfScenePixel sdfScenePixel(float2 ndc, float2 position)
{
    float4 nearPoint = mul(sdfFrame.invViewProj, float4(ndc, 0.0, 1.0));
    float4 farPoint = mul(sdfFrame.invViewProj, float4(ndc, 1.0, 1.0));
    float3 origin = nearPoint.xyz / nearPoint.w;
    float3 span = farPoint.xyz / farPoint.w - origin;
    float spanLength = length(span);
    float3 direction = span / max(spanLength, 1e-6);
    float maxDistance = min(spanLength, sdfFrame.counts.w);
    float epsilon = sdfFrame.trace.x;

    // The selection also serves the samples around the hit point, so it reaches as far as they
    // read. A sample this far from the surface reads occluders as far again: the occlusion samples
    // sit up to the occlusion reach out, the rays they start a few thresholds. The march itself reads planes
    // from where they come within the hit threshold, the rule SdfField.TryRaycast hits by: any
    // later and a ray that starts inside that band, or grazes into it, would miss the plane.
    sdfSelectCandidates(origin, direction, maxDistance,
        2.0 * sdfFrame.occlusion.x + 4.5 * max(epsilon, 1e-4), 4.5 * epsilon, epsilon, epsilon);

    // The hit threshold grows with distance like a pixel's footprint, so far surfaces converge
    // in as few steps as near ones.
#ifdef SDF_SHADOW_MASK
    float t = sdfEyeDepth.Load(int3(int2(position), 0));
    bool hit = t >= 0.0;
    t = max(t, 0.0);
    gRayT = t;
#else
    int maxSteps = (int)sdfFrame.counts.z;
    float t = 0.0;
#ifdef SDF_CONE
    // The tile's beam stayed clear of every surface this far along every ray of the tile. One that
    // reached the far end leaves the ray sky without a sample.
    t = sdfConeStarts.Load(int3(int2(sdfConeTile(ndc, float2((float)sdfCone.width, (float)sdfCone.height))), 0));
    if (t > maxDistance) maxSteps = 0;
#endif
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

    SdfScenePixel output;
    if (!hit)
    {
        // The sky sits just past the farthest point the ray traced, so it is fogged like a
        // surface clipped there and no seam opens between them when the far plane is close.
        output.color = float4(sdfApplyFog(skyColor(direction), origin, direction, maxDistance), 1.0);
#ifdef SDF_GBUFFER
        output.toIrradiance = float4(0.0, 0.0, 0.0, 0.0);
        output.toSharp = float4(0.0, 0.0, 0.0, 0.0);
#endif
        output.depth = 1.0;
        return output;
    }

    // Samples around the hit point belong to no march: every selected plane takes part.
    gPlanesFrom = 0.0;
    float3 p = origin + direction * t;
    float threshold = epsilon * (1.0 + t);
    float3 normal;
    SdfSurface surface = sceneSurfaceNormal(p, normal);
#ifdef SDF_SHADOW_MASK
    sdfReadShadowMask(position, p, normal, threshold);
#endif
    // Lifted past the hit threshold so shadow and occlusion rays do not start inside it.
    float3 color = shadeSurface(p, normal, -direction, surface, 2.0 * threshold + 1e-3);

    float4 clip = mul(sdfFrame.viewProj, float4(p, 1.0));
#ifdef SDF_GBUFFER
    float fog = sdfFogOpacity(origin, direction, t);
    output.color = float4(lerp(color, sdfFrame.fogColor.rgb, fog), 1.0);
    float2 packedNormal = sdfOctEncode(normal);
    output.toIrradiance = float4(gToIrradiance * (1.0 - fog), packedNormal.x);
    output.toSharp = float4(gToSharp * (1.0 - fog), packedNormal.y);
#else
    output.color = float4(sdfApplyFog(color, origin, direction, t), 1.0);
#endif
    // Below 1, which means sky to the passes that read depth back, even at the far plane.
    output.depth = clamp(clip.z / clip.w, 0.0, 0.99999994);
    return output;
}

#ifndef SDF_FALLBACK_PASS
[shader("vertex")]
Varyings vertexMain(uint vertexId : SV_VertexID)
{
    // Fullscreen triangle: p in {0,2}, clip = p*2-1 in {-1,3}; clip xy is also the NDC the
    // fragment unprojects.
    float2 p = float2((vertexId << 1) & 2, vertexId & 2);
    Varyings output;
    output.position = float4(p * 2.0 - 1.0, 0.0, 1.0);
    output.ndc = p * 2.0 - 1.0;
    return output;
}

[shader("fragment")]
SceneOutput fragmentMain(Varyings input)
{
#ifdef SDF_DEFER_FALLBACK
    gFallbackEntry = uint4((uint)input.position.x, (uint)input.position.y, asuint(input.ndc.x), asuint(input.ndc.y));
#endif
    SdfScenePixel pixel = sdfScenePixel(input.ndc, input.position.xy);
    SceneOutput output;
    output.color = pixel.color;
#ifdef SDF_GBUFFER
    output.toIrradiance = pixel.toIrradiance;
    output.toSharp = pixel.toSharp;
#endif
#ifdef SDF_DEFER_FALLBACK
    output.fallbackSlot = (float)gFallbackSlot;
#endif
    output.depth = pixel.depth;
    return output;
}
#else
// The fallback pass (the *Fallback entry files): the pixels the masked scene pass listed, shaded
// again with the terms the mask did not give them marched. It writes what it shades to
// sdfFallbackResults, a texel each in list order, which the resolve pass then writes over what the
// scene pass wrote: a storage texture of its own, so the HDR target needs no storage usage, which
// can cost a render target its compression.
#include "sdfFallback.slang"
[[vk::binding(19, 0)]] RWStructuredBuffer<Atomic<uint>> sdfFallbackCount;
[[vk::binding(20, 0)]] RWStructuredBuffer<uint4> sdfFallbackPixels;
// A listed pixel's color, and the G-buffer program's two ambient targets after it (sdfFallbackTexel).
[[vk::binding(21, 0)]] [format("rgba16f")] WTexture2D<float4> sdfFallbackResults;

// The groups the fallback pass dispatches (SdfSceneFeature.FallbackGroups), each thread shading
// every such-th listed pixel: the list's length is known only on the GPU. No thread waits on
// another, so the pass is valid where WGSL asks barriers to sit in uniform control flow.
static const uint SDF_FALLBACK_GROUPS = 256u;

[shader("compute")]
[numthreads(64, 1, 1)]
void fallbackMain(uint3 id : SV_DispatchThreadID)
{
    uint capacity;
    uint stride;
    sdfFallbackPixels.GetDimensions(capacity, stride);
    uint count = min(sdfFallbackCount[0].load(), capacity);
    for (uint i = id.x; i < count; i += SDF_FALLBACK_GROUPS * 64u)
    {
        uint4 entry = sdfFallbackPixels[i];
        SdfScenePixel output = sdfScenePixel(asfloat(entry.zw), float2(entry.xy) + 0.5);
        sdfFallbackResults.Store(sdfFallbackTexel(i * SDF_FALLBACK_RESULTS), output.color);
#ifdef SDF_GBUFFER
        sdfFallbackResults.Store(sdfFallbackTexel(i * SDF_FALLBACK_RESULTS + 1u), output.toIrradiance);
        sdfFallbackResults.Store(sdfFallbackTexel(i * SDF_FALLBACK_RESULTS + 2u), output.toSharp);
#endif
    }
}

// After fallbackMain: the list empty for the next frame's scene pass.
[shader("compute")]
[numthreads(1, 1, 1)]
void fallbackResetMain(uint3 id : SV_DispatchThreadID)
{
    sdfFallbackCount[0].store(0u);
}
#endif
