// reloadFixture.slang — the program ShaderReloadTests.cs edits while it draws. The tests copy it,
// change ReloadTint (or break the file, or change its layout) and let shader hot reload
// (Paradise.Rendering.ShaderReload) compile the copy with this project's shader manifest.
#include "Common/pbrCore.slang"

static const float3 ReloadTint = float3(0.0, 0.0, 0.0);

[shader("vertex")]
VertexOutput vertexMain(VertexInput input)
{
    return pbrTransformVertex(input, float3(0.0, 0.0, 0.0));
}

[shader("fragment")]
float4 fragmentMain(FragmentInput input) : SV_Target
{
    PbrSurface surface = resolvePbrSurface(input);
    surface.emissive += ReloadTint;
    return shadeSurface(input, surface);
}
