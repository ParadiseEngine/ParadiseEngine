// sdfSceneGBufferInstanced.slang for the frames the cone prepass ran in (SdfConeFeature): its eye rays
// start where their tile's beam came near a surface. A program of its own, so that a frame
// without the prepass runs sdfSceneGBufferInstanced as it always did.
#define SDF_GRID 1
#define SDF_INSTANCES 1
#define SDF_GBUFFER 1
#define SDF_CONE 1
#include "Common/sdfSceneMain.slang"
