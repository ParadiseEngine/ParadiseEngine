// Rebuilds the output from the jittered render-size frames of some time, in linear HDR before exposure and bloom.
// The history has the output's size and no jitter. Its alpha is how much each pixel has gathered, in samples at the pixel's centre.
struct UpscaleUniforms
{
    float4 render; // texel size and pixels of the render size
    float4 output; // the same of the output size
    float4 parameters; // most samples kept, variance gamma, history valid
    float4 tuning;
    float2 jitter; // the camera's offset in render pixels
};
[[vk::binding(0, 0)]] ConstantBuffer<UpscaleUniforms> upscale;
[[vk::binding(1, 0)]] Texture2D<float4> sceneColor;
[[vk::binding(2, 0)]] Texture2D<float4> preparedMotion;
[[vk::binding(3, 0)]] Texture2D<float4> historyColor;
[[vk::binding(4, 0)]] SamplerState linearSampler;
[[vk::binding(5, 0)]] [format("rgba16f")] WTexture2D<float4> upscaledColor;

float3 saneColor(float3 color)
{
    return all(abs(color) <= 65504.0) ? clamp(color, 0.0, 65504.0) : float3(0.0);
}

// As in taa.slang: bounds in luminance-compressed YCoCg, which a single bright sample cannot open to the whole range of radiance.
float3 toClipSpace(float3 color)
{
    color /= 1.0 + dot(color, float3(0.2126, 0.7152, 0.0722));
    return float3(dot(color, float3(0.25, 0.5, 0.25)), (color.r - color.b) * 0.5, dot(color, float3(-0.25, 0.5, -0.25)));
}

float3 fromClipSpace(float3 color)
{
    float3 rgb = max(float3(color.x + color.y - color.z, color.x + color.z, color.x - color.y - color.z), 0.0);
    return min(rgb / max(1.0 - dot(rgb, float3(0.2126, 0.7152, 0.0722)), 1e-5), 65504.0);
}

float3 loadScene(int2 pixel)
{
    return saneColor(sceneColor.Load(int3(clamp(pixel, int2(0), int2(upscale.render.zw) - 1), 0)).rgb);
}

// The plain stretch's filter (stretch.slang) at a place among the jittered samples: what there is where nothing was gathered yet.
float3 stretch(float2 position)
{
    position -= 0.5;
    int2 base = int2(floor(position));
    float2 f = position - float2(base);
    float2 weights[4];
    weights[0] = f * (-0.5 + f * (1.0 - 0.5 * f));
    weights[1] = 1.0 + f * f * (-2.5 + 1.5 * f);
    weights[2] = f * (0.5 + f * (2.0 - 1.5 * f));
    weights[3] = f * f * (-0.5 + 0.5 * f);
    float3 color = 0.0, low = 65504.0, high = 0.0;
    for (int y = 0; y < 4; y++)
    {
        for (int x = 0; x < 4; x++)
        {
            float3 texel = loadScene(base + int2(x, y) - 1);
            color += texel * (weights[x].x * weights[y].y);
            bool nearest = x > 0 && x < 3 && y > 0 && y < 3;
            low = nearest ? min(low, texel) : low;
            high = nearest ? max(high, texel) : high;
        }
    }
    return clamp(color, low, high);
}

// Catmull-Rom in nine bilinear reads, so that a moving picture is not blurred again every frame.
float4 sampleHistory(float2 uv)
{
    float2 position = uv * upscale.output.zw;
    float2 centre = floor(position - 0.5) + 0.5;
    float2 f = position - centre;
    float2 w0 = f * (-0.5 + f * (1.0 - 0.5 * f));
    float2 w1 = 1.0 + f * f * (-2.5 + 1.5 * f);
    float2 w2 = f * (0.5 + f * (2.0 - 1.5 * f));
    float2 w3 = f * f * (-0.5 + 0.5 * f);
    float2 w12 = w1 + w2;
    float2 p0 = (centre - 1.0) * upscale.output.xy;
    float2 p3 = (centre + 2.0) * upscale.output.xy;
    float2 p12 = (centre + w2 / w12) * upscale.output.xy;
    // The four corners weigh at most 1/256 and are left out.
    float4 middle = historyColor.SampleLevel(linearSampler, p12, 0.0);
    float4 color = middle * (w12.x * w12.y);
    color += historyColor.SampleLevel(linearSampler, float2(p12.x, p0.y), 0.0) * (w12.x * w0.y);
    color += historyColor.SampleLevel(linearSampler, float2(p0.x, p12.y), 0.0) * (w0.x * w12.y);
    color += historyColor.SampleLevel(linearSampler, float2(p3.x, p12.y), 0.0) * (w3.x * w12.y);
    color += historyColor.SampleLevel(linearSampler, float2(p12.x, p3.y), 0.0) * (w12.x * w3.y);
    float total = w12.x * w12.y + w12.x * w0.y + w0.x * w12.y + w3.x * w12.y + w12.x * w3.y;
    return float4(saneColor(max(color.rgb / total, 0.0)), middle.a);
}

[shader("compute")]
[numthreads(8, 8, 1)]
void resolveUpscaled(uint3 dispatchId : SV_DispatchThreadID)
{
    int2 pixel = int2(dispatchId.xy);
    if (any(pixel >= int2(upscale.output.zw))) return;
    float2 uv = (float2(pixel) + 0.5) * upscale.output.xy;
    // Where the centre of this output pixel lies among the frame's samples, in render pixels.
    float2 position = uv * upscale.render.zw + upscale.jitter;
    int2 base = clamp(int2(floor(position)), int2(0), int2(upscale.render.zw) - 1);
    float2 outputPixels = upscale.output.zw * upscale.render.xy;

    float3 gathered = float3(0.0);
    float weight = 0.0, nearestWeight = 0.0;
    float3 minimum = float3(1e10), maximum = float3(-1e10);
    float3 mean = float3(0.0), secondMoment = float3(0.0);
    for (int y = -1; y <= 1; y++)
    {
        for (int x = -1; x <= 1; x++)
        {
            float3 color = loadScene(base + int2(x, y));
            float2 offset = (float2(base + int2(x, y)) + 0.5 - position) * outputPixels;
            float tapWeight = exp(-upscale.tuning.x * dot(offset, offset));
            gathered += color * tapWeight;
            weight += tapWeight;
            nearestWeight = max(nearestWeight, tapWeight);
            float3 value = toClipSpace(color);
            minimum = min(minimum, value);
            maximum = max(maximum, value);
            mean += value / 9.0;
            secondMoment += value * value / 9.0;
        }
    }

    float4 motion = preparedMotion.Load(int3(base, 0));
    // Filtered, so that the edge of an uncovered surface does not follow the render pixels.
    float2 kept = preparedMotion.SampleLevel(linearSampler, position * upscale.render.xy, 0.0).zw;
    float2 previousUv = uv - motion.xy;
    float samples = 0.0;
    float3 history = float3(0.0);
    if (upscale.parameters.z > 0.5 && kept.y > 0.0 && all(previousUv >= 0.0) && all(previousUv < 1.0))
    {
        float4 previous = sampleHistory(previousUv);
        float speed = length(motion.xy * upscale.output.zw);
        float still = (1.0 - saturate(speed * 2.0)) * (1.0 - kept.x);
        float3 sigma = sqrt(max(secondMoment - mean * mean, 0.0)) * upscale.parameters.y;
        float3 value = toClipSpace(previous.rgb);
        float3 bounded = clamp(value, max(minimum, mean - sigma), min(maximum, mean + sigma));
        // A feature thinner than the samples' spacing is missed by most frames. Only a sample near this pixel's centre can say
        // that what earlier frames found here is gone.
        float trust = lerp(1.0, saturate(nearestWeight * upscale.tuning.y), still);
        history = fromClipSpace(lerp(value, bounded, trust));
        float limit = upscale.parameters.x * lerp(1.0, 0.5, saturate(speed / 16.0)) * lerp(1.0, upscale.tuning.w, kept.x);
        samples = min(previous.a, limit) * kept.y;
    }

    // A pixel that gathered little starts from a smooth picture of this frame, never from the nearest render pixel.
    float seed = max(upscale.tuning.z - samples, 0.0);
    float3 color = history * samples + gathered;
    if (seed > 0.0) color += stretch(position) * seed;
    float total = samples + seed + weight;
    upscaledColor.Store(pixel, float4(saneColor(color / total), total));
}
