// Motion of GPU-driven instances, as motionVectors.slang writes it for rigid draws: the current clip
// position from the instance's record, the previous one from its previous model matrix and the
// previous frame's view projection.
#include "Common/gpuDriven.slang"

struct MotionView
{
    float4x4 previousViewProj;
    uint frame;        // the current frame
    uint historyReady; // whether the previous frame's history is usable
};

[[vk::binding(0, 0)]] ConstantBuffer<MotionView> motionView;
[[vk::binding(1, 0)]] StructuredBuffer<GpuInstanceDraw> instanceDraws;
[[vk::binding(2, 0)]] StructuredBuffer<float4x4> previousModels;
[[vk::binding(3, 0)]] StructuredBuffer<GpuInstance> instances;
[[vk::binding(4, 0)]] StructuredBuffer<uint> visibleInstances;

struct VertexInput
{
    [[vk::location(0)]] float3 position : POSITION;
    [[vk::location(1)]] float3 normal : NORMAL;
    [[vk::location(2)]] float2 texcoord : TEXCOORD0;
    [[vk::location(3)]] float4 tangent : TANGENT;
};

struct Varyings
{
    float4 position : SV_Position;
    float4 currentClip : TEXCOORD0;
    float4 previousClip : TEXCOORD1;
    nointerpolation uint valid : TEXCOORD2;
};

[shader("vertex")]
Varyings vertexMain(VertexInput input, uint instanceId : SV_InstanceID)
{
    uint slot = visibleInstances[instanceId];
    float4 position = float4(input.position, 1.0);
    Varyings output;
    output.currentClip = mul(instanceDraws[slot].mvp, position);
    output.previousClip = mul(motionView.previousViewProj, mul(previousModels[slot], position));
    output.position = output.currentClip;
    output.valid = motionView.historyReady != 0 && instances[slot].firstFrame < motionView.frame ? 1 : 0;
    return output;
}

[shader("fragment")]
float4 fragmentMain(Varyings input) : SV_Target
{
    if (input.valid == 0 || input.previousClip.w <= 0.00001 || input.currentClip.w <= 0.00001)
        return float4(0.0);
    float3 currentNdc = input.currentClip.xyz / input.currentClip.w;
    float3 previousNdc = input.previousClip.xyz / input.previousClip.w;
    if (previousNdc.z < 0.0 || previousNdc.z > 1.0) return float4(0.0);
    return float4((currentNdc.xy - previousNdc.xy) * float2(0.5, -0.5), previousNdc.z, 1.0);
}
