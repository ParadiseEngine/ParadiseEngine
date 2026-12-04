// sdfSceneProbesReflectionsGrid.slang for scenes that place instances (SdfScene.Instances): their shapes fold in
// runs, in each instance's space. A program of its own because the instance code, merely present,
// slowed the grid programs by 6-8%.
#define SDF_GRID 1
#define SDF_INSTANCES 1
#define SDF_PROBES 1
#define SDF_REFLECTIONS 1
#include "Common/sdfSceneMain.slang"
