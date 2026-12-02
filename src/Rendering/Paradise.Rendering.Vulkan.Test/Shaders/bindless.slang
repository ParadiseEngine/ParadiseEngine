// A bindless table: each thread loads texel (0, 0) of the texture its index names, through a non-uniform index.

Texture2D bindlessTextures[];
RWStructuredBuffer<float4> bindlessResults;

[shader("compute")]
[numthreads(4, 1, 1)]
void bindlessMain(uint3 id : SV_DispatchThreadID)
{
    bindlessResults[id.x] = bindlessTextures[NonUniformResourceIndex(id.x)].Load(int3(0, 0, 0));
}
