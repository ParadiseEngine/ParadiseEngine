// cutoutFixture.slang: a custom program whose alpha cutout is the stock one
// (MaterialProgramOptions.StockAlphaCutout), with a group-2 binding of its own, so its material
// group is not the stock layout the depth passes' cutout pipelines bind. AlphaCutoutTests.cs
// checks that its shadow and its prepass depth follow its alpha.
#include "Common/pbrInstancing.slang"

struct CutoutMaterial { float4 tint; };
[[vk::binding(7, 2)]] ConstantBuffer<CutoutMaterial> cutoutMaterial;

[shader("vertex")]
VertexOutput vertexMain(VertexInput input)
{
    return pbrTransformVertex(input, float3(0.0, 0.0, 0.0));
}

[shader("vertex")]
VertexOutput vertexMainInstanced(VertexInput input, uint instanceId : SV_InstanceID)
{
    return pbrTransformVertexInstanced(input, instanceId);
}

[shader("fragment")]
float4 fragmentMain(FragmentInput input) : SV_Target
{
    PbrSurface surface = resolvePbrSurface(input);
    surface.baseColor.rgb *= cutoutMaterial.tint.rgb;
    return shadeSurface(input, surface);
}
