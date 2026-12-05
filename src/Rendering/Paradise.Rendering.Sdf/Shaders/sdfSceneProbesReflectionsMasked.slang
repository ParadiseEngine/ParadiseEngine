// sdfSceneProbesReflections.slang for the frames the shadow mask pass ran in (SdfShadowMaskFeature): the eye ray's
// surface reads its shadows and occlusion from the half-resolution mask where the mask has them.
// A program of its own, so that a frame without the mask runs sdfSceneProbesReflections as it always did.
#define SDF_PROBES 1
#define SDF_REFLECTIONS 1
#define SDF_SHADOW_MASK 1
#include "Common/sdfSceneMain.slang"
