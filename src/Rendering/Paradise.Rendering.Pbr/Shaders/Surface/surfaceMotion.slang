// The motion-vector program of a displacing surface: motionVectors.slang over the game's vertex
// hook, run twice a vertex, once where it is and once where it was, at the previous frame's time.
// A surface that does not displace draws its motion with the stock program. The surface history's entries come with it.
#include "Surface/surfaceCommon.slang"

struct SurfaceMotionDraw
{
    float4x4 currentMvp;
    float4x4 previousMvp;
    float4 params; // x: current palette base, y: previous palette base, z: history valid, w: previous frame's seconds
};

// pbrCore's `draw` holds binding 0, where the stock motion programs keep theirs.
[[vk::binding(3, 0)]] ConstantBuffer<SurfaceMotionDraw> surfaceMotion;
[[vk::binding(4, 0)]] StructuredBuffer<SurfaceMotionDraw> surfaceMotionDraws;
// The palette of the previous frame; group 1's jointMatrices is the current one.
[[vk::binding(10, 1)]] StructuredBuffer<float4x4> surfacePreviousJoints;

struct SurfaceMotionVaryings
{
    float4 position : SV_Position;
    float4 currentClip : TEXCOORD0;
    float4 previousClip : TEXCOORD1;
    nointerpolation float valid : TEXCOORD2;
};

SurfaceMotionVaryings surfaceProject(SurfaceMotionDraw motion, float3 current, float3 previous)
{
    SurfaceMotionVaryings output;
    output.currentClip = mul(motion.currentMvp, float4(current, 1.0));
    output.previousClip = mul(motion.previousMvp, float4(previous, 1.0));
    output.position = output.currentClip;
    output.valid = motion.params.z;
    return output;
}

SurfaceMotionVaryings surfaceMotionVertex(VertexInput input, SurfaceMotionDraw motion)
{
    float3 current = surfaceDisplaced(surfaceVertex(input.position, input.normal, input.texcoord, input.tangent,
        frame.time.x)).position;
    float3 previous = surfaceDisplaced(surfaceVertex(input.position, input.normal, input.texcoord, input.tangent,
        motion.params.w)).position;
    return surfaceProject(motion, current, previous);
}

float4x4 surfacePreviousSkin(float4 joints, float4 weights, float paletteBase)
{
    uint base = (uint)paletteBase;
    return surfacePreviousJoints[base + (uint)joints.x] * weights.x
         + surfacePreviousJoints[base + (uint)joints.y] * weights.y
         + surfacePreviousJoints[base + (uint)joints.z] * weights.z
         + surfacePreviousJoints[base + (uint)joints.w] * weights.w;
}

// motionVectors.slang's skinned path: the previous pose where history has a palette, the current
// one otherwise.
SurfaceMotionVaryings surfaceMotionVertexSkinned(VertexInputSkinned input, SurfaceMotionDraw motion)
{
    float4x4 currentSkin = float4x4(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1);
    float4x4 previousSkin = currentSkin;
    if (dot(input.weights, float4(1.0)) > 0.0001 && motion.params.x >= 0.0)
    {
        currentSkin = surfaceSkinInstanced(input.joints, input.weights, motion.params.x);
        previousSkin = currentSkin;
        if (motion.params.z > 0.5 && motion.params.y >= 0.0)
            previousSkin = surfacePreviousSkin(input.joints, input.weights, motion.params.y);
    }
    float3 current = surfaceDisplaced(surfaceSkinned(input, currentSkin, frame.time.x)).position;
    float3 previous = surfaceDisplaced(surfaceSkinned(input, previousSkin, motion.params.w)).position;
    return surfaceProject(motion, current, previous);
}

[shader("vertex")]
SurfaceMotionVaryings vertexMain(VertexInput input)
{
    return surfaceMotionVertex(input, surfaceMotion);
}

[shader("vertex")]
SurfaceMotionVaryings vertexMainSkinned(VertexInputSkinned input)
{
    return surfaceMotionVertexSkinned(input, surfaceMotion);
}

[shader("vertex")]
SurfaceMotionVaryings vertexMainInstanced(VertexInput input, uint instanceId : SV_InstanceID)
{
    return surfaceMotionVertex(input, surfaceMotionDraws[instanceId]);
}

[shader("vertex")]
SurfaceMotionVaryings vertexMainSkinnedInstanced(VertexInputSkinned input, uint instanceId : SV_InstanceID)
{
    return surfaceMotionVertexSkinned(input, surfaceMotionDraws[instanceId]);
}

// motionVectors.slang's fragment: divide after interpolation.
[shader("fragment")]
float4 fragmentMain(SurfaceMotionVaryings input) : SV_Target
{
    if (input.valid < 0.5 || input.previousClip.w <= 0.00001 || input.currentClip.w <= 0.00001)
        return float4(0.0);
    float3 currentNdc = input.currentClip.xyz / input.currentClip.w;
    float3 previousNdc = input.previousClip.xyz / input.previousClip.w;
    if (previousNdc.z < 0.0 || previousNdc.z > 1.0) return float4(0.0);
    return float4((currentNdc.xy - previousNdc.xy) * float2(0.5, -0.5), previousNdc.z, 1.0);
}

#include "Surface/surfaceHistory.slang"
