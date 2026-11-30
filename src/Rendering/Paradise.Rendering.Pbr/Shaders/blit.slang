// Copies opaque/sky linear HDR color for refraction, packing opaque device depth into alpha
// (reversed Z: 1 near, 0 far and sky). Reject refracted samples nearer than the surface, which
// hold greater depth. Tone mapping belongs to composite.slang.

[[vk::binding(0, 0)]]
Texture2D<float4> sourceTexture;

[[vk::binding(1, 0)]]
SamplerState sourceSampler;

// Depth32Float viewed as unfilterable float (textureLoad only) — the loader's name-override
// table maps this exact name to the UnfilterableFloatTexture binding type.
[[vk::binding(2, 0)]]
Texture2D<float4> captureDepthTexture;

struct BlitVaryings
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
};

[shader("vertex")]
BlitVaryings vertexMain(uint vertexIndex: SV_VertexID)
{
    // The 3-vertex fullscreen-triangle trick, same as composite.
    BlitVaryings output;
    float2 uv = float2((vertexIndex << 1) & 2, vertexIndex & 2);
    output.position = float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
    output.uv = uv;
    return output;
}

[shader("fragment")]
float4 fragmentMain(BlitVaryings input) : SV_Target
{
    float3 color = sourceTexture.Sample(sourceSampler, input.uv).rgb;
    float depth = captureDepthTexture.Load(int3(int2(input.position.xy), 0)).r;
    return float4(color, depth);
}
