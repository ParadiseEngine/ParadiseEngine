// Depth-only shadow caster using precombined light-view/model matrices. Matches the full PBR vertex
// stride while reading position only. With PARADISE_DEPTH_CUTOUT it also carries texture
// coordinates and binds the material in group 2, so fragmentCutout can discard where an
// alpha-masked material's base color is below its cutoff.

#ifdef PARADISE_DEPTH_CUTOUT
#include "Common/material.slang"
#endif

struct ShadowDrawUniforms
{
    float4x4 lightMvp; // light view-projection × model
    float4 params;     // x: joint palette base index (skinned casters only), yzw unused
};

[[vk::binding(0, 0)]]
#ifdef PARADISE_DEPTH_INSTANCED
StructuredBuffer<ShadowDrawUniforms> instances;
#else
ConstantBuffer<ShadowDrawUniforms> draw;
#endif

// The same palette buffer the main pass binds, in this program's own group 1. A skinned caster
// must pose its shadow with the pose that drew its mesh, or the character animates while its
// shadow stays in bind pose — which reads as a shadow bug and sends you looking in the wrong place.
[[vk::binding(0, 1)]]
StructuredBuffer<float4x4> jointMatrices;

#ifdef PARADISE_DEPTH_CUTOUT
// Every attribute of the rigid stream: the cutout reads texture coordinates, and the reflected
// layout of these fields is the stride the pipeline feeds.
struct VertexInput
{
    [[vk::location(0)]] float3 position : POSITION;
    [[vk::location(1)]] float3 normal   : NORMAL;
    [[vk::location(2)]] float2 texcoord : TEXCOORD0;
    [[vk::location(3)]] float4 tangent  : TANGENT;
};

struct CasterOutput
{
    float4 position : SV_Position;
    float2 texcoord : TEXCOORD0;
};
#else
struct VertexInput
{
    [[vk::location(0)]] float3 position : POSITION;
};

struct CasterOutput
{
    float4 position : SV_Position;
};
#endif

// Declares every attribute of the skinned mesh stream, not just the ones it reads: the vertex
// layout is reflected from these fields, so omitting the unused middle ones would compute a
// stride that does not match the buffer and silently sample the wrong vertices.
struct VertexInputSkinned
{
    [[vk::location(0)]] float3 position : POSITION;
    [[vk::location(1)]] float3 normal   : NORMAL;
    [[vk::location(2)]] float2 texcoord : TEXCOORD0;
    [[vk::location(3)]] float4 tangent  : TANGENT;
    [[vk::location(4)]] float4 joints   : JOINTS;
    [[vk::location(5)]] float4 weights  : WEIGHTS;
};

[shader("vertex")]
CasterOutput vertexMain(VertexInput input
#ifdef PARADISE_DEPTH_INSTANCED
    , uint instanceId : SV_InstanceID
#endif
)
{
#ifdef PARADISE_DEPTH_INSTANCED
    ShadowDrawUniforms draw = instances[instanceId];
#endif
    CasterOutput output;
    output.position = mul(draw.lightMvp, float4(input.position, 1.0));
#ifdef PARADISE_DEPTH_CUTOUT
    output.texcoord = input.texcoord;
#endif
    return output;
}

[shader("vertex")]
CasterOutput vertexMainSkinned(VertexInputSkinned input
#ifdef PARADISE_DEPTH_INSTANCED
    , uint instanceId : SV_InstanceID
#endif
)
{
#ifdef PARADISE_DEPTH_INSTANCED
    ShadowDrawUniforms draw = instances[instanceId];
#endif
    float total = input.weights.x + input.weights.y + input.weights.z + input.weights.w;
    float3 position = input.position;
    if (total > 0.0001 && draw.params.x >= 0.0)
    {
        uint base = (uint)draw.params.x;
        float4x4 skin = jointMatrices[base + (uint)input.joints.x] * input.weights.x
                      + jointMatrices[base + (uint)input.joints.y] * input.weights.y
                      + jointMatrices[base + (uint)input.joints.z] * input.weights.z
                      + jointMatrices[base + (uint)input.joints.w] * input.weights.w;
        position = mul(skin, float4(input.position, 1.0)).xyz;
    }
    CasterOutput output;
    output.position = mul(draw.lightMvp, float4(position, 1.0));
#ifdef PARADISE_DEPTH_CUTOUT
    output.texcoord = input.texcoord;
#endif
    return output;
}

#ifdef PARADISE_DEPTH_CUTOUT
// Writes no color: the caster's depth survives only where the material covers it.
[shader("fragment")]
void fragmentCutout(CasterOutput input)
{
    if (!materialCovers(materialCoverageAlpha(input.texcoord)))
        discard;
}
#endif
