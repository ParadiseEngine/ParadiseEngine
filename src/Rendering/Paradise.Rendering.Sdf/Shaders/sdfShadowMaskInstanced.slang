// MEASUREMENT (#493): a grid scene's scene pass split into an eye-depth pass, the half-resolution mask and a pass that shades.
#define SDF_GRID 1
#define SDF_INSTANCES 1
#define SDF_MASK_FROM_DEPTH 1
#include "Common/sdfShadowMaskMain.slang"
