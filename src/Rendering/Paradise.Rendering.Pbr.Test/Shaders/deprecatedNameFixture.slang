// deprecatedNameFixture.slang: a game shader written against shader API 2, which still reads the
// base-color transform and the alpha cutoff from the material lanes API 3 named. API 3 keeps them as
// deprecated shims (SHADER_API.md), so it compiles with a warning naming each replacement;
// fragmentReplacement reads the same values through the replacements. ShaderApiTests.cs checks that
// the two draw the same image, and tools/slang/test_shader_diagnostics.py that the build warns at each
// old name.
#include "Common/pbrCore.slang"

// The base-color transform and the alpha values made visible in the emissive. Each counts only by a
// threshold, so that the shim's arithmetic and the replacement's cannot round a texel apart.
float3 materialTint(float2 offset, float2 scale, float rotation, float cutoff, float masked)
{
    float3 transform = float3(offset.x > 0.2 ? 1.0 : 0.0, scale.y > 2.5 ? 1.0 : 0.0, abs(rotation) < 0.01 ? 1.0 : 0.0);
    return transform * 0.1 + float3(cutoff > 0.3 ? 1.0 : 0.0, masked > 0.5 ? 1.0 : 0.0, 0.0) * 0.05;
}

[shader("vertex")]
VertexOutput vertexMain(VertexInput input)
{
    return pbrTransformVertex(input, float3(0.0, 0.0, 0.0));
}

[shader("fragment")]
float4 fragmentMain(FragmentInput input) : SV_Target
{
    float4 offsetScale = material.uvOffsetScale;
    float4 rotation = material.uvRotation;
    PbrSurface surface = resolvePbrSurface(input);
    surface.emissive += materialTint(offsetScale.xy, offsetScale.zw, rotation.x, rotation.y, rotation.z);
    return shadeSurface(input, surface);
}

[shader("fragment")]
float4 fragmentReplacement(FragmentInput input) : SV_Target
{
    float2 offset = transformBaseColorUv(float2(0.0, 0.0));
    float2 v = transformBaseColorUv(float2(0.0, 1.0)) - offset;
    PbrSurface surface = resolvePbrSurface(input);
    surface.emissive += materialTint(offset, float2(1.0, length(v)), atan2(v.x, v.y), material.alphaCutoff,
        material.alphaMasked != 0u ? 1.0 : 0.0);
    return shadeSurface(input, surface);
}
