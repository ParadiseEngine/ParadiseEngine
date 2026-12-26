// A surface shader built to read records as well (the project marks it Bindless="true"), with a block and a texture of
// its own declared through the accessors: the run-time generation must write its record programs' sources and its
// options file as the build does (SlangSurfaceCompilerTests).
#include "Common/surfaceShader.slang"

struct Ember
{
    float3 tint;
    float gain;
};
materialParameterBlock(8, Ember, ember);
materialParameterTexture(7, emberMap);

void surface(SurfaceInput input, inout PbrSurface s)
{
    float3 map = materialTexture(emberMap).Sample(baseColorSampler, input.texcoord).rgb;
    s.emissive += materialParameters(ember).tint * materialParameters(ember).gain * map + materialUniforms().procColorA.rgb * 0.5;
}
