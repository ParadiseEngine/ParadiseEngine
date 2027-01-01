// The render-size half of the temporal upscaler: for each render pixel, how the nearest surface around it moved, and whether the
// previous frame saw that surface. Motion leaves here without the projection's jitter, which the history does not have.
struct UpscalePrepareUniforms
{
    float4 screen; // texel size and pixels of the render size
    float4 parameters; // jitter's change since the previous frame in UV, relative view-depth tolerance, history valid
    float4x4 previousInverseProjection;
    float4x4 worldToPrevious; // this frame's clip space to the previous one's, for what does not move in the world
    float4x4 skyToPrevious; // the same by the camera's rotation alone
};
[[vk::binding(0, 0)]] ConstantBuffer<UpscalePrepareUniforms> prepare;
[[vk::binding(1, 0)]] Texture2D<float4> motionTexture;
[[vk::binding(2, 0)]] Texture2D<float4> motionDepthTexture; // of what wrote the motion, blended surfaces included
[[vk::binding(3, 0)]] Texture2D<float4> captureDepthTexture; // opaque surfaces alone
[[vk::binding(4, 0)]] Texture2D<float4> previousDepthTexture;
[[vk::binding(5, 0)]] [format("rgba16f")] WTexture2D<float4> preparedMotion; // xy motion in UV, z blended, w the share of history to keep
[[vk::binding(6, 0)]] [format("r32f")] WTexture2D<float> savedDepth;

float2 toClip(float2 uv)
{
    return uv * float2(2.0, -2.0) + float2(-1.0, 1.0);
}

float previousViewDepth(float2 uv, float depth)
{
    float4 view = mul(prepare.previousInverseProjection, float4(toClip(uv), depth, 1.0));
    return view.z / view.w;
}

// Motion and previous depth of a point that only the camera moved, in the motion texture's layout.
float4 cameraMotion(float4x4 toPrevious, float2 uv, float depth)
{
    float4 previous = mul(toPrevious, float4(toClip(uv), depth, 1.0));
    if (previous.w <= 0.00001) return float4(0.0);
    float3 ndc = previous.xyz / previous.w;
    return float4(uv - (ndc.xy * float2(0.5, -0.5) + 0.5), ndc.z, 1.0);
}

[shader("compute")]
[numthreads(8, 8, 1)]
void prepareMotion(uint3 dispatchId : SV_DispatchThreadID)
{
    int2 pixel = int2(dispatchId.xy);
    int2 last = int2(prepare.screen.zw) - 1;
    if (any(pixel > last)) return;
    savedDepth.Store(pixel, captureDepthTexture.Load(int3(pixel, 0)).r);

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
    float4 motion = motionTexture.Load(int3(nearest, 0));
    bool sky = depth <= 0.0;
    // Blended surfaces write no motion of their own. They are told from a surface without history by lying in front of the opaque one.
    bool blended = !sky && motion.w < 0.5 && depth > captureDepthTexture.Load(int3(nearest, 0)).r * 1.001 + 1e-7;
    if (sky) motion = cameraMotion(prepare.skyToPrevious, uv, 0.5);
    else if (blended) motion = cameraMotion(prepare.worldToPrevious, uv, depth);

    float keep = 0.0;
    float2 previousUv = uv - motion.xy;
    if (prepare.parameters.w > 0.5 && motion.w > 0.5 && all(abs(motion) <= 65504.0) && all(previousUv >= 0.0) && all(previousUv < 1.0))
    {
        int2 previousPixel = int2(previousUv * prepare.screen.zw);
        float expected = previousViewDepth(previousUv, motion.z);
        float tolerance = max(1e-4, abs(expected) * prepare.parameters.z);
        for (int y = -1; y <= 1 && keep < 0.5; y++)
        {
            for (int x = -1; x <= 1 && keep < 0.5; x++)
            {
                int2 tap = clamp(previousPixel + int2(x, y), int2(0), last);
                float tapDepth = previousDepthTexture.Load(int3(tap, 0)).r;
                bool seen = tapDepth <= 0.0;
                if (!sky && !(blended && seen))
                {
                    float view = previousViewDepth((float2(tap) + 0.5) * prepare.screen.xy, tapDepth);
                    // View space looks down -Z: a blended surface was visible unless something nearer covered it.
                    seen = tapDepth > 0.0 && (blended ? view < expected + tolerance : abs(view - expected) <= tolerance);
                }
                if (seen) keep = 1.0;
            }
        }
    }
    preparedMotion.Store(pixel, float4(motion.xy - prepare.parameters.xy, blended ? 1.0 : 0.0, keep));
}
