// Traces this frame's rays for the irradiance probes: one texel per ray, a row per probe. Each
// ray returns the light arriving at the probe from its direction, the sky or a surface lit
// directly and, through last frame's probes, indirectly, so every frame adds a bounce.
// Alpha is the probe's validity: 0 inside a shape, 1 at a clear distance from every surface.
// A second target holds in r how far the ray went before it hit, or 6e4 if it hit nothing, from
// which sdfProbeDistances.slang keeps the probe's distances for visibility.

#define SDF_PROBES 1
#define SDF_PROBE_RAY_DISTANCE 1
#include "Common/sdfField.slang"

struct Varyings
{
    float4 position : SV_Position;
};

[shader("vertex")]
Varyings vertexMain(uint vertexId : SV_VertexID)
{
    float2 p = float2((vertexId << 1) & 2, vertexId & 2);
    Varyings output;
    output.position = float4(p * 2.0 - 1.0, 0.0, 1.0);
    return output;
}

struct ProbeRay
{
    float4 radiance : SV_Target0;
    float4 distance : SV_Target1;
};

[shader("fragment")]
ProbeRay fragmentMain(Varyings input)
{
    ProbeRay output;
    output.radiance = float4(0.0, 0.0, 0.0, 0.0);
    output.distance = float4(0.0, 0.0, 0.0, 0.0);
    int ray = (int)input.position.x;
    int probe = (int)input.position.y;
    int rays = (int)sdfGi.params.w;
    int countX = (int)sdfGi.counts.x;
    int countZ = (int)sdfGi.counts.z;
    float3 cell = float3((float)(probe % countX), (float)(probe / (countX * countZ)), (float)((probe / countX) % countZ));
    float3 origin = sdfGi.origin.xyz + cell * sdfGi.origin.w;

    // One sample that belongs to no ray: fold every shape.
    gCandidateCount = -1;
    gPlanesFrom = 0.0;
    float validity = saturate(sceneDistance(origin) / max(sdfGi.update.z, 1e-4));
    if (validity <= 0.0) return output;

    float3 direction = sdfGiRayDirection(ray, rays, sdfGi.rayRotation);
    float bounce = sdfGi.update.w;
    float reach = sdfGi.update.y;
    float3 radiance = sdfSecondaryRadiance(origin, direction, reach, SDF_PROBE_STEPS, true, bounce > 0.0, bounce);
    float t = gSecondaryT;
    // Bounded so that a moment, three times a mean, still fits the atlas's half floats: a probe
    // that reached infinity would never come back from it.
    output.radiance = float4(min(radiance, float3(1e4, 1e4, 1e4)), validity);
    // A miss found nothing within the reach and says nothing past it, so it goes in as far as
    // half floats hold and the blend caps it past every lookup, as if open: stored as the reach,
    // it would hide the probe from points beyond the reach, which can be nearer than the cap.
    output.distance = float4(t < 0.0 ? 6e4 : min(t, 6e4), 0.0, 0.0, 1.0);
    return output;
}
