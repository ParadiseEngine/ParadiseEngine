// The scene pass with probes and traced reflections, for scenes of more than SdfGrid.MinShapes shapes: every sample folds the list of its
// cell in the scene's grid (sdfGrid) instead of its ray's selection. A program of its own because
// the grid's code, merely present, slowed the small scenes' programs by a quarter.
#define SDF_GRID 1
#define SDF_PROBES 1
#define SDF_REFLECTIONS 1
#include "Common/sdfSceneMain.slang"
