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

struct Varyings
{
    float4 position : SV_Position;
    float2 ndc : TEXCOORD0;
};

struct SceneOutput
{
    float4 color : SV_Target0;
#ifdef SDF_GBUFFER
#ifdef SDF_GBUFFER_EXACT
    // EXPERIMENT: the normal in full precision. Rgba32Float: packed normal, toIrradiance.b, toSharp.b.
    float4 surface : SV_Target1;
    // Rgba16Float: toIrradiance.rg, toSharp.rg.
    float4 weights : SV_Target2;
#else
    // What the ambient pass needs of the surface: how much of the ambient irradiance and of what
    // the mirror direction shows it reflects, through occlusion and fog (the change the probes
    // make is linear in both), and its normal across the two alphas.
    float4 toIrradiance : SV_Target1;
    float4 toSharp : SV_Target2;
#endif
#endif
#if defined(SDF_ZERO_TARGETS)
    // EXPERIMENT: attachments that cost what an attachment costs and carry nothing.
    float4 zero1 : SV_Target1;
#if SDF_ZERO_TARGETS >= 2
    float4 zero2 : SV_Target2;
#endif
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
#elif defined(SDF_GBUFFER) && !defined(SDF_GBUFFER_SKY)
    // A frame that runs this program lights from the probes, whose light the ambient pass adds:
    // the ambient term is lit, and occluded, even where the sky's is dark.
    float probeGain = 1.0;
#else
    float probeGain = 0.0;
#endif
#if defined(SDF_REFLECTIONS) || defined(SDF_GBUFFER_TRACED)
    bool traced = surface.roughness <= sdfFrame.reflections.x;
#else
    bool traced = false;
#endif
    bool ambient = ambientIntensity > 0.0 || probeGain > 0.0;

    // Before anything else: occlusion reads the primary ray's selection, which every ray and
    // probe lookup below replaces. The ambient pass recomputes it by the same rule.
    float occlusion = 1.0;
    if (ambient && sdfFrame.trace.z > 0.0)
        occlusion = lerp(1.0, ambientOcclusion(p, normal), sdfFrame.trace.z);

    float3 color = surface.emissive + sdfLighting(p, normal, view, surface, bias, true, false);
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
#ifdef SDF_GBUFFER_TRACED
    // EXPERIMENT: negative where the ambient pass traces the reflection.
    if (traced) gToSharp = -gToSharp;
#endif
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

    SceneOutput output;
    if (!hit)
    {
        // The sky sits just past the farthest point the ray traced, so it is fogged like a
        // surface clipped there and no seam opens between them when the far plane is close.
        output.color = float4(sdfApplyFog(skyColor(direction), origin, direction, maxDistance), 1.0);
#ifdef SDF_GBUFFER
#ifdef SDF_GBUFFER_EXACT
        output.surface = float4(0.0, 0.0, 0.0, 0.0);
        output.weights = float4(0.0, 0.0, 0.0, 0.0);
#else
        output.toIrradiance = float4(0.0, 0.0, 0.0, 0.0);
        output.toSharp = float4(0.0, 0.0, 0.0, 0.0);
#endif
#endif
#if defined(SDF_ZERO_TARGETS)
        output.zero1 = float4(0.0, 0.0, 0.0, 0.0);
#if SDF_ZERO_TARGETS >= 2
        output.zero2 = float4(0.0, 0.0, 0.0, 0.0);
#endif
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
    // Lifted past the hit threshold so shadow and occlusion rays do not start inside it.
    float3 color = shadeSurface(p, normal, -direction, surface, 2.0 * threshold + 1e-3);

    float4 clip = mul(sdfFrame.viewProj, float4(p, 1.0));
#ifdef SDF_GBUFFER
    float fog = sdfFogOpacity(origin, direction, t);
    output.color = float4(lerp(color, sdfFrame.fogColor.rgb, fog), 1.0);
    float2 packedNormal = sdfOctEncode(normal);
#ifdef SDF_GBUFFER_EXACT
    float3 toIrradianceOut = gToIrradiance * (1.0 - fog);
    float3 toSharpOut = gToSharp * (1.0 - fog);
    output.surface = float4(packedNormal, toIrradianceOut.b, toSharpOut.b);
    output.weights = float4(toIrradianceOut.rg, toSharpOut.rg);
#else
    output.toIrradiance = float4(gToIrradiance * (1.0 - fog), packedNormal.x);
    output.toSharp = float4(gToSharp * (1.0 - fog), packedNormal.y);
#endif
#else
    output.color = float4(sdfApplyFog(color, origin, direction, t), 1.0);
#endif
#if defined(SDF_ZERO_TARGETS)
    output.zero1 = float4(0.0, 0.0, 0.0, 0.0);
#if SDF_ZERO_TARGETS >= 2
    output.zero2 = float4(0.0, 0.0, 0.0, 0.0);
#endif
#endif
    // Below 1, which means sky to the passes that read depth back, even at the far plane.
    output.depth = clamp(clip.z / clip.w, 0.0, 0.99999994);
    return output;
}
