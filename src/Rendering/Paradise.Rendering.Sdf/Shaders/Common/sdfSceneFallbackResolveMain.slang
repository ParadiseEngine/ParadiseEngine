// The fallback pass's resolve (SdfSceneFeature): over what the masked scene pass wrote, each pixel
// the fallback pass shaded again (sdfSceneMain.slang, SDF_FALLBACK_PASS) takes what it shaded, read
// from its slot in the list; every other pixel keeps the scene pass's. A raster pass rather than the
// fallback pass's own storage writes, so the scene's targets need no storage usage.
//
// Included by sdfSceneFallbackResolve.slang, for the programs lit by the sky, and with SDF_GBUFFER
// by sdfSceneGBufferFallbackResolve.slang, which also writes the two ambient targets.

#include "sdfFallback.slang"

[[vk::binding(21, 0)]] Texture2D<float4> sdfFallbackResults;
// Each pixel's slot in the list, plus one, or 0 for a pixel the fallback pass did not shade.
[[vk::binding(22, 0)]] Texture2D<float> sdfFallbackSlots;

struct Varyings
{
    float4 position : SV_Position;
};

struct ResolveOutput
{
    float4 color : SV_Target0;
#ifdef SDF_GBUFFER
    float4 toIrradiance : SV_Target1;
    float4 toSharp : SV_Target2;
#endif
};

[shader("vertex")]
Varyings vertexMain(uint vertexId : SV_VertexID)
{
    float2 p = float2((vertexId << 1) & 2, vertexId & 2);
    Varyings output;
    output.position = float4(p * 2.0 - 1.0, 0.0, 1.0);
    return output;
}

[shader("fragment")]
ResolveOutput fragmentMain(Varyings input)
{
    float slot = sdfFallbackSlots.Load(int3(int2(input.position.xy), 0));
    if (slot < 0.5) discard;
    uint first = ((uint)slot - 1u) * SDF_FALLBACK_RESULTS;
    ResolveOutput output;
    output.color = sdfFallbackResults.Load(int3(sdfFallbackTexel(first), 0));
#ifdef SDF_GBUFFER
    output.toIrradiance = sdfFallbackResults.Load(int3(sdfFallbackTexel(first + 1u), 0));
    output.toSharp = sdfFallbackResults.Load(int3(sdfFallbackTexel(first + 2u), 0));
#endif
    return output;
}
