// pbrExtended.slang with its shading replaced by extendedProbe: the same interface, for PbrRenderer.ReloadEngineProgram.
#define PARADISE_PBR_EXTENDED_MATERIAL
#include "Include/extendedProbe.slang"
#define shadePbr extendedProbeColor
#define shadePbrUnmasked extendedProbeColor
#define shadePbrFeatured extendedProbeColor
#define shadePbrUnmaskedFeatured extendedProbeColor
#include "pbr.slang"
