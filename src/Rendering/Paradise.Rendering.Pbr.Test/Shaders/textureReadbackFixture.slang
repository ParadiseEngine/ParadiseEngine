// Copies a sampled texture, texel for texel, into a buffer a test reads back.
[[vk::binding(0, 0)]]
Texture2D<float4> copiedTexture;
[[vk::binding(1, 0)]]
RWStructuredBuffer<float4> texels;

[shader("compute")]
[numthreads(8, 8, 1)]
void readbackMain(uint3 id: SV_DispatchThreadID)
{
    uint width, height;
    copiedTexture.GetDimensions(width, height);
    if (id.x < width && id.y < height)
        texels[id.y * width + id.x] = copiedTexture.Load(int3(id.xy, 0));
}
