// sdfSceneGBufferInstanced.slang for the frames the shadow mask pass ran in (SdfShadowMaskFeature): it shades where
// the eye-depth pass hit, and the eye ray's surface reads its shadows and occlusion from the mask
// where the mask has them. A program of its own, so that a frame without the mask runs sdfSceneGBufferInstanced as
// it always did. A pixel whose surface needs a term the mask does not give is left to
// sdfSceneGBufferInstancedFallback.slang.
#define SDF_GRID 1
#define SDF_INSTANCES 1
#define SDF_GBUFFER 1
#define SDF_SHADOW_MASK 1
#define SDF_DEFER_FALLBACK 1
#include "Common/sdfSceneMain.slang"
