// surfaceFixture.slang written as a surface shader: the same change to the stock surface, with no
// entry point of its own. It must draw what that whole program draws (SurfaceShaderTests).
// material.procColorA carries the injected emissive, as there.
#include "Common/surfaceShader.slang"

void surface(SurfaceInput input, inout PbrSurface s)
{
    s.emissive += material.procColorA.rgb;
}
