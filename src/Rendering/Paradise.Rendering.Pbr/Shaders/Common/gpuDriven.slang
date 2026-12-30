// Records of the GPU-driven instance path. The tables (GpuMesh, GpuLevel, GpuGroup) travel packed in one
// buffer, so GpuScene.cs mirrors them by hand; gpuTables.slang decodes them.
#ifndef PARADISE_PBR_GPU_DRIVEN_SLANG
#define PARADISE_PBR_GPU_DRIVEN_SLANG

static const uint GpuInstanceLive = 1;
static const uint GpuInstanceMirrored = 2;
static const uint GpuInstanceAnySize = 4; // PbrInstance.CullWhenSmall is false

// One persistent slot per instance, uploaded only when it changes.
struct GpuInstance
{
    uint mesh;
    uint flags;
    float lodBias;   // PbrInstance.LodBias, finite and non-negative
    uint firstFrame; // the frame the slot was filled, which has no motion history yet
};

// The levels of detail a slot drew last frame, which hysteresis starts from, as LodSelection
// remembers them per instance: the camera's in bits 0-7, the shadow casters' in bits 8-15. Bit 16
// records whether occlusion found the slot visible, which decides the first phase it draws in, and bit 17
// whether the camera left the slot out for its size.
static const uint GpuLodUnset = 0xFFFFFFFF;
static const uint GpuLodVisible = 1u << 16;
static const uint GpuLodSmall = 1u << 17;
uint gpuLodCamera(uint state) { return state & 0xFF; }
uint gpuLodShadow(uint state) { return (state >> 8) & 0xFF; }
uint gpuLodState(uint camera, uint shadow) { return camera | (shadow << 8); }

// DrawUniforms as the instance store holds it: the GPU writes mvp, the CPU the rest.
struct GpuInstanceDraw
{
    float4x4 mvp;
    float4x4 model;
    float4x4 normalMatrix;
    float4 highlight;
};

// Where gpuTables.slang finds each table in the packed buffer, in uint4s.
struct GpuTableOffsets
{
    uint meshes;
    uint levels;
    uint levelGroups;
    uint groups;
};

// GpuMesh.flags: the levels are chosen by their geometric errors, not by screen sizes.
static const uint GpuMeshLevelsByError = 1;

// boundsMin and boundsMax enclose every level, so one test culls whichever level is drawn.
struct GpuMesh
{
    uint firstLevel;
    uint levelCount;
    uint flags;
    uint padding0;
    float4 boundsMin;
    float4 boundsMax;
    float4 lodSphere; // level 0's bounds as center and half diagonal: what every level's projected size is measured by
};

// A level's groups, listed once for unmirrored instances and once for mirrored ones.
struct GpuLevel
{
    uint firstGroup;
    uint mirroredFirstGroup;
    uint groupCount;
    float threshold; // PbrMeshLod.ScreenSize, or its GeometricError with GpuMeshLevelsByError; never read for level 0
};

// One primitive in one winding, drawn with one indexed-indirect call per view.
struct GpuGroup
{
    uint indexCount;
    uint firstIndex;
    int baseVertex;
    uint visibleOffset;
};

// GpuScene's largest axis scale of a model, which a mesh's sphere grows by.
float gpuLargestScale(float4x4 model)
{
    float3 x = float3(model[0][0], model[1][0], model[2][0]);
    float3 y = float3(model[0][1], model[1][1], model[2][1]);
    float3 z = float3(model[0][2], model[1][2], model[2][2]);
    return sqrt(max(dot(x, x), max(dot(y, y), dot(z, z))));
}

// SizeCulling.Culls of SizeSphere.Diameter: whether level 0's sphere covers fewer than minimum pixels across.
// remembered says whether wasSmall holds the last decision, which the diameter must pass by the hysteresis.
bool gpuTooSmall(GpuMesh mesh, float4x4 model, float4x4 viewProj, float pixelScale, float minimum, float hysteresis,
    bool remembered, bool wasSmall)
{
    float w = mul(viewProj, float4(mul(model, float4(mesh.lodSphere.xyz, 1.0)).xyz, 1.0)).w;
    if (!(w > 1e-6)) return false;
    float diameter = 2.0 * mesh.lodSphere.w * gpuLargestScale(model) * pixelScale / w;
    return diameter < minimum * (!remembered ? 1.0 : wasSmall ? 1.0 + hysteresis : 1.0 - hysteresis);
}

// Visibility.IntersectsFrustum: rejects only when all eight corners lie outside the same WebGPU clip
// plane, and keeps a box whose corners do not transform to finite points.
bool gpuIntersectsFrustum(float3 boundsMin, float3 boundsMax, float4x4 transform)
{
    uint outside = 63;
    for (uint i = 0; i < 8; i++)
    {
        float3 corner = float3((i & 1) != 0 ? boundsMax.x : boundsMin.x,
            (i & 2) != 0 ? boundsMax.y : boundsMin.y, (i & 4) != 0 ? boundsMax.z : boundsMin.z);
        float4 p = mul(transform, float4(corner, 1.0));
        float epsilon = max(1.0, abs(p.w)) * 1e-5;
        uint mask = (p.x < -p.w - epsilon ? 1u : 0u) | (p.x > p.w + epsilon ? 2u : 0u)
            | (p.y < -p.w - epsilon ? 4u : 0u) | (p.y > p.w + epsilon ? 8u : 0u)
            | (p.z < -epsilon ? 16u : 0u) | (p.z > p.w + epsilon ? 32u : 0u);
        outside &= mask;
    }
    return outside == 0;
}

#endif // PARADISE_PBR_GPU_DRIVEN_SLANG
