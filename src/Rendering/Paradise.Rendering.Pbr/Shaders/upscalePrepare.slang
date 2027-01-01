// The render-size half of the temporal upscaler: for each render pixel, how the nearest surface around it moved, how much of its
// history belongs to it, and whether what is shown there changes. Motion leaves here without the projection's jitter, which the
// history does not have.
struct UpscalePrepareUniforms
{
    float4 screen; // texel size and pixels of the render size
    float4 parameters; // jitter's change since the previous frame in UV, relative view-depth tolerance, history valid
    float2 outputPixels;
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
[[vk::binding(8, 0)]] [format("rgba16f")] WTexture2D<float4> savedSurface; // view distance (0 for the sky), fast and slow mean brightness, whole part: frames in them, fraction: speed / 64

// Speeds are in output pixels a frame. A blended surface does not say how it moves, so what it leaves starts anew.
static const float BlendedSpeed = 63.0;
static const float MostFrames = 15.0;

float2 toClip(float2 uv)
{
    return uv * float2(2.0, -2.0) + float2(-1.0, 1.0);
}

float viewDistance(float4x4 inverseProjection, float2 uv, float depth)
{
    float4 view = mul(inverseProjection, float4(toClip(uv), depth, 1.0));
    return min(-view.z / view.w, 65504.0);
}

float brightness(int2 pixel)
{
    float luminance = dot(sceneColor.Load(int3(pixel, 0)).rgb, float3(0.2126, 0.7152, 0.0722));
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

// Only something nearer all around hid the surface. Something farther does not: the jitter of one frame passes by what is thinner
// than a render pixel, and the surface has a motion, so it was there.
bool wasVisible(int2 previousPixel, int2 last, bool sky, float nearestHidden)
{
    bool visible = false;
    for (int i = 0; i < 9 && !visible; i++)
    {
        // From the middle, which decides for nearly every pixel.
        int place = (i + 4) % 9;
        int2 tap = clamp(previousPixel + int2(place % 3, place / 3) - 1, int2(0), last);
        float distance = previousSurface.Load(int3(tap, 0)).r;
        visible = distance <= 0.0 || (!sky && distance > nearestHidden);
    }
    return visible;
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
    float mean = 0.0;
    for (int y = -1; y <= 1; y++)
    {
        for (int x = -1; x <= 1; x++)
        {
            int2 tap = clamp(pixel + int2(x, y), int2(0), last);
            mean += brightness(tap) / 9.0;
            float tapDepth = motionDepthTexture.Load(int3(tap, 0)).r;
            if (tapDepth > depth)
            {
                depth = tapDepth;
                nearest = tap;
            }
        }
    }

    float2 uv = (float2(nearest) + 0.5) * prepare.screen.xy;
    float4 motion = motionTexture.Load(int3(nearest, 0));
    bool sky = depth <= 0.0;
    bool blended = !sky && isBlended(nearest, depth, motion.w);
    if (sky) motion = cameraMotion(prepare.skyToPrevious, uv, 0.5);
    else if (blended) motion = cameraMotion(prepare.worldToPrevious, uv, depth);

    float2 previousUv = uv - motion.xy;
    int2 previousPixel = int2(previousUv * prepare.screen.zw);
    bool usable = prepare.parameters.w > 0.5 && motion.w > 0.5 && all(abs(motion) <= 65504.0) && all(previousUv >= 0.0) && all(previousUv < 1.0);
    if (usable)
    {
        float expected = viewDistance(prepare.previousInverseProjection, previousUv, motion.z);
        usable = wasVisible(previousPixel, last, sky, expected - max(1e-4, expected * prepare.parameters.z));
    }

    motion.xy -= prepare.parameters.xy;
    float speed = blended ? BlendedSpeed : min(length(motion.xy * prepare.outputPixels), BlendedSpeed - 1.0);
    float2 means = float2(mean);
    float frames = 0.0;
    float keep = 0.0;
    float doubt = 0.0;
    if (usable)
    {
        // Beside a moving edge a pixel takes the edge's motion and some of its color. Once the edge has gone that color is not its own.
        float packed = previousSurface.Load(int3(previousPixel, 0)).w;
        float previousSpeed = frac(packed) * 64.0;
        if (previousSpeed > BlendedSpeed - 0.5) keep = blended || blendedNear(pixel, last) ? 1.0 : 0.0;
        else keep = blended ? 1.0 : 1.0 - smoothstep(1.0, 3.0, abs(speed - previousSpeed));

        // Jitter makes the brightness around a pixel waver about one mean. When what is shown changes, a fast mean leaves a slow one.
        frames = min(floor(packed) + 1.0, MostFrames);
        means = previousSurface.SampleLevel(linearSampler, previousUv, 0.0).yz;
        float share = 1.0 / (frames + 1.0);
        means = lerp(means, float2(mean), max(float2(share), float2(0.3, 0.06)));
        doubt = smoothstep(0.08, 0.25, abs(means.x - means.y) / (max(means.x, means.y) + 0.02));
        means.y = lerp(means.y, means.x, doubt);
    }
    float ownDepth = captureDepthTexture.Load(int3(pixel, 0)).r;
    float ownDistance = ownDepth > 0.0 ? viewDistance(prepare.inverseProjection, (float2(pixel) + 0.5) * prepare.screen.xy, ownDepth) : 0.0;
    savedSurface.Store(pixel, float4(ownDistance, means, frames + speed / 64.0));
    preparedMotion.Store(pixel, float4(motion.xy, blended ? 1.0 : doubt, keep));
}
