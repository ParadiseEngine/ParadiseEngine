// The surface history (Surface/surfaceHistory.slang) of the stock material, and of whole programs, whose vertices are the stock ones.
#include "Common/surfaceShader.slang"

void surface(SurfaceInput input, inout PbrSurface s)
{
}

#define SURFACE_HISTORY_OPACITY(input) materialCoverageAlpha(input.texcoord)
#include "Surface/surfaceMotion.slang"
