// Froxel pass 2: integrates each column of cells front to back. Texel z holds the light gathered
// and the transmittance left from StartDistance to the far edge of slice z.
#include "Common/fogUniforms.slang"

[[vk::binding(0, 0)]] Texture3D<float4> froxelScattering;
[[vk::binding(2, 0)]] [format("rgba16f")] WTexture3D<float4> integratedFog;

[shader("compute")]
[numthreads(8, 8, 1)]
void computeMain(uint3 id : SV_DispatchThreadID)
{
    int3 cells = int3(fog.froxels.xyz);
    if (any(int2(id.xy) >= cells.xy)) return;
    float3 scattered = float3(0);
    float transmission = 1;
    float entry = fogSliceDistance(0);
    for (int slice = 0; slice < cells.z; slice++)
    {
        float exit = fogSliceDistance((slice + 1) / fog.froxels.z);
        float4 cell = froxelScattering.Load(int4(int2(id.xy), slice, 0));
        float segment = exp(-cell.a * (exit - entry));
        if (cell.a > 0.000001) scattered += transmission * (1 - segment) * cell.rgb / cell.a;
        transmission *= segment;
        integratedFog.Store(int3(int2(id.xy), slice), float4(scattered, transmission));
        entry = exit;
    }
}
