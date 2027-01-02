// Rebuilds the output from the jittered render-size frames of some time, in linear HDR before exposure and bloom.
// The history has the output's size and no jitter. Its alpha is how much each pixel has gathered, in samples at the pixel's centre.
struct UpscaleUniforms
{
    float4 render; // texel size and pixels of the render size
    float4 output; // the same of the output size
    float2 jitter; // the camera's offset in render pixels
    float mostSamples; // what a settled pixel counts of its history
    float varianceGamma;
    float historyValid;
};
[[vk::binding(0, 0)]] ConstantBuffer<UpscaleUniforms> upscale;
[[vk::binding(1, 0)]] Texture2D<float4> sceneColor;
[[vk::binding(2, 0)]] Texture2D<float4> preparedMotion;
[[vk::binding(3, 0)]] Texture2D<float4> historyColor;
[[vk::binding(4, 0)]] SamplerState linearSampler;
[[vk::binding(5, 0)]] [format("rgba16f")] WTexture2D<float4> upscaledColor;
#ifdef PARADISE_SURFACE_HISTORY
[[vk::binding(6, 0)]] Texture2D<float4> surfaceHistory;
#endif

// How much of the most samples a pixel keeps that moves by more than a part of a pixel a frame: each such frame filters the history again.
static const float MovingShare = 0.07;
// The same where the surface says where its picture was, which is read with a sharper filter and held to looser bounds.
static const float PlacedShare = 0.3;

// How fast a sample's weight falls with its distance from the pixel's centre, in output pixels squared.
static const float Sharpness = 4.0;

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

// Rounds to what a half float holds, up or down by chance and right on average. A store cuts the rest off, and a history that is read
// back every frame would add up what was cut: a picture half a level of 255 too dark.
// An eighth of a step is added to the multiple. Not every GPU's exp2 is exact for whole numbers, so a step can be a hair short, and
// a multiple a hair under a half float is cut down to the one below: the darkening again, on GitHub's macOS runners as much as
// without any rounding. An eighth more lands on the same half float however the store rounds.
// Never past the most a half float holds: what lies above it is taken for a broken pixel and stored as black.
float3 roundToHalf(float3 color, int2 pixel)
{
    float2 place = float2(pixel) + upscale.jitter * 97.0;
    float chance = frac(52.9829189 * frac(dot(place, float2(0.06711056, 0.00583715))));
    float3 step = exp2(floor(log2(max(color, 6.103515625e-5))) - 10.0);
    return min((floor(color / step + chance) + 0.125) * step, 65504.0);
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

#ifdef PARADISE_SURFACE_HISTORY
float lanczos(float x)
{
    x = abs(x) * 3.14159265;
    return x < 1e-4 ? 1.0 : x >= 9.42477796 ? 0.0 : 3.0 * sin(x) * sin(x / 3.0) / (x * x);
}

// Lanczos over 6x6 texels, for a picture whose motion is known exactly: Catmull-Rom blurs fine lettering away within some frames.
// Limited to a little more than the range of the nearest four, as the stretch is, so that it does not ring around a highlight.
float4 samplePlacedHistory(float2 uv)
{
    float2 position = uv * upscale.output.zw - 0.5;
    int2 base = int2(floor(position));
    float2 f = position - float2(base);
    float columns[6], rows[6];
    for (int i = 0; i < 6; i++)
    {
        columns[i] = lanczos(float(i - 2) - f.x);
        rows[i] = lanczos(float(i - 2) - f.y);
    }
    float3 color = 0.0, low = 65504.0, high = 0.0;
    float total = 0.0, samples = 0.0;
    for (int y = 0; y < 6; y++)
    {
        for (int x = 0; x < 6; x++)
        {
            float4 texel = historyColor.Load(int3(clamp(base + int2(x, y) - 2, int2(0), int2(upscale.output.zw) - 1), 0));
            color += texel.rgb * (columns[x] * rows[y]);
            total += columns[x] * rows[y];
            if (x < 2 || x > 3 || y < 2 || y > 3) continue;
            low = min(low, texel.rgb);
            high = max(high, texel.rgb);
            samples += texel.a * (x == 2 ? 1.0 - f.x : f.x) * (y == 2 ? 1.0 - f.y : f.y);
        }
    }
    float3 spread = (high - low) * 0.5;
    return float4(saneColor(clamp(color / total, low - spread, high + spread)), samples);
}
#endif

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
    float weight = 0.0;
    float3 minimum = float3(1e10), maximum = float3(-1e10);
    float3 mean = float3(0.0), secondMoment = float3(0.0);
    for (int y = -1; y <= 1; y++)
    {
        for (int x = -1; x <= 1; x++)
        {
            float3 color = loadScene(base + int2(x, y));
            float2 offset = (float2(base + int2(x, y)) + 0.5 - position) * outputPixels;
            float tapWeight = exp(-Sharpness * dot(offset, offset));
            gathered += color * tapWeight;
            weight += tapWeight;
            float3 value = toClipSpace(color);
            minimum = min(minimum, value);
            maximum = max(maximum, value);
            mean += value / 9.0;
            secondMoment += value * value / 9.0;
        }
    }

    float4 motion = preparedMotion.Load(int3(base, 0));
    // Filtered, so that the edge of an uncovered surface does not follow the render pixels, and kept clear of what was rejected.
    float2 filtered = preparedMotion.SampleLevel(linearSampler, position * upscale.render.xy, 0.0).zw;
    float doubt = filtered.x;
    float keep = saturate(filtered.y * 2.0 - 1.0);
    float2 previousUv = uv - motion.xy;
#ifdef PARADISE_SURFACE_HISTORY
    float reactivity = saturate(surfaceHistory.SampleLevel(linearSampler, position * upscale.render.xy, 0.0).w);
#endif
    float samples = 0.0;
    float3 history = float3(0.0);
    if (upscale.historyValid > 0.5 && keep > 0.0 && all(previousUv >= 0.0) && all(previousUv < 1.0))
    {
#ifdef PARADISE_SURFACE_HISTORY
        bool placed = surfaceHistory.Load(int3(base, 0)).z > 0.0;
        float4 previous;
        if (placed) previous = samplePlacedHistory(previousUv);
        else previous = sampleHistory(previousUv);
#else
        float4 previous = sampleHistory(previousUv);
#endif
        float speed = length(motion.xy * upscale.output.zw);
        // A pixel that gathered much, of something that neither moves fast nor changes.
        float settled = smoothstep(0.15, 0.4, previous.a / max(upscale.mostSamples, 1e-3)) * (1.0 - saturate(speed / 4.0)) * (1.0 - doubt);
#ifdef PARADISE_SURFACE_HISTORY
        // What is known to be the same picture is let out of the bounds at once, and however fast it moves.
        if (placed) settled = smoothstep(0.02, 0.1, previous.a / max(upscale.mostSamples, 1e-3)) * (1.0 - doubt);
#endif
        float3 sigma = sqrt(max(secondMoment - mean * mean, 0.0)) * upscale.varianceGamma;
        float3 value = toClipSpace(previous.rgb);
        // Towards the mean, and not each channel by itself: a corner of the bounds can have a hue that no sample has, which would
        // stay behind a moving edge until it has averaged out.
        float3 away = value - mean;
        float3 room = select(away > 0.0, min(maximum - mean, sigma), min(mean - minimum, sigma));
        float3 shares = room / max(abs(away), 1e-6);
        float inside = saturate(min(shares.x, min(shares.y, shares.z)));
        float3 bounded = mean + away * inside;
        // A feature thinner than the samples' spacing is missed by most frames, and bounds from one frame would erase it.
        history = fromClipSpace(lerp(value, bounded, 1.0 - settled));
        // Every frame of motion filters the history once more, so a moving pixel keeps less of it.
#ifdef PARADISE_SURFACE_HISTORY
        float limit = upscale.mostSamples * lerp(1.0, placed ? PlacedShare : MovingShare, saturate(speed * 3.5)) * lerp(1.0, 0.3, doubt);
#else
        float limit = upscale.mostSamples * lerp(1.0, MovingShare, saturate(speed * 3.5)) * lerp(1.0, 0.3, doubt);
#endif
#ifdef PARADISE_SURFACE_HISTORY
        // Reactivity takes its part of the history's share in the pixel, as in taa.slang, and not of the samples: half of nine is still nine tenths.
        float share = (1.0 - reactivity) * upscale.mostSamples / (1.0 + upscale.mostSamples);
        limit = min(limit, share / (1.0 - share));
#endif
        samples = min(previous.a, limit) * keep * lerp(1.0, inside, doubt);
    }

    // A pixel that gathered little starts from a smooth picture of this frame, never from the nearest render pixel.
#ifdef PARADISE_SURFACE_HISTORY
    // Where this frame stands alone it is the stretch, whose filter is wider than the nearest samples'.
    gathered *= 1.0 - reactivity;
    weight *= 1.0 - reactivity;
    float seed = max(max(0.5 - samples, 0.0), reactivity);
#else
    float seed = max(0.5 - samples, 0.0);
#endif
    float3 color = history * samples + gathered;
    if (seed > 0.0) color += stretch(position) * seed;
    float total = samples + seed + weight;
    upscaledColor.Store(pixel, float4(saneColor(roundToHalf(color / total, pixel)), total));
}
