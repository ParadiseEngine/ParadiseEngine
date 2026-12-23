// A surface shader that reads the extended material where its program has one, and says so with blue where it draws
// through the base program.
#include "Common/surfaceShader.slang"
#ifdef PARADISE_PBR_EXTENDED_MATERIAL
#include "../Include/extendedProbe.slang"
#endif

void surface(SurfaceInput input, inout PbrSurface s)
{
    s.baseColor = float4(0.0, 0.0, 0.0, 1.0);
#ifdef PARADISE_PBR_EXTENDED_MATERIAL
    s.emissive = extendedProbe(input);
#else
    s.emissive = float3(0.0, 0.0, 1.0);
#endif
}
