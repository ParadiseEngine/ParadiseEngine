// depthProbeFixture.slang — visualizes the capture's ALPHA channel (the opaque scene depth the
// blit packs for depth-aware refraction) as grayscale, so a readback can assert that geometry
// pixels carry a nearer depth than background pixels.
#include "Common/pbrCore.slang"

[[vk::binding(7, 2)]]
Texture2D<float4> sceneColorTexture;

[shader("vertex")]
VertexOutput vertexMain(VertexInput input)
{
    return pbrTransformVertex(input, float3(0.0, 0.0, 0.0));
}

[shader("fragment")]
float4 fragmentMain(FragmentInput input) : SV_Target
{
    float2 screenUv = input.position.xy / material.procColorA.xy;
    // Filtered sampling is fine for THIS flat-region probe, but real consumers must read the
    // packed depth via textureLoad — bilinear across a depth edge interpolates a depth that
    // belongs to no surface (see SceneColorCaptureFeature.View).
    float capturedDepth = sceneColorTexture.SampleLevel(baseColorSampler, screenUv, 0.0).a;
    // Reversed-Z device depth is small away from the near plane (~0.04 for a mid-distance cube)
    // and an 8-bit tonemapped readback flattens it — amplify: geometry (depth > 0) reads WHITE,
    // the cleared background (depth == 0) reads BLACK.
    float nearFactor = saturate(capturedDepth * 40.0);
    return float4(nearFactor, nearFactor, nearFactor, 1.0);
}
