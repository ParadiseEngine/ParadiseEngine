// Takes the scene's color from the render size to the output size with a Catmull-Rom filter, in linear HDR before exposure.
[[vk::binding(0, 0)]] Texture2D<float4> sourceColor;

struct Varyings
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
};

[shader("vertex")]
Varyings stretchVertex(uint id : SV_VertexID)
{
    float2 p = float2((id << 1) & 2, id & 2);
    Varyings output;
    output.position = float4(p * 2.0 - 1.0, 0.0, 1.0);
    output.uv = float2(p.x, 1.0 - p.y);
    return output;
}

[shader("fragment")]
float4 stretchFragment(Varyings input) : SV_Target
{
    uint width, height;
    sourceColor.GetDimensions(width, height);
    int2 last = int2(width, height) - 1;
    float2 position = input.uv * float2(width, height) - 0.5;
    int2 base = int2(floor(position));
    float2 f = position - float2(base);
    float2 weights[4];
    weights[0] = f * (-0.5 + f * (1.0 - 0.5 * f));
    weights[1] = 1.0 + f * f * (-2.5 + 1.5 * f);
    weights[2] = f * (0.5 + f * (2.0 - 1.5 * f));
    weights[3] = f * f * (-0.5 + 0.5 * f);

    float3 color = 0.0;
    float3 low = 65504.0;
    float3 high = 0.0;
    for (int y = 0; y < 4; y++)
    {
        for (int x = 0; x < 4; x++)
        {
            float3 texel = sourceColor.Load(int3(clamp(base + int2(x, y) - 1, int2(0), last), 0)).rgb;
            color += texel * (weights[x].x * weights[y].y);
            bool nearest = x > 0 && x < 3 && y > 0 && y < 3;
            low = nearest ? min(low, texel) : low;
            high = nearest ? max(high, texel) : high;
        }
    }
    // The filter's negative weights would ring around a highlight, which has no upper limit here: stay within the texels around.
    return float4(clamp(color, low, high), 1.0);
}
