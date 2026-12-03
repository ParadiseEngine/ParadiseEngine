// The temporal resolve: blends this frame's jittered HDR scene color with the history, reprojected
// through the camera and clamped to the current frame's neighbourhood. Runs before bloom and
// tonemapping, on linear HDR, and writes the next frame's history, which is also the frame's
// scene color from here on.
//
// The SDF path's own copy of the approach of Paradise.Rendering.Pbr's taa.slang (luminance-
// compressed YCoCg clamp), so the SDF package keeps depending only on Paradise.Rendering. With no
// per-shape motion, a pixel's history is found by reprojecting the surface it hit, from depth,
// through last frame's camera; a shape that moved is kept from ghosting by the clamp.

struct SdfTemporalUniforms
{
    float4 screen;                   // xy texel size, zw resolution
    float4 parameters;               // x history weight, y variance gamma, z 1 = history valid
    float4x4 inverseViewProjection;  // this frame's camera without its jitter: NDC -> world
    float4x4 previousViewProjection; // the last submitted frame's camera without its jitter
};

[[vk::binding(0, 0)]] ConstantBuffer<SdfTemporalUniforms> sdfTemporal;
[[vk::binding(1, 0)]] Texture2D<float4> sdfCurrentColor;
// The scene pass's device depth, 1 where its ray reached the sky.
[[vk::binding(2, 0)]] Texture2D<float> sdfDepthTexture;
[[vk::binding(3, 0)]] Texture2D<float4> sdfHistoryColor;
[[vk::binding(4, 0)]] SamplerState sdfHistorySampler;

struct Varyings
{
    float4 position : SV_Position;
    float2 ndc : TEXCOORD0;
};

[shader("vertex")]
Varyings vertexMain(uint vertexId : SV_VertexID)
{
    float2 p = float2((vertexId << 1) & 2, vertexId & 2);
    Varyings output;
    output.position = float4(p * 2.0 - 1.0, 0.0, 1.0);
    output.ndc = p * 2.0 - 1.0;
    return output;
}

float3 sdfSaneColor(float3 color)
{
    return all(abs(color) <= 65504.0) ? clamp(color, 0.0, 65504.0) : float3(0.0, 0.0, 0.0);
}

// Bounding in luminance-compressed YCoCg keeps HDR highlights without one bright sample widening
// the box across the whole radiance range.
float3 sdfToClipSpace(float3 color)
{
    color /= 1.0 + dot(color, float3(0.2126, 0.7152, 0.0722));
    return float3(dot(color, float3(0.25, 0.5, 0.25)), (color.r - color.b) * 0.5,
        dot(color, float3(-0.25, 0.5, -0.25)));
}

float3 sdfFromClipSpace(float3 color)
{
    float3 rgb = max(float3(color.x + color.y - color.z, color.x + color.z, color.x - color.y - color.z), 0.0);
    return min(rgb / max(1.0 - dot(rgb, float3(0.2126, 0.7152, 0.0722)), 1e-5), 65504.0);
}

[shader("fragment")]
float4 fragmentMain(Varyings input) : SV_Target
{
    int2 pixel = int2(input.position.xy);
    int2 size = int2(sdfTemporal.screen.zw);
    float3 current = sdfSaneColor(sdfCurrentColor.Load(int3(pixel, 0)).rgb);
    if (sdfTemporal.parameters.z < 0.5) return float4(current, 1.0);

    // Where the surface at this pixel's centre is, or for the sky a point on the far plane, and
    // where that point was on last frame's screen. The history stands for pixel centres and the
    // jittered sample is taken as one of this pixel's, so a still camera maps each pixel onto itself.
    float depth = sdfDepthTexture.Load(int3(pixel, 0));
    float4 world = mul(sdfTemporal.inverseViewProjection, float4(input.ndc, depth, 1.0));
    float4 previousClip = mul(sdfTemporal.previousViewProjection, float4(world.xyz / world.w, 1.0));
    if (previousClip.w <= 0.0) return float4(current, 1.0);
    float2 previousUv = previousClip.xy / previousClip.w * float2(0.5, -0.5) + 0.5;
    if (any(previousUv < 0.0) || any(previousUv > 1.0)) return float4(current, 1.0);
    float3 history = sdfSaneColor(sdfHistoryColor.SampleLevel(sdfHistorySampler, previousUv, 0.0).rgb);

    float3 minimum = float3(1e10, 1e10, 1e10);
    float3 maximum = float3(-1e10, -1e10, -1e10);
    float3 mean = float3(0.0, 0.0, 0.0);
    float3 secondMoment = float3(0.0, 0.0, 0.0);
    for (int y = -1; y <= 1; y++)
    {
        for (int x = -1; x <= 1; x++)
        {
            int2 tap = clamp(pixel + int2(x, y), int2(0, 0), size - 1);
            float3 value = sdfToClipSpace(sdfSaneColor(sdfCurrentColor.Load(int3(tap, 0)).rgb));
            minimum = min(minimum, value);
            maximum = max(maximum, value);
            mean += value / 9.0;
            secondMoment += value * value / 9.0;
        }
    }
    float3 sigma = sqrt(max(secondMoment - mean * mean, 0.0));
    minimum = max(minimum, mean - sigma * sdfTemporal.parameters.y);
    maximum = min(maximum, mean + sigma * sdfTemporal.parameters.y);
    // The variance bound can leave out the pixel's own sample, a bright thin feature among dark
    // neighbours, and clamp a history that agrees with it away from it. The current sample is
    // always valid, so the box always holds it.
    float3 own = sdfToClipSpace(current);
    minimum = min(minimum, own);
    maximum = max(maximum, own);
    history = sdfFromClipSpace(clamp(sdfToClipSpace(history), minimum, maximum));

    // Fast motion keeps less history: it is resampled from farther and blurs.
    float2 uv = (float2(pixel) + 0.5) * sdfTemporal.screen.xy;
    float speed = length((previousUv - uv) * sdfTemporal.screen.zw);
    float weight = sdfTemporal.parameters.x * lerp(1.0, 0.5, saturate(speed / 16.0));
    return float4(sdfSaneColor(lerp(current, history, weight)), 1.0);
}
