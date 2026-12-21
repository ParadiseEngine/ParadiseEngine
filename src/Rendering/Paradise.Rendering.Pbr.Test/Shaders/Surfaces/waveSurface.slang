// A displacing surface shader: waterFixture.slang's heightfield lift as a vertex hook, with a binding
// of its own at group 2 binding 7, which every pass that places its vertices binds. Each vertex
// rises by the heightfield's red channel plus material.procColorB.x metres a second of frame time.
#include "Common/surfaceShader.slang"

[[vk::binding(7, 2)]]
Texture2D<float4> heightfieldTexture;

void surface(SurfaceInput input, inout PbrSurface s)
{
}

void displace(inout SurfaceVertex v)
{
    float2 uv = v.position.xz + 0.5;
    v.position.y += heightfieldTexture.SampleLevel(baseColorSampler, uv, 0.0).r + material.procColorB.x * v.time;
}
