// A surface shader with a vertex hook, generated and compiled at run time against the build (SlangSurfaceCompilerTests).
#include "Common/surfaceShader.slang"

void surface(SurfaceInput input, inout PbrSurface s)
{
}

void displace(inout SurfaceVertex v)
{
    v.position += v.normal * material.procColorB.x;
}
