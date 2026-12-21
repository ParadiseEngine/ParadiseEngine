// lavaFixture.slang: a custom program whose own parameters come from a generated type (MaterialParameters="true" in the
// test project), LavaFixtureParameters. MaterialParametersTests.cs sets them and reads the image back.
#include "Common/pbrCore.slang"
#include "Common/materialParameters.slang"

struct LavaMaterial
{
    [Default3(1.0, 0.3, 0.1)] float3 tint;
    [Range(0.0, 1.0)] [Default(0.5)] float flow;
    uint glow;
    float4 bands[2];
};

[[vk::binding(7, 2)]] ConstantBuffer<LavaMaterial> lava;
[[vk::binding(8, 2)]] Texture2D lavaNoise;
[[vk::binding(9, 2)]] SamplerState lavaSampler;

[shader("vertex")]
VertexOutput vertexMain(VertexInput input)
{
    return pbrTransformVertex(input, float3(0.0, 0.0, 0.0));
}

[shader("fragment")]
float4 fragmentMain(FragmentInput input) : SV_Target
{
    PbrSurface surface = resolvePbrSurface(input);
    float3 noise = lavaNoise.Sample(lavaSampler, input.texcoord).rgb;
    surface.emissive += lava.tint * lava.flow * noise * 4.0 + (lava.glow != 0u ? lava.bands[1].rgb : float3(0.0, 0.0, 0.0));
    return shadeSurface(input, surface);
}
