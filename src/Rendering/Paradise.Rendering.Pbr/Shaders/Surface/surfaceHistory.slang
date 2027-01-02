// Where the history of a surface is, and how far to trust it: what temporal antialiasing and the temporal upscaler read of the
// materials that say something (MOTION_VECTORS.md, "The surface history"). Drawn after the motion vectors, over their depth, for
// those materials alone. surfaceMotion.slang includes it, so a surface shader's motion program has these entries too, and
// Shaders/surfaceHistory.slang is the same over the stock surface.
#ifndef PARADISE_SURFACE_HISTORY_SLANG
#define PARADISE_SURFACE_HISTORY_SLANG

#include "Common/gpuDriven.slang"

struct SurfaceHistoryDraw
{
    DrawUniforms instance;
    float4x4 previousMvp;
    float4 params; // as SurfaceMotionDraw's
};

struct SurfaceHistoryMaterial
{
    float4x4 previousViewProj; // of the previous frame, for GPU-driven instances
    float2 texcoordMotion;     // what takes a texture coordinate to where its pattern was in the previous frame
    float reactivity;          // negative: the opacity
    float previousSeconds;
    uint places;               // 1: the surface says where its history is; 0: only how far to trust it
    uint gpuFrame;             // the current frame of the GPU-driven instances
    uint gpuHistoryReady;
    uint padding;
};

[[vk::binding(5, 0)]] StructuredBuffer<SurfaceHistoryDraw> surfaceHistoryDraws;
[[vk::binding(6, 0)]] StructuredBuffer<DrawUniforms> surfaceGpuDraws;
[[vk::binding(7, 0)]] StructuredBuffer<uint> surfaceGpuVisible;
[[vk::binding(8, 0)]] StructuredBuffer<float4x4> surfaceGpuPreviousModels;
[[vk::binding(9, 0)]] StructuredBuffer<GpuInstance> surfaceGpuInstances;
// Group 3 is the lighting's in the main pass; this pass binds this block alone.
[[vk::binding(20, 3)]] ConstantBuffer<SurfaceHistoryMaterial> surfaceHistoryMaterial;

// How reactive a blended surface is for its opacity. More than one to one: a veil of a few percent that drifts is seen as soon as some
// frames of it are averaged. From a sixth on nothing of the frames before is kept.
static const float OpacityReactivity = 6.0;

// Nearer by this much, so that the depth these draws' own motion left does not hide them where two programs round differently.
static const float SurfaceHistorySlack = 1e-6;

// VertexOutput's fields written out: for WGSL slangc crashes on a struct inside a vertex entry's output, and gives the fields of a
// VertexOutput that no entry returns locations that collide.
struct SurfaceHistoryVertex
{
    float4 position : SV_Position;
    float3 worldPos : WORLDPOS;
    float3 worldNormal : NORMAL;
    float2 texcoord : TEXCOORD0;
    float4 worldTangent : TANGENT;
    float4 instanceHighlight : INSTANCEHIGHLIGHT;
    float3 objectPos : OBJECTPOS;
    nointerpolation uint instanceDrawIndex : INSTANCEDRAWINDEX;
    float4 currentClip : TEXCOORD1;
    float4 previousClip : TEXCOORD2;
    nointerpolation float valid : TEXCOORD3;
};

// What a fragment gets beside its FragmentInput, which is a parameter of its own: a struct around both is not valid WGSL.
struct SurfaceHistoryClips
{
    float4 currentClip : TEXCOORD1;
    float4 previousClip : TEXCOORD2;
    nointerpolation float valid : TEXCOORD3;
};

SurfaceHistoryVertex surfaceHistoryVertex(SurfaceVertex vertex, DrawUniforms instance, float4 previousClip, float valid)
{
    // As pbrTransformVertex.
    float3x3 modelLinear = (float3x3)instance.model;
    SurfaceHistoryVertex output;
    output.currentClip = mul(instance.mvp, float4(vertex.position, 1.0));
    output.position = output.currentClip;
    output.position.z += SurfaceHistorySlack * output.currentClip.w;
    output.worldPos = mul(instance.model, float4(vertex.position, 1.0)).xyz;
    output.worldNormal = mul((float3x3)instance.normalMatrix, vertex.normal);
    output.texcoord = vertex.texcoord;
    output.worldTangent = float4(mul(modelLinear, vertex.tangent.xyz), determinant(modelLinear) < 0.0 ? -vertex.tangent.w : vertex.tangent.w);
    output.instanceHighlight = instance.highlight;
    output.objectPos = vertex.position;
    output.instanceDrawIndex = 0;
    output.previousClip = previousClip;
    output.valid = valid;
    return output;
}

[shader("vertex")]
SurfaceHistoryVertex historyVertex(VertexInput input, uint instanceId : SV_InstanceID)
{
    SurfaceHistoryDraw history = surfaceHistoryDraws[instanceId];
    float3 previous = surfaceDisplaced(surfaceVertex(input.position, input.normal, input.texcoord, input.tangent,
        history.params.w)).position;
    return surfaceHistoryVertex(surfaceDisplaced(surfaceVertex(input.position, input.normal, input.texcoord, input.tangent,
        frame.time.x)), history.instance, mul(history.previousMvp, float4(previous, 1.0)), history.params.z);
}

[shader("vertex")]
SurfaceHistoryVertex historyVertexSkinned(VertexInputSkinned input, uint instanceId : SV_InstanceID)
{
    SurfaceHistoryDraw history = surfaceHistoryDraws[instanceId];
    float4x4 currentSkin = surfaceSkinInstanced(input.joints, input.weights, history.params.x);
    float4x4 previousSkin = currentSkin;
    if (dot(input.weights, float4(1.0)) > 0.0001 && history.params.x >= 0.0 && history.params.z > 0.5 && history.params.y >= 0.0)
        previousSkin = surfacePreviousSkin(input.joints, input.weights, history.params.y);
    float3 previous = surfaceDisplaced(surfaceSkinned(input, previousSkin, history.params.w)).position;
    return surfaceHistoryVertex(surfaceDisplaced(surfaceSkinned(input, currentSkin, frame.time.x)), history.instance,
        mul(history.previousMvp, float4(previous, 1.0)), history.params.z);
}

/// A GPU-driven instance, which no vertex hook places.
[shader("vertex")]
SurfaceHistoryVertex historyVertexGpu(VertexInput input, uint instanceId : SV_InstanceID)
{
    uint slot = surfaceGpuVisible[instanceId];
    float4 previous = mul(surfaceHistoryMaterial.previousViewProj, mul(surfaceGpuPreviousModels[slot], float4(input.position, 1.0)));
    bool valid = surfaceHistoryMaterial.gpuHistoryReady != 0 && surfaceGpuInstances[slot].firstFrame < surfaceHistoryMaterial.gpuFrame;
    return surfaceHistoryVertex(surfaceVertex(input.position, input.normal, input.texcoord, input.tangent, frame.time.x),
        surfaceGpuDraws[slot], previous, valid ? 1.0 : 0.0);
}

// How many pixels away the surface has a value, which it varies over the screen as a plane in perspective does: value * q and
// q = 1 / w change evenly over it. The least squares of three equations; known is false where the surface does not say.
float2 surfacePixelsTo(float3 from, float3 to, float q, inout bool known)
{
    float3 x = ddx(from * q) - to * ddx(q);
    float3 y = ddy(from * q) - to * ddy(q);
    float3 wanted = (to - from) * q;
    if (all(wanted == float3(0.0))) return float2(0.0);
    float xx = dot(x, x), xy = dot(x, y), yy = dot(y, y);
    float determinant = xx * yy - xy * xy;
    if (!(determinant > 1e-6 * xx * yy))
    {
        known = false;
        return float2(0.0);
    }
    float2 right = float2(dot(x, wanted), dot(y, wanted));
    return float2(right.x * yy - right.y * xy, right.y * xx - right.x * xy) / determinant;
}

float4 surfaceHistoryOf(FragmentInput input, float4 currentClip, float4 previousClip, float valid, float opacity)
{
    SurfaceHistory history;
    history.reactivity = surfaceHistoryMaterial.reactivity < 0.0 ? saturate(opacity * OpacityReactivity) : surfaceHistoryMaterial.reactivity;
    history.previousTexcoord = input.texcoord + surfaceHistoryMaterial.texcoordMotion;
    history.previousWorldPos = input.worldPos;
    history.previousTime = surfaceHistoryMaterial.previousSeconds;
#ifdef PARADISE_SURFACE_REPROJECTS
    reproject(input, history);
#endif
    bool known = true;
    float q = 1.0 / max(currentClip.w, 1e-5);
    float2 pixels = surfacePixelsTo(float3(input.texcoord, 0.0), float3(history.previousTexcoord, 0.0), q, known)
        + surfacePixelsTo(input.worldPos, history.previousWorldPos, q, known);
    // Divide after interpolation, as surfaceMotion.slang's fragment. What was there is as far along the previous frame's own surface.
    float3 currentNdc = currentClip.xyz / currentClip.w;
    float3 previousNdc = previousClip.xyz / previousClip.w;
    previousNdc += ddx(previousNdc) * pixels.x + ddy(previousNdc) * pixels.y;
    float reactivity = known ? saturate(history.reactivity) : 1.0;
    if (surfaceHistoryMaterial.places == 0 || valid < 0.5 || previousClip.w <= 0.00001 || currentClip.w <= 0.00001
        || !(previousNdc.z >= 0.0 && previousNdc.z <= 1.0))
        return float4(0.0, 0.0, 0.0, reactivity);
    // A depth of 0 says that nothing is known here, so the far plane is a little nearer.
    return float4((currentNdc.xy - previousNdc.xy) * float2(0.5, -0.5), max(previousNdc.z, 1e-7), reactivity);
}

[shader("fragment")]
float4 historyFragment(FragmentInput input, SurfaceHistoryClips clips) : SV_Target
{
    return surfaceHistoryOf(input, clips.currentClip, clips.previousClip, clips.valid, 1.0);
}

/// For a material that is cut out or takes its opacity: the surface is worked out for its alpha.
[shader("fragment")]
float4 historyFragmentCovered(FragmentInput input, SurfaceHistoryClips clips) : SV_Target
{
#ifdef SURFACE_HISTORY_OPACITY
    float opacity = SURFACE_HISTORY_OPACITY(input);
#else
    float opacity = surfaceOf(input).baseColor.a;
#endif
    if (!materialCovers(opacity)) discard;
    // As the shading leaves a transmissive surface's alpha.
    return surfaceHistoryOf(input, clips.currentClip, clips.previousClip, clips.valid,
        opacity * lerp(1.0, 0.12, saturate(materialUniforms().transmissionFactor)));
}

#endif // PARADISE_SURFACE_HISTORY_SLANG
