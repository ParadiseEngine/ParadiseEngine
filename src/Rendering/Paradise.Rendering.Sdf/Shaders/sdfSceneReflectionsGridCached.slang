// sdfSceneReflectionsGrid.slang for the frames the field cache runs in (SdfFieldCacheFeature): reflection rays,
// and the shadows that light what they reach, read the cache away from surfaces; the eye ray, its
// shadows and its occlusion fold the field as sdfSceneReflectionsGrid does. A program of its own, so that a
// frame without the cache runs sdfSceneReflectionsGrid as it always did.
#define SDF_GRID 1
#define SDF_REFLECTIONS 1
#define SDF_FIELD_CACHE 1
#include "Common/sdfSceneMain.slang"
