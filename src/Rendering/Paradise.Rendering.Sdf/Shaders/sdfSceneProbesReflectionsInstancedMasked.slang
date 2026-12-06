// sdfSceneProbesReflectionsInstanced.slang for the frames the shadow mask pass ran in (SdfShadowMaskFeature): it shades where
// the eye-depth pass hit, and the eye ray's surface reads its shadows and occlusion from the mask
// where the mask has them. A program of its own, so that a frame without the mask runs sdfSceneProbesReflectionsInstanced as
// it always did.
#define SDF_GRID 1
#define SDF_INSTANCES 1
#define SDF_PROBES 1
#define SDF_REFLECTIONS 1
#define SDF_SHADOW_MASK 1
#include "Common/sdfSceneMain.slang"
