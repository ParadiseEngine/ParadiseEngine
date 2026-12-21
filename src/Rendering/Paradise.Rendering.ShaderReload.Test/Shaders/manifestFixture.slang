// manifestFixture.slang — compiled by this project's build through an include directory, as a
// game's shader is, so the run-time compile is checked against the build with -I arguments too.
#include "Common/pbrCore.slang"

[shader("vertex")]
VertexOutput vertexMain(VertexInput input)
{
    return pbrTransformVertex(input, float3(0.0, 0.0, 0.0));
}

[shader("fragment")]
float4 fragmentMain(FragmentInput input) : SV_Target
{
    PbrSurface surface = resolvePbrSurface(input);
    return shadeSurface(input, surface);
}
