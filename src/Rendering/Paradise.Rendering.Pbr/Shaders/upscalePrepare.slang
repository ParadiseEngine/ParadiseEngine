// The render-size half of the temporal upscaler: for each render pixel, how the nearest surface around it moved, how much of its
// history belongs to it, and whether what is shown there changes. Motion leaves here without the projection's jitter, which the
// history does not have.
struct UpscalePrepareUniforms
{
    float4 screen; // texel size and pixels of the render size
    float4 parameters; // jitter's change since the previous frame in UV, relative view-depth tolerance, history valid
    float2 outputPixels;
    float2 jitterUv;
    float4x4 inverseProjection;
    float4x4 previousInverseProjection;
    float4x4 worldToPrevious; // this frame's clip space to the previous one's, for what does not move in the world
    float4x4 skyToPrevious; // the same by the camera's rotation alone
};
[[vk::binding(0, 0)]] ConstantBuffer<UpscalePrepareUniforms> prepare;
[[vk::binding(1, 0)]] Texture2D<float4> motionTexture;
[[vk::binding(2, 0)]] Texture2D<float4> motionDepthTexture; // of what wrote the motion, blended surfaces included
[[vk::binding(3, 0)]] Texture2D<float4> captureDepthTexture; // opaque surfaces alone
[[vk::binding(4, 0)]] Texture2D<float4> sceneColor;
[[vk::binding(5, 0)]] Texture2D<float4> previousSurface; // what savedSurface was in the previous frame
[[vk::binding(6, 0)]] SamplerState linearSampler;
[[vk::binding(7, 0)]] [format("rgba16f")] WTexture2D<float4> preparedMotion; // xy motion in UV, z how far its history is in doubt, w the share of it to keep
[[vk::binding(8, 0)]] [format("rgba16f")] WTexture2D<float4> savedSurface; // view distance (0 for the sky), how far the history's brightness and its pattern are off, speed
[[vk::binding(9, 0)]] Texture2D<float4> historyColor; // the output-size history the resolve is about to read
#ifdef PARADISE_SURFACE_HISTORY
[[vk::binding(10, 0)]] Texture2D<float4> surfaceHistory;
[[vk::binding(11, 0)]] Texture2D<float4> previousSurfaceHistory;
#include "Common/surfaceHistoryRead.slang"
#endif

// Speeds are in output pixels a frame. A blended surface does not say how it moves, so what it leaves starts anew.
static const float BlendedSpeed = 63.0;

float2 toClip(float2 uv)
{
    return uv * float2(2.0, -2.0) + float2(-1.0, 1.0);
}

float viewDistance(float4x4 inverseProjection, float2 uv, float depth)
{
    float4 view = mul(inverseProjection, float4(toClip(uv), depth, 1.0));
    return min(-view.z / view.w, 65504.0);
}

float brightness(float3 color)
{
    float luminance = dot(color, float3(0.2126, 0.7152, 0.0722));
    return luminance >= 0.0 && luminance <= 65504.0 ? luminance / (1.0 + luminance) : 0.0;
}

// Blended surfaces write no motion of their own. They are told from a surface without history by lying in front of the opaque one.
bool isBlended(int2 pixel, float depth, float motionValid)
{
    return motionValid < 0.5 && depth > captureDepthTexture.Load(int3(pixel, 0)).r * 1.001 + 1e-7;
}

bool blendedNear(int2 pixel, int2 last)
{
    bool found = false;
    for (int i = 0; i < 9 && !found; i++)
    {
        int2 tap = clamp(pixel + int2(i % 3, i / 3) - 1, int2(0), last);
        found = isBlended(tap, motionDepthTexture.Load(int3(tap, 0)).r, motionTexture.Load(int3(tap, 0)).w);
    }
    return found;
}

// Motion and previous depth of a point that only the camera moved, in the motion texture's layout.
float4 cameraMotion(float4x4 toPrevious, float2 uv, float depth)
{
    float4 previous = mul(toPrevious, float4(toClip(uv), depth, 1.0));
    if (previous.w <= 0.00001) return float4(0.0);
    float3 ndc = previous.xyz / previous.w;
    return float4(uv - (ndc.xy * float2(0.5, -0.5) + 0.5), ndc.z, 1.0);
}

struct Before
{
    bool visible;
    float slowest;
    float fastest;
};

// What the nine pixels around a place of the previous frame say. Only something nearer in all of them hid the surface. Something
// farther does not: the jitter of one frame passes by what is thinner than a render pixel, and the surface has a motion, so it was
// there. All their speeds count, because an output pixel lies up to half a render pixel from here and gathers from the ones around it.
Before lookBefore(int2 previousPixel, int2 last, bool sky, float nearestHidden)
{
    Before before = { false, 65504.0, 0.0 };
    for (int i = 0; i < 9; i++)
    {
        int2 tap = clamp(previousPixel + int2(i % 3, i / 3) - 1, int2(0), last);
        float4 surface = previousSurface.Load(int3(tap, 0));
        before.visible = before.visible || surface.r <= 0.0 || (!sky && surface.r > nearestHidden);
        before.slowest = min(before.slowest, surface.a);
        before.fastest = max(before.fastest, surface.a);
    }
    return before;
}

[shader("compute")]
[numthreads(8, 8, 1)]
void prepareMotion(uint3 dispatchId : SV_DispatchThreadID)
{
    int2 pixel = int2(dispatchId.xy);
    int2 last = int2(prepare.screen.zw) - 1;
    if (any(pixel > last)) return;

    int2 nearest = pixel;
    float depth = -1.0;
    for (int y = -1; y <= 1; y++)
    {
        for (int x = -1; x <= 1; x++)
        {
            int2 tap = clamp(pixel + int2(x, y), int2(0), last);
            float tapDepth = motionDepthTexture.Load(int3(tap, 0)).r;
            if (tapDepth > depth)
            {
                depth = tapDepth;
                nearest = tap;
            }
        }
    }

    float2 uv = (float2(nearest) + 0.5) * prepare.screen.xy;
#ifdef PARADISE_SURFACE_HISTORY
    // A pattern that moves over a surface uncovers nothing: speeds are compared without it.
    float2 surfaceMotion = motionTexture.Load(int3(nearest, 0)).xy;
    float4 motion = historyMotion(nearest);
#else
    float4 motion = motionTexture.Load(int3(nearest, 0));
#endif
    bool sky = depth <= 0.0;
    bool blended = !sky && isBlended(nearest, depth, motion.w);
    if (sky) motion = cameraMotion(prepare.skyToPrevious, uv, 0.5);
    else if (blended) motion = cameraMotion(prepare.worldToPrevious, uv, depth);

    float2 previousUv = uv - motion.xy;
    int2 previousPixel = int2(previousUv * prepare.screen.zw);
    bool usable = prepare.parameters.w > 0.5 && motion.w > 0.5 && all(abs(motion) <= 65504.0) && all(previousUv >= 0.0) && all(previousUv < 1.0);
    Before before = { false, 0.0, 0.0 };
    if (usable)
    {
        float expected = viewDistance(prepare.previousInverseProjection, previousUv, motion.z);
        before = lookBefore(previousPixel, last, sky, expected - max(1e-4, expected * prepare.parameters.z));
    }

    motion.xy -= prepare.parameters.xy;
#ifdef PARADISE_SURFACE_HISTORY
    if (sky || blended) surfaceMotion = motion.xy;
    else surfaceMotion -= prepare.parameters.xy;
    float speed = blended ? BlendedSpeed : min(length(surfaceMotion * prepare.outputPixels), BlendedSpeed - 1.0);
#else
    float speed = blended ? BlendedSpeed : min(length(motion.xy * prepare.outputPixels), BlendedSpeed - 1.0);
#endif
    float2 off = float2(0.0);
    float keep = 0.0;
    float doubt = 0.0;
    if (before.visible)
    {
        // Beside a moving edge a pixel takes the edge's motion and some of its color. Once the edge has gone that color is not its own.
        if (blended) keep = 1.0;
        else if (before.fastest > BlendedSpeed - 0.5) keep = blendedNear(pixel, last) ? 1.0 : 0.0;
        else keep = 1.0 - smoothstep(1.0, 3.0, max(speed - before.slowest, before.fastest - speed));

        // What is shown can change without moving: light, a screen, flowing water. Each sample is held against the history at the
        // sample's own place. One frame cannot tell a change from a feature the jitter happened on or missed, but those cancel out
        // over time: their sum for the brightness, and their size never beyond the contrast around for the pattern.
        float difference = 0.0, size = 0.0;
        float2 sum = float2(0.0), squares = float2(0.0);
        for (int y = -1; y <= 1; y++)
        {
            for (int x = -1; x <= 1; x++)
            {
                int2 tap = clamp(pixel + int2(x, y), int2(0), last);
                float2 tapUv = (float2(tap) + 0.5) * prepare.screen.xy - prepare.jitterUv - motion.xy;
                float2 pair = float2(brightness(sceneColor.Load(int3(tap, 0)).rgb), brightness(historyColor.SampleLevel(linearSampler, tapUv, 0.0).rgb));
                difference += (pair.x - pair.y) / 9.0;
                size += abs(pair.x - pair.y) / 9.0;
                sum += pair / 9.0;
                squares += pair * pair / 9.0;
            }
        }
        float2 contrast = sqrt(max(squares - sum * sum, 0.0));
        float level = max(sum.x, sum.y);
        float2 now = float2(difference / (level + 2.0 * (contrast.x + contrast.y) + 0.02), size / (contrast.x + contrast.y + 0.05 * level + 0.002));
        off = lerp(previousSurface.SampleLevel(linearSampler, previousUv, 0.0).yz, now, float2(0.15, 0.1));
        doubt = smoothstep(0.06, 0.2, abs(off.x));
        keep *= 1.0 - 0.95 * smoothstep(0.4, 0.5, off.y);
#ifdef PARADISE_SURFACE_HISTORY
        // What is at all reactive is held to what this frame shows around it, and so is what such a surface has just left: a thin veil
        // of smoke that goes changes too little from frame to frame to count as gone. Clear glass can say 0.
        float2 share = historyShare(pixel, previousPixel, last);
        keep *= share.x;
        doubt = max(doubt, smoothstep(0.0, 0.04, max(historyReactivity(pixel), share.y)));
#endif
    }
    float ownDepth = captureDepthTexture.Load(int3(pixel, 0)).r;
    float ownDistance = ownDepth > 0.0 ? viewDistance(prepare.inverseProjection, (float2(pixel) + 0.5) * prepare.screen.xy, ownDepth) : 0.0;
    savedSurface.Store(pixel, float4(ownDistance, off, speed));
    preparedMotion.Store(pixel, float4(motion.xy, blended ? 1.0 : doubt, keep));
}
