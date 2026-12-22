// A displacing surface shader: waterFixture.slang's heightfield lift as a vertex hook, with bindings
// of its own in group 2 from 7, which every pass that places its vertices binds, and which tests set
// through the generated WaveSurfaceParameters. Each vertex rises by the heightfield's red channel plus
// wave.rise metres a second of frame time.
#include "Common/surfaceShader.slang"
#include "Common/materialParameters.slang"

[[vk::binding(7, 2)]]
Texture2D<float4> heightfieldTexture;

struct Wave
{
    [Range(-10.0, 10.0)] float rise;
};
[[vk::binding(8, 2)]] ConstantBuffer<Wave> wave;

void surface(SurfaceInput input, inout PbrSurface s)
{
}

void displace(inout SurfaceVertex v)
{
    float2 uv = v.position.xz + 0.5;
    v.position.y += heightfieldTexture.SampleLevel(baseColorSampler, uv, 0.0).r + wave.rise * v.time;
}
