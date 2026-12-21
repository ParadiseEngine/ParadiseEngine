// A surface that cuts its material out by a rule of its own, not the stock alpha test: everything below
// material.procColorB.y along the object's x axis is gone. On an alpha-masked material the prepass and
// the shadow casters must cut it out there too (SurfaceShaderTests).
#include "Common/surfaceShader.slang"

void surface(SurfaceInput input, inout PbrSurface s)
{
    s.baseColor.a *= input.objectPos.x < material.procColorB.y ? 0.0 : 1.0;
}
