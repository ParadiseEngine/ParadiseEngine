// Copies the field cache's volume (SdfFieldCacheFeature) into a buffer, a texel a float4 in x, then
// y, then z order, which the backends cannot read back from a 3D texture themselves.
struct CacheReadback
{
    uint4 dims; // xyz texels
};

[[vk::binding(0, 0)]] Texture3D<float4> cacheVolume;
[[vk::binding(1, 0)]] RWStructuredBuffer<float4> cacheTexels;
[[vk::binding(2, 0)]] ConstantBuffer<CacheReadback> cacheReadback;

[shader("compute")]
[numthreads(4, 4, 4)]
void computeMain(uint3 id : SV_DispatchThreadID)
{
    uint3 dims = cacheReadback.dims.xyz;
    if (any(id >= dims)) return;
    cacheTexels[id.x + dims.x * (id.y + dims.y * id.z)] = cacheVolume.Load(int4(int3(id), 0));
}
