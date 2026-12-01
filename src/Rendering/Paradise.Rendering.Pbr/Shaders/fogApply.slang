// Froxel pass 3: fogs each pixel with one filtered read of the integrated grid at the distance of
// what it sees.
#include "Common/fogUniforms.slang"

[[vk::binding(0, 0)]] Texture2D<float4> sourceColor;
[[vk::binding(1, 0)]] SamplerState linearSampler;
[[vk::binding(2, 0)]] Texture2D<float> captureDepthTexture;
[[vk::binding(4, 0)]] Texture3D<float4> integratedFog;

struct Varyings
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
};
[shader("vertex")]
Varyings vertexMain(uint vertexId : SV_VertexID)
{
    float2 p = float2((vertexId << 1) & 2, vertexId & 2);
    Varyings output;
    output.position = float4(p * 2 - 1, 0, 1);
    output.uv = float2(p.x, 1 - p.y);
    return output;
}
[shader("fragment")]
float4 fragmentMain(Varyings input) : SV_Target
{
    float4 color = sourceColor.SampleLevel(linearSampler, input.uv, 0);
    float depth = captureDepthTexture.Load(int3(int2(input.position.xy), 0));
    FogRay ray = fogRay(fog.invViewProj, input.uv, fog.albedo.w > 0.5, fog.cameraPos.xyz);
    float distance = fog.heightDistance.w;
    if (depth > 0)
    {
        float2 ndc = input.uv * float2(2, -2) + float2(-1, 1);
        float4 surface = mul(fog.invViewProj, float4(ndc, depth, 1));
        distance = min(length(surface.xyz / surface.w - ray.origin), distance);
    }
    // Texel z ends at slice boundary z + 1, so boundary b sits at texel coordinate b - 0.5. Short of
    // the first boundary the read fades in from no fog at StartDistance.
    float boundary = fogSliceCoordinate(distance) * fog.froxels.z;
    float4 integrated = integratedFog.SampleLevel(linearSampler, float3(input.uv, (boundary - 0.5) / fog.froxels.z), 0);
    integrated = lerp(float4(0, 0, 0, 1), integrated, saturate(boundary));
    return float4(color.rgb * integrated.a + integrated.rgb, color.a);
}
