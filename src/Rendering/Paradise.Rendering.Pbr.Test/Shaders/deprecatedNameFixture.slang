// deprecatedNameFixture.slang: a game shader written against shader API 4, which still bounds a
// frame's shadow views by the constant limit #583 replaced with the host's budget. API 5 keeps the
// constant as a deprecated shim (SHADER_API.md), so it compiles with a warning naming the
// replacement; fragmentReplacement asks the frame for its count instead. ShaderApiTests.cs checks
// that the two draw the same image, and tools/slang/test_shader_diagnostics.py that the build warns
// at the old name.
#include "Common/pbrCore.slang"

// The frame's shadow view count made visible in the emissive.
float3 viewCountTint(int views)
{
    float count = float(views);
    return float3(frac(count * 0.37), frac(count * 0.11), frac(count * 0.23)) * 0.2;
}

[shader("vertex")]
VertexOutput vertexMain(VertexInput input)
{
    return pbrTransformVertex(input, float3(0.0, 0.0, 0.0));
}

[shader("fragment")]
float4 fragmentMain(FragmentInput input) : SV_Target
{
    // What an API 4 shader knew of the frame's views: those of each light that has any, and never
    // more than the limit.
    int planned = 0;
    for (int i = 0; i < sceneLightCount(); i++)
    {
        SceneLight light = sceneLight(i);
        if (light.spotAngles.w > 0.0 && light.spotAngles.z >= 0.0) planned += (int)light.shadowAtlas.y;
    }
    PbrSurface surface = resolvePbrSurface(input);
    surface.emissive += viewCountTint(min(planned, MaxShadowViews));
    return shadeSurface(input, surface);
}

[shader("fragment")]
float4 fragmentReplacement(FragmentInput input) : SV_Target
{
    PbrSurface surface = resolvePbrSurface(input);
    surface.emissive += viewCountTint(shadowViewCount());
    return shadeSurface(input, surface);
}
