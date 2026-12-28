// A surface whose block holds an array, which a constant buffer lays out with other strides than a record does: the
// project marks it Bindless="true", its record programs compile, and registration leaves them out, so that its materials
// keep their bind groups and the path report says OwnBindings (MaterialRecordTests).
#include "Common/surfaceShader.slang"

struct Gains
{
    float gains[3];
    float3 tint;
};
materialParameterBlock(7, Gains, gainsBlock);

void surface(SurfaceInput input, inout PbrSurface s)
{
    s.emissive += materialParameters(gainsBlock).tint
        * (materialParameters(gainsBlock).gains[0] + materialParameters(gainsBlock).gains[1] + materialParameters(gainsBlock).gains[2]);
}
