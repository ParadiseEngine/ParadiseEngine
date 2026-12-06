// MEASUREMENT (#493): the scene pass split into an eye-depth pass, the half-resolution mask and a pass that shades.
#define SDF_FROM_DEPTH 1
#define SDF_SHADOW_MASK 1
#define SDF_MASK_IDS 1
#include "Common/sdfSceneMain.slang"
