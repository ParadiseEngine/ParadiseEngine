// A surface with parameters of its own, a block and a texture, declared and read through the accessors of shader API 6
// (Common/material.slang), so that it compiles to read a bind group and to read a record: the project marks it
// Bindless="true", and its materials draw the same image both ways through the generated GlowSurfaceParameters
// (MaterialRecordTests). The texture is at binding 9, the third of a record's slots for a program's own.
#include "Common/surfaceShader.slang"
#include "Common/materialParameters.slang"

struct Glow
{
    [Default3(1.0, 1.0, 1.0)] float3 tint;
    [Range(0.0, 4.0)] float gain;
    [Default2(1.0, 1.0)] float2 tiling;
    float4 rim;
};
materialParameterBlock(7, Glow, glow);
materialParameterTexture(9, glowMap);

void surface(SurfaceInput input, inout PbrSurface s)
{
    float3 map = materialTexture(glowMap).Sample(baseColorSampler, input.texcoord * materialParameters(glow).tiling).rgb;
    s.emissive += materialParameters(glow).tint * map * materialParameters(glow).gain
        + materialParameters(glow).rim.rgb * materialUniforms().procColorA.r;
}
