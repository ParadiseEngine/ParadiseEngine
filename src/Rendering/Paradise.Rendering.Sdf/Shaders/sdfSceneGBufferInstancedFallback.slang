// The fallback pass after sdfSceneGBufferInstancedMasked.slang (SdfSceneFeature): the pixels it listed, whose surface
// needed a term the mask does not give, shaded again with that term marched.
#define SDF_GRID 1
#define SDF_INSTANCES 1
#define SDF_GBUFFER 1
#define SDF_SHADOW_MASK 1
#define SDF_FALLBACK_PASS 1
#include "Common/sdfSceneMain.slang"
