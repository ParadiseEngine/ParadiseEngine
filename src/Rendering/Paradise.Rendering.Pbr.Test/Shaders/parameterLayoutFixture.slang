// parameterLayoutFixture.slang: every field type a generated parameters type mirrors, in two blocks, so
// MaterialParametersGeneratorTests can check ParameterLayoutFixtureParameters byte for byte against the compiler's
// reflection. Never drawn.
#include "Common/pbrCore.slang"
#include "Common/materialParameters.slang"

struct Ripple
{
    float2 direction;
    float amplitude;
    bool active;
};

struct LayoutMaterial
{
    float scale;
    int mode;
    uint flags;
    bool enabled;
    float2 offset;
    float3 tint;
    float4 color;
    float4x4 frame;
    Ripple ripple;
    float4 palette[3];
    float weights[2];
    float3 axes[2];
    bool switches[2];
    Ripple ripples[2];
    [Range(-2, 5)] [Default(3)] int steps;
    [Range(0, 10)] uint count;
};

struct LayoutExtra
{
    [Default4(0.25, 0.5, 0.75, 1.0)] float4 fade;
};

[[vk::binding(7, 2)]] ConstantBuffer<LayoutMaterial> fixture;
[[vk::binding(8, 2)]] ConstantBuffer<LayoutExtra> extra;
[[vk::binding(9, 2)]] Texture2DArray layers;
[[vk::binding(10, 2)]] Texture3D volume;
[[vk::binding(11, 2)]] SamplerState volumeSampler;

[shader("vertex")]
VertexOutput vertexMain(VertexInput input)
{
    return pbrTransformVertex(input, float3(0.0, 0.0, 0.0));
}

[shader("fragment")]
float4 fragmentMain(FragmentInput input) : SV_Target
{
    PbrSurface surface = resolvePbrSurface(input);
    float3 sum = fixture.tint * fixture.scale + float3(float(fixture.mode), float(fixture.flags), fixture.enabled ? 1.0 : 0.0)
        + float3(fixture.offset, 0.0) + fixture.color.rgb + mul(fixture.frame, float4(1.0, 1.0, 1.0, 1.0)).xyz
        + float3(fixture.ripple.direction, fixture.ripple.amplitude) * (fixture.ripple.active ? 1.0 : 0.0)
        + fixture.palette[2].rgb + fixture.weights[1] + fixture.axes[1] + (fixture.switches[1] ? 1.0 : 0.0)
        + fixture.ripples[1].amplitude + float(fixture.steps + int(fixture.count)) + extra.fade.rgb
        + layers.Sample(volumeSampler, float3(input.texcoord, 1.0)).rgb
        + volume.Sample(volumeSampler, float3(input.texcoord, 0.5)).rgb;
    surface.emissive += sum * 0.0;
    return shadeSurface(input, surface);
}
