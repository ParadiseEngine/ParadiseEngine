// A surface whose vertex hook moves it along its own X by one unit a second, with the texture that is on it.
#include "Common/surfaceShader.slang"

void surface(SurfaceInput input, inout PbrSurface s)
{
}

void displace(inout SurfaceVertex v)
{
    v.position.x += v.time;
}
