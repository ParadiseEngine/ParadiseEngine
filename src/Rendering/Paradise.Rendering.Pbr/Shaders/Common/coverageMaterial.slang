// What decides where an extended material covers, for the engine's own depth program of it (depthCoverage.slang): the
// extended block and the height map alone, after the standard entries. With the reserved bindings the program would
// carry ten textures of which it reads one. MaterialResourceCache.CoverageGroup binds it.
#ifndef PARADISE_PBR_COVERAGE_MATERIAL_SLANG
#define PARADISE_PBR_COVERAGE_MATERIAL_SLANG

[[vk::binding(7, 2)]]
ConstantBuffer<ExtendedMaterialUniforms> materialExtended;

[[vk::binding(8, 2)]]
Texture2D<float4> materialHeightTexture;

#endif // PARADISE_PBR_COVERAGE_MATERIAL_SLANG
