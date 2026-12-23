// A surface opted out of its generated parameters (MaterialParameters="false" in the project): its
// binding of its own is a uint texture, which the generator would refuse, so a material binds it
// through extraEntries, as before #570.
#include "Common/surfaceShader.slang"

[[vk::binding(7, 2)]]
Texture2D<uint4> cellTexture;

void surface(SurfaceInput input, inout PbrSurface s)
{
    uint4 cell = cellTexture.Load(int3(int2(input.texcoord * 4.0), 0));
    s.emissive += float3(cell.rgb) / 255.0;
}
