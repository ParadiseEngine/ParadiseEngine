// A surface shader that names a field of the glTF material extensions and changes nothing: the build
// compiles it with the extensions' shading, so it draws a material's own factors in every pass and
// path, and what the stock material draws where the material uses no extension (LayeredMaterialTests).
#include "Common/surfaceShader.slang"

void surface(SurfaceInput input, inout PbrSurface s)
{
    s.clearcoat = saturate(s.clearcoat);
}
