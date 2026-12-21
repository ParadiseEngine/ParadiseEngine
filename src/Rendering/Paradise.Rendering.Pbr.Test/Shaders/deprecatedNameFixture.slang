// deprecatedNameFixture.slang: a game shader written against shader API 1, which still reads the
// frame arrays #547 replaced. API 2 keeps them as deprecated shims (SHADER_API.md), so it compiles
// with a warning naming each replacement; fragmentReplacement reads the same values through the
// replacements. ShaderApiTests.cs checks that the two draw the same image, and
// tools/slang/test_shader_diagnostics.py that the build warns at each old name.
#include "Common/pbrCore.slang"

// Lights and shadow-view values made visible in the emissive. The clip position counts only by
// its signs, so that a matrix product the two paths may round differently cannot change a texel.
float3 lightTint(SceneLight light, float4 clip, float4 rect, float4 data, float4 depth)
{
    float3 sides = float3(clip.x > 0.0 ? 1.0 : 0.0, clip.y > 0.0 ? 1.0 : 0.0, clip.w > 0.0 ? 1.0 : 0.0);
    return light.colorAndIntensity.rgb * 0.25 + sides * 0.05 + saturate(rect.xyz + data.xyz + depth.xyz) * 0.05;
}

[shader("vertex")]
VertexOutput vertexMain(VertexInput input)
{
    return pbrTransformVertex(input, float3(0.0, 0.0, 0.0));
}

[shader("fragment")]
float4 fragmentMain(FragmentInput input) : SV_Target
{
    SceneLight light = frame.sceneLights[0];
    int view = max(int(light.spotAngles.z), 0);
    float4 clip = mul(frame.sceneLightShadowMatrices[view], float4(input.worldPos, 1.0));
    PbrSurface surface = resolvePbrSurface(input);
    surface.emissive += lightTint(light, clip, frame.shadowViewRects[view], frame.shadowViewData[view], frame.shadowViewDepth[view]);
    return shadeSurface(input, surface);
}

[shader("fragment")]
float4 fragmentReplacement(FragmentInput input) : SV_Target
{
    SceneLight light = sceneLight(0);
    int view = max(int(light.spotAngles.z), 0);
    float4 clip = shadowViewClip(view, input.worldPos);
    PbrSurface surface = resolvePbrSurface(input);
    surface.emissive += lightTint(light, clip, shadowViewRect(view), shadowViewData(view), shadowViewDepth(view));
    return shadeSurface(input, surface);
}
