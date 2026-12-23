// Decodes GpuScene's group tables, packed into one buffer of uint4 so a cull pass stays within
// WebGPU's default of eight storage buffers per stage. The including file declares
// StructuredBuffer<uint4> tables and a uniform cull whose GpuTableOffsets tables says where each
// table starts: meshes (four uint4s each), levels, level groups (four to a uint4) and groups.
#ifndef PARADISE_PBR_GPU_TABLES_SLANG
#define PARADISE_PBR_GPU_TABLES_SLANG

GpuMesh gpuMesh(uint index)
{
    uint at = cull.tables.meshes + index * 4;
    uint4 head = tables[at];
    GpuMesh mesh;
    mesh.firstLevel = head.x;
    mesh.levelCount = head.y;
    mesh.padding0 = head.z;
    mesh.padding1 = head.w;
    mesh.boundsMin = asfloat(tables[at + 1]);
    mesh.boundsMax = asfloat(tables[at + 2]);
    mesh.lodSphere = asfloat(tables[at + 3]);
    return mesh;
}

GpuLevel gpuLevel(uint index)
{
    uint4 words = tables[cull.tables.levels + index];
    GpuLevel level;
    level.firstGroup = words.x;
    level.mirroredFirstGroup = words.y;
    level.groupCount = words.z;
    level.screenSize = asfloat(words.w);
    return level;
}

uint gpuLevelGroup(uint index)
{
    return tables[cull.tables.levelGroups + index / 4][index % 4];
}

GpuGroup gpuGroup(uint index)
{
    uint4 words = tables[cull.tables.groups + index];
    GpuGroup group;
    group.indexCount = words.x;
    group.firstIndex = words.y;
    group.baseVertex = asint(words.z);
    group.visibleOffset = words.w;
    return group;
}

#endif // PARADISE_PBR_GPU_TABLES_SLANG
