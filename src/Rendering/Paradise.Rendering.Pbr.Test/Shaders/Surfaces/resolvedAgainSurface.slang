// A surface that resolves the stock surface again, at a coordinate a repeat away: a material's textures repeat, so it draws the
// stock image, its features included (MaterialFeatureTests).
#include "Common/surfaceShader.slang"

void surface(SurfaceInput input, inout PbrSurface s)
{
    SurfaceInput again = input;
    again.texcoord += float2(1.0, 0.0);
    s = resolvePbrSurfaceUnmasked(again);
}
