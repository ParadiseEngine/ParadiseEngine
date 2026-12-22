// A surface shader without a vertex hook, generated and compiled at run time against the build (SlangSurfaceCompilerTests).
#include "Common/surfaceShader.slang"

void surface(SurfaceInput input, inout PbrSurface s)
{
    s.emissive += material.procColorA.rgb * 0.5;
}
