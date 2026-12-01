// The depth/normal prepass of GPU-driven instances: depthNormalPrepass.slang's rigid path, reading
// each instance's record through the view's visible list.
#include "Common/gpuDriven.slang"

[[vk::binding(0, 0)]] StructuredBuffer<GpuInstanceDraw> instanceDraws;
[[vk::binding(1, 0)]] StructuredBuffer<uint> visibleInstances;

struct VertexInput
{
    [[vk::location(0)]] float3 position : POSITION;
    [[vk::location(1)]] float3 normal   : NORMAL;
    [[vk::location(2)]] float2 texcoord : TEXCOORD0;
    [[vk::location(3)]] float4 tangent  : TANGENT;
};

struct Varyings
{
    float4 position : SV_Position;
    float3 worldNormal : NORMAL;
};

[shader("vertex")]
Varyings vertexMain(VertexInput input, uint instanceId : SV_InstanceID)
{
    GpuInstanceDraw draw = instanceDraws[visibleInstances[instanceId]];
    Varyings output;
    output.position = mul(draw.mvp, float4(input.position, 1.0));
    output.worldNormal = mul((float3x3)draw.normalMatrix, input.normal);
    return output;
}

[shader("fragment")]
float4 fragmentMain(Varyings input, bool isFrontFace: SV_IsFrontFace) : SV_Target
{
    float3 n = normalize(input.worldNormal);
    return float4(isFrontFace ? n : -n, 1.0);
}
