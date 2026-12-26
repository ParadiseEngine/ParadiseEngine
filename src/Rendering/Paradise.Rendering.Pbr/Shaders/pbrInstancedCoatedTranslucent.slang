// pbrInstanced.slang for a thin surface that lets diffuse light through, a leaf or a sheet of paper, and uses no more of the
// other extensions than pbrInstancedCoated.slang shades: that program with KHR_materials_diffuse_transmission's term
// (Common/shading.slang, #605).
#define PARADISE_PBR_LAYERED_MATERIAL
#define PARADISE_PBR_COATED_MATERIAL
#define PARADISE_PBR_DIFFUSE_TRANSMISSION
#include "pbrInstanced.slang"
