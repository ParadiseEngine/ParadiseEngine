// sdfProbeTraceGrid.slang for the frames the field cache runs in (SdfFieldCacheFeature): the probe
// rays, and the shadows that light what they reach, read the cache away from surfaces. A program
// of its own, so that a frame without the cache runs sdfProbeTraceGrid as it always did.
#define SDF_GRID 1
#define SDF_FIELD_CACHE 1
#include "sdfProbeTrace.slang"
