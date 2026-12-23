// The shadow caster of GPU-driven instances: each instance's model matrix through the view's visible
// list, projected by the light view the pass binds at a dynamic offset.
#include "Common/gpuDriven.slang"

struct ShadowCasterView
{
    float4x4 viewProj;
};

[[vk::binding(0, 0)]] StructuredBuffer<GpuInstanceDraw> instanceDraws;
[[vk::binding(1, 0)]] StructuredBuffer<uint> visibleInstances;
[[vk::binding(2, 0)]] ConstantBuffer<ShadowCasterView> shadowView;

struct VertexInput
{
    [[vk::location(0)]] float3 position : POSITION;
};

struct CasterOutput
{
    float4 position : SV_Position;
};

[shader("vertex")]
CasterOutput vertexMain(VertexInput input, uint instanceId : SV_InstanceID)
{
    float4x4 model = instanceDraws[visibleInstances[instanceId]].model;
    CasterOutput output;
    output.position = mul(shadowView.viewProj, mul(model, float4(input.position, 1.0)));
    return output;
}
