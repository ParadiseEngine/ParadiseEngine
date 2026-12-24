// issue594Fixture.slang: SCRATCH diagnostics for #594, not for merge. Fragment entries that differ only in
// whether they hold a `discard` that never runs, lit and as probes of the values the lighting starts from.
#include "Common/pbrCore.slang"

[shader("vertex")]
VertexOutput vertexMain(VertexInput input)
{
    return pbrTransformVertex(input, float3(0.0, 0.0, 0.0));
}

bool never(FragmentInput input)
{
    return input.position.x < -1.0;
}

float4 lit(FragmentInput input)
{
    PbrSurface surface = resolvePbrSurfaceUnmasked(input);
    return shadePbrCore(input, surface.N, surface.baseColor, surface.metallic, surface.roughness,
        surface.occlusion, surface.emissive);
}

[shader("fragment")]
float4 fragmentPlain(FragmentInput input) : SV_Target
{
    return lit(input);
}

[shader("fragment")]
float4 fragmentMasked(FragmentInput input) : SV_Target
{
    PbrSurface surface = resolvePbrSurfaceUnmasked(input);
    return shadePbrCoreMasked(input, surface.N, surface.baseColor, surface.metallic, surface.roughness,
        surface.occlusion, surface.emissive, materialCovers(surface.baseColor.a));
}

[shader("fragment")]
float4 fragmentDiscardLast(FragmentInput input) : SV_Target
{
    float4 color = lit(input);
    if (never(input))
        discard;
    return color;
}

[shader("fragment")]
float4 fragmentDiscardFirst(FragmentInput input) : SV_Target
{
    if (never(input))
        discard;
    return lit(input);
}

// A sample mask among the outputs is reported to turn an Apple GPU's triangle merging off.
struct CoverageOutput
{
    float4 color : SV_Target;
    uint coverage : SV_Coverage;
};

[shader("fragment")]
CoverageOutput fragmentPlainCoverage(FragmentInput input)
{
    CoverageOutput output;
    output.color = lit(input);
    output.coverage = 0xffffffffu;
    return output;
}

[shader("fragment")]
CoverageOutput fragmentDdxCoverage(FragmentInput input)
{
    PbrSurface surface = resolvePbrSurfaceUnmasked(input);
    CoverageOutput output;
    output.color = float4(ddx(surface.N), 1.0);
    output.coverage = 0xffffffffu;
    return output;
}

float3 roughnessProbe(FragmentInput input, PbrSurface surface)
{
    float3 V = normalize(frame.cameraPos.xyz - input.worldPos);
    return float3(applySpecularAntiAliasing(max(surface.roughness, 0.04), surface.N), dot(surface.N, V), input.isFrontFace ? 1.0 : 0.0);
}

#define PROBE(name, expr) \
[shader("fragment")] \
float4 name(FragmentInput input) : SV_Target \
{ \
    PbrSurface surface = resolvePbrSurfaceUnmasked(input); \
    return float4(expr, 1.0); \
} \
[shader("fragment")] \
float4 name##Discard(FragmentInput input) : SV_Target \
{ \
    PbrSurface surface = resolvePbrSurfaceUnmasked(input); \
    float3 value = expr; \
    if (never(input)) \
        discard; \
    return float4(value, 1.0); \
}

PROBE(fragmentDdx, ddx(surface.N))
PROBE(fragmentDdy, ddy(surface.N))
PROBE(fragmentRoughness, roughnessProbe(input, surface))
PROBE(fragmentNormal, frac(surface.N * 256.0))
PROBE(fragmentVaryingNormal, frac(input.worldNormal * 256.0))
PROBE(fragmentVaryingPosition, frac(input.worldPos * 256.0))
