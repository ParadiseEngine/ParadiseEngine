// The scene pass lit by the sky, writing what the ambient pass needs to add the probes' light and
// the traced reflections. Common/sdfSceneMain.slang is the pass itself.
#define SDF_GBUFFER 1
#include "Common/sdfSceneMain.slang"
