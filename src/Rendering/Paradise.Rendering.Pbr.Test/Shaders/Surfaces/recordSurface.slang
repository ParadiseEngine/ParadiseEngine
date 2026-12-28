// A surface that reads its material through the accessors of shader API 5 (Common/material.slang), a field and a
// texture, so that it compiles to read a bind group and to read a record: the project marks it Bindless="true", and
// its materials draw the same image both ways (MaterialRecordTests).
#include "Common/surfaceShader.slang"

void surface(SurfaceInput input, inout PbrSurface s)
{
    float3 stamp = materialTexture(emissiveTexture).Sample(baseColorSampler, input.texcoord * 2.0).rgb;
    s.emissive += materialUniforms().procColorA.rgb * 0.5 + stamp * 0.25;
}
