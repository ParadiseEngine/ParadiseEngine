// Copies the depth + normal prepass's targets, texel for texel as stored, into a buffer a test reads
// back: the normal in xyz, the depth in w. The name prepassDepthTexture binds the depth as
// unfilterable float.
[[vk::binding(0, 0)]]
Texture2D<float4> prepassNormal;
[[vk::binding(1, 0)]]
Texture2D<float> prepassDepthTexture;
[[vk::binding(2, 0)]]
RWStructuredBuffer<float4> texels;

[shader("compute")]
[numthreads(8, 8, 1)]
void readbackMain(uint3 id: SV_DispatchThreadID)
{
    uint width, height;
    prepassNormal.GetDimensions(width, height);
    if (id.x < width && id.y < height)
        texels[id.y * width + id.x] = float4(prepassNormal.Load(int3(id.xy, 0)).xyz, prepassDepthTexture.Load(int3(id.xy, 0)));
}
