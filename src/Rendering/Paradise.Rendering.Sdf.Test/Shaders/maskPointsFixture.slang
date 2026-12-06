// Copies the shadow mask's surface points (SdfTargets.MaskPoints) into a buffer the test reads back.

[[vk::binding(0, 0)]] Texture2D<float4> maskPoints;
[[vk::binding(1, 0)]] RWStructuredBuffer<float4> copiedPoints;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 id : SV_DispatchThreadID)
{
    uint width;
    uint height;
    maskPoints.GetDimensions(width, height);
    if (id.x >= width || id.y >= height) return;
    copiedPoints[id.y * width + id.x] = maskPoints.Load(int3(id.xy, 0));
}
