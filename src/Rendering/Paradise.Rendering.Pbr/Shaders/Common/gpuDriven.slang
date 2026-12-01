// Records of the GPU-driven instance path, mirrored by GpuScene's structs in C#.
#ifndef PARADISE_PBR_GPU_DRIVEN_SLANG
#define PARADISE_PBR_GPU_DRIVEN_SLANG

static const uint GpuInstanceLive = 1;
static const uint GpuInstanceMirrored = 2;

// One persistent slot per instance, uploaded only when it changes.
struct GpuInstance
{
    uint mesh;
    uint flags;
    uint levels;     // the camera's level of detail in the low 16 bits, the shadow casters' in the high 16
    uint firstFrame; // the frame the slot was filled, which has no motion history yet
};

// DrawUniforms as the instance store holds it: the GPU writes mvp, the CPU the rest.
struct GpuInstanceDraw
{
    float4x4 mvp;
    float4x4 model;
    float4x4 normalMatrix;
    float4 highlight;
};

struct GpuMesh
{
    uint firstLevel;
    uint levelCount;
    uint padding0;
    uint padding1;
    float4 boundsMin;
    float4 boundsMax;
};

// A level's groups, listed once for unmirrored instances and once for mirrored ones.
struct GpuLevel
{
    uint firstGroup;
    uint mirroredFirstGroup;
    uint groupCount;
    float screenSize;
};

// One primitive in one winding, drawn with one indexed-indirect call per view.
struct GpuGroup
{
    uint indexCount;
    uint firstIndex;
    int baseVertex;
    uint visibleOffset;
};

#endif // PARADISE_PBR_GPU_DRIVEN_SLANG
