// A surface shader that changes nothing: every pass it generates must draw what the stock material
// draws, byte for byte (SurfaceShaderTests).
#include "Common/surfaceShader.slang"

void surface(SurfaceInput input, inout PbrSurface s)
{
}
