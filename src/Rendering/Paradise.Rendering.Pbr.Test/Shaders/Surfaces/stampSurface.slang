// A surface that reads a texture of its own, and the stock normal map again, where the stock surface read the
// material's (MaterialFeatureTests): with the material's emissive texture for its stamp it draws the stock image.
#include "Common/surfaceShader.slang"

[[vk::binding(7, 2)]]
Texture2D<float4> stamp;

void surface(SurfaceInput input, inout PbrSurface s)
{
    MaterialSampling at = surfaceSampling(input);
    s.emissive = sampleMaterialColor(stamp, baseColorSampler, identityUv(), at).rgb;
    s.N = sampleMaterialNormal(normalTexture, baseColorSampler, material.normalUv, material.normalScale, at);
}
