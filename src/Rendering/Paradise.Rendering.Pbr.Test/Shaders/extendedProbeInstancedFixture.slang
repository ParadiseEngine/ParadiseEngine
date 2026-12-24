// pbrInstancedExtended.slang with its shading replaced by extendedProbe, as extendedProbeFixture.slang.
#define PARADISE_PBR_EXTENDED_MATERIAL
#include "Include/extendedProbe.slang"
#define shadePbr extendedProbeColor
#define shadePbrUnmasked extendedProbeColor
#define shadePbrFeatured extendedProbeColor
#define shadePbrUnmaskedFeatured extendedProbeColor
#include "pbrInstanced.slang"
