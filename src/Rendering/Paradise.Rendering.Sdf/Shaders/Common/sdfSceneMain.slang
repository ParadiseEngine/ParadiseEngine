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

#ifdef SDF_FROM_DEPTH
// MEASUREMENT (#493): in a grid scene, how far along its eye ray each pixel hit, which the eye
// depth pass marched (sdfEyeDepthMain.slang), -1 for the sky: this pass shades without marching.
[[vk::binding(18, 0)]] Texture2D<float> sdfEyeDepth;
#endif

#ifdef SDF_SHADOW_MASK
// The shadows and occlusion the mask pass marched at half resolution (sdfShadowMaskMain.slang),
// and where each of its texels' surfaces lies and faces: the *Masked programs, which the frames
// the mask pass runs in run (SdfShadowMaskFeature).
#ifndef SDF_MASK_IDS
[[vk::binding(15, 0)]] Texture2D<float4> sdfMaskTerms;
#endif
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
#ifdef SDF_FROM_DEPTH
    // Each texel holds the surface of its 2x2's top-left pixel (sdfShadowMaskMain.slang).
    float2 at = pixel * 0.5 - 0.25;
#else
    float2 at = pixel * 0.5 - 0.5;
#endif
    int2 base = int2(floor(at));
    float2 fraction = at - float2(base);
    float4 sum = float4(0.0, 0.0, 0.0, 0.0);
    float4 weight = float4(0.0, 0.0, 0.0, 0.0);
#ifdef SDF_MASK_IDS
    gTexelWeight = float4(0.0, 0.0, 0.0, 0.0);
    gMaskIdsValid = false;
#endif
    for (int k = 0; k < 4; k++)
    {
        int2 offset = int2(k & 1, k >> 1);
        int3 texel = int3(clamp(base + offset, int2(0, 0), int2((int)width - 1, (int)height - 1)), 0);
        float4 there = sdfMaskPoints.Load(texel);
        // A texel whose ray reached the sky.
        if (there.w <= 0.0) continue;
        float3 toThere = there.xyz - (p - sdfFrame.cameraPosition.xyz);
        if (abs(dot(toThere, normal)) > 4.0 * threshold + 0.05 * length(toThere)) continue;
        float4 packedNormal = sdfMaskNormals.Load(texel);
        if (dot(sdfOctDecode(packedNormal.xy), normal) < 0.9) continue;
        float2 bilinear = lerp(1.0 - fraction, fraction, float2(offset));
#ifdef SDF_MASK_IDS
        // The lights' shadows are looked up by light (sdfMaskedShadowById); the occlusion is in z.
        float4 terms = float4(-1.0, -1.0, -1.0, packedNormal.z);
        gTexelWeight[k] = bilinear.x * bilinear.y;
        gTexelXs[k] = texel.x;
        gTexelYs[k] = texel.y;
        gMaskIdsValid = true;
#else
        float4 terms = sdfMaskTerms.Load(texel);
#endif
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
    float depth : SV_Depth;
};

#ifdef SDF_GBUFFER
// shadeSurface's ambient weights, through occlusion, for the targets.
static float3 gToIrradiance = float3(0.0, 0.0, 0.0);
static float3 gToSharp = float3(0.0, 0.0, 0.0);
#endif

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
        occlusion = lerp(1.0, (gMaskValid & 8u) != 0u ? gMask.w : ambientOcclusion(p, normal), sdfFrame.trace.z);
#else
        occlusion = lerp(1.0, ambientOcclusion(p, normal), sdfFrame.trace.z);
#endif

    float3 color = surface.emissive + sdfLighting(p, normal, view, surface, bias, true, false);
#ifdef SDF_SHADOW_MASK
    // The mask is the eye ray's surface's: a reflection's marches its own.
    gMaskValid = 0u;
#ifdef SDF_MASK_IDS
    gMaskIdsValid = false;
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

[shader("fragment")]
SceneOutput fragmentMain(Varyings input)
{
    float4 nearPoint = mul(sdfFrame.invViewProj, float4(input.ndc, 0.0, 1.0));
    float4 farPoint = mul(sdfFrame.invViewProj, float4(input.ndc, 1.0, 1.0));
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
#ifdef SDF_FROM_DEPTH
    float t = sdfEyeDepth.Load(int3(int2(input.position.xy), 0));
    bool hit = t >= 0.0;
    t = max(t, 0.0);
    gRayT = t;
#else
    int maxSteps = (int)sdfFrame.counts.z;
    float t = 0.0;
#ifdef SDF_CONE
    // The tile's beam stayed clear of every surface this far along every ray of the tile. One that
    // reached the far end leaves the ray sky without a sample.
    t = sdfConeStarts.Load(int3(int2(sdfConeTile(input.ndc, float2((float)sdfCone.width, (float)sdfCone.height))), 0));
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

    SceneOutput output;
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
    sdfReadShadowMask(input.position.xy, p, normal, threshold);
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
