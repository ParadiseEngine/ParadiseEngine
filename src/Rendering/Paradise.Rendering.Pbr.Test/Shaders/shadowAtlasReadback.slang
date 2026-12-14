// Copies every texel of the shadow atlas (Depth32Float, one layer) into a buffer, so tests can compare
// the depth two renderers left in it exactly. The name shadowTexture binds it as a depth texture.
[[vk::binding(0, 0)]]
Texture2DArray<float> shadowTexture;
[[vk::binding(1, 0)]]
RWStructuredBuffer<float> atlasTexels;

[shader("compute")]
[numthreads(64, 1, 1)]
void readbackMain(uint3 id: SV_DispatchThreadID)
{
    uint width, height, layers;
    shadowTexture.GetDimensions(width, height, layers);
    if (id.x >= width * height) return;
    atlasTexels[id.x] = shadowTexture.Load(int4(int(id.x % width), int(id.x / width), 0, 0));
}
