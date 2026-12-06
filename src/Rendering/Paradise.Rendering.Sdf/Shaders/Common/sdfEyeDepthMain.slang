// The eye-depth pass (SdfShadowMaskFeature): in the frames the shadow mask runs in, each pixel's eye
// ray marched as sdfSceneMain.slang marches it, writing how far along the ray it hit, or -1 where
// it reached the sky. The mask pass and the scene pass then read it instead of marching the eye
// rays again: marched a second time at the mask's resolution, the grid scenes' eye rays cost more
// than the shadows the mask saved them.
//
// Included by one entry file per field variant (sdfEyeDepth, *Grid, *Instanced), and for the grid
// ones once more with SDF_CONE for the frames the cone prepass ran in.

#include "sdfField.slang"

#ifdef SDF_CONE
#include "sdfCone.slang"
[[vk::binding(13, 0)]] Texture2D<float> sdfConeStarts;
[[vk::binding(14, 0)]] ConstantBuffer<SdfConeUniforms> sdfCone;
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
float fragmentMain(Varyings input) : SV_Target0
{
    float4 nearPoint = mul(sdfFrame.invViewProj, float4(input.ndc, 0.0, 1.0));
    float4 farPoint = mul(sdfFrame.invViewProj, float4(input.ndc, 1.0, 1.0));
    float3 origin = nearPoint.xyz / nearPoint.w;
    float3 span = farPoint.xyz / farPoint.w - origin;
    float spanLength = length(span);
    float3 direction = span / max(spanLength, 1e-6);
    float maxDistance = min(spanLength, sdfFrame.counts.w);
    float epsilon = sdfFrame.trace.x;
    sdfSelectCandidates(origin, direction, maxDistance,
        2.0 * sdfFrame.occlusion.x + 4.5 * max(epsilon, 1e-4), 4.5 * epsilon, epsilon, epsilon);

    int maxSteps = (int)sdfFrame.counts.z;
    float t = 0.0;
#ifdef SDF_CONE
    t = sdfConeStarts.Load(int3(int2(sdfConeTile(input.ndc, float2((float)sdfCone.width, (float)sdfCone.height))), 0));
    if (t > maxDistance) maxSteps = 0;
#endif
    for (int i = 0; i < maxSteps; i++)
    {
        gRayT = t;
        float clearance = sceneDistance(origin + direction * t);
        if (clearance < epsilon * (1.0 + t)) return t;
        t = sdfAdvance(t, clearance);
        if (t > maxDistance) break;
    }
    return -1.0;
}
