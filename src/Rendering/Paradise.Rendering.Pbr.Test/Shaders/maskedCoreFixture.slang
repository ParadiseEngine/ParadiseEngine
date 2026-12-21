// maskedCoreFixture.slang: an extension that hands its cutout to the lighting seam
// (shadePbrCoreMasked) instead of discarding ahead of it, so the fragments its mask cuts out are
// not lit. AlphaCutoutTests.cs checks that it draws what surfaceFixture.slang, which discards in
// resolvePbrSurface, draws.
#include "Common/pbrCore.slang"

[shader("vertex")]
VertexOutput vertexMain(VertexInput input)
{
    return pbrTransformVertex(input, float3(0.0, 0.0, 0.0));
}

[shader("fragment")]
float4 fragmentMain(FragmentInput input) : SV_Target
{
    PbrSurface surface = resolvePbrSurfaceUnmasked(input);
    return shadePbrCoreMasked(input, surface.N, surface.baseColor, surface.metallic, surface.roughness,
        surface.occlusion, surface.emissive, materialCovers(surface.baseColor.a));
}
