// One level of the GPU-driven occlusion pyramid: each texel keeps the farthest depth of the 2x2 texels
// below it, the smallest under reversed Z. Level 0 is occlusionDepth.slang's 8-pixel tiles; the
// levels follow it in the same buffer, each half the size of the one before, rounded up.
struct PyramidLevel
{
    uint4 source; // x: first texel, y: width, z: height
    uint4 target; // x: first texel, y: width, z: height
};

[[vk::binding(0, 0)]] ConstantBuffer<PyramidLevel> level;
[[vk::binding(1, 0)]] RWStructuredBuffer<float> pyramid;

[shader("compute")]
[numthreads(8, 8, 1)]
void reduceLevel(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= level.target.y || id.y >= level.target.z) return;
    uint2 origin = id.xy * 2;
    uint2 last = min(origin + 1, uint2(level.source.y, level.source.z) - 1);
    float farthest = 1.0;
    for (uint y = origin.y; y <= last.y; y++)
    for (uint x = origin.x; x <= last.x; x++)
        farthest = min(farthest, pyramid[level.source.x + y * level.source.y + x]);
    pyramid[level.target.x + id.y * level.target.y + id.x] = farthest;
}
