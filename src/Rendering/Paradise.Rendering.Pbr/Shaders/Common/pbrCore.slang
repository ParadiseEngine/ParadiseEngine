// PBR shader extension API. Individual includes expose noise, procedural recipes, lighting and
// surface resolution separately.
// Extension steps: displace vertices before pbrTransformVertex; modify resolvePbrSurface's
// PbrSurface; then call shadeSurface (or shadePbrCore for individual values). A surface a mask
// cuts out goes through shadeSurfaceMasked or shadePbrCoreMasked, which do not light what they cut.
// Games include Common/pbrCore.slang through the packaged Slang include path, add group-2 bindings
// from slot 7 and define entry points. See waterFixture.slang and surfaceFixture.slang for
// examples. The names a game shader may rely on, and what each shader API version changed, are
// in Shaders/SHADER_API.md; PARADISE_PBR_SHADER_API (shaderApi.slang) is the version.
#ifndef PARADISE_PBR_CORE_SLANG
#define PARADISE_PBR_CORE_SLANG

#include "shaderApi.slang"
#include "uniforms.slang"
#include "probes.slang"
#include "noise.slang"
#include "procedural.slang"
#include "shading.slang"
#include "surface.slang"

// --- extension seams + the stock surface path ---

/// The rigid vertex transform from explicit object-space components. Extensions displace the
/// position (and adjust the normal/tangent if they can) before calling; the skinned entry point
/// feeds its blended components through the same path.
VertexOutput pbrTransformVertex(float3 localPosition, float3 localNormal, float2 texcoord, float4 localTangent, DrawUniforms instance)
{
    VertexOutput output;
    output.position = mul(instance.mvp, float4(localPosition, 1.0));
    output.worldPos = mul(instance.model, float4(localPosition, 1.0)).xyz;
    output.objectPos = localPosition;
    output.worldNormal = mul((float3x3)instance.normalMatrix, localNormal);
    output.texcoord = texcoord;
    // A tangent lies in the surface, so it follows the model matrix itself; only the normal needs
    // the inverse transpose. A mirroring model reverses the frame, so the bitangent sign flips.
    float3x3 modelLinear = (float3x3)instance.model;
    float handedness = determinant(modelLinear) < 0.0 ? -localTangent.w : localTangent.w;
    output.worldTangent = float4(mul(modelLinear, localTangent.xyz), handedness);
    output.instanceHighlight = instance.highlight;
    output.instanceDrawIndex = 0;
    return output;
}

VertexOutput pbrTransformVertex(float3 localPosition, float3 localNormal, float2 texcoord, float4 localTangent)
{
    return pbrTransformVertex(localPosition, localNormal, texcoord, localTangent, draw);
}

/// The displacement seam: the standard vertex stream plus an object-space offset. float3(0,0,0)
/// is the stock rigid path.
VertexOutput pbrTransformVertex(VertexInput input, float3 localOffset)
{
    return pbrTransformVertex(input.position + localOffset, input.normal, input.texcoord, input.tangent);
}

/// Composes stock surface resolution and lighting; extensions can call either seam independently.
float4 shadePbr(FragmentInput input)
{
#ifdef PARADISE_PBR_EXTENDED_MATERIAL
    return shadeSurfaceMasked(input, resolveExtendedSurface<false>(input));
#else
    return shadeSurfaceMasked(input, resolvePbrSurfaceUnmasked(input));
#endif
}

/// <c>shadePbr</c> for a material that is not alpha-masked: the same color, with no <c>discard</c>.
float4 shadePbrUnmasked(FragmentInput input)
{
#ifdef PARADISE_PBR_EXTENDED_MATERIAL
    return shadeSurface(input, resolveExtendedSurface<false>(input));
#else
    return shadeSurface(input, resolvePbrSurfaceUnmasked(input));
#endif
}

#ifdef PARADISE_PBR_EXTENDED_MATERIAL
/// <c>shadePbr</c> and <c>shadePbrUnmasked</c> for a material that uses detail maps, triplanar mapping or parallax.
float4 shadePbrFeatured(FragmentInput input)
{
    return shadeSurfaceMasked(input, resolveExtendedSurface<true>(input));
}

float4 shadePbrUnmaskedFeatured(FragmentInput input)
{
    return shadeSurface(input, resolveExtendedSurface<true>(input));
}
#endif

#endif // PARADISE_PBR_CORE_SLANG
