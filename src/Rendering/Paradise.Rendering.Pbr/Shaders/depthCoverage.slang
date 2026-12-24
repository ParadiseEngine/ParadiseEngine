// The depth + normal prepass and the shadow casters of a stock material that is cut out where its features put its
// textures (triplanar mapping, parallax): a surface shader's depth program for a surface that changes nothing, testing
// the base color's alpha where the shading pass reads it.
#define PARADISE_PBR_COVERAGE_MATERIAL
#include "Common/surfaceShader.slang"

void surface(SurfaceInput input, inout PbrSurface s)
{
}

#define SURFACE_OPACITY(input) materialCoverageAlpha(materialSampling(input))
#include "Surface/surfaceDepth.slang"
