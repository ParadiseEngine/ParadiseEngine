// scrollSurface.slang, which also says where its texture was.
#include "Common/surfaceShader.slang"

void surface(SurfaceInput input, inout PbrSurface s)
{
    s.baseColor.rgb = baseColorTexture.Sample(baseColorSampler, input.texcoord * float2(2.0, 8.0 / 7.0) + float2(frame.time.x, 0.0)).rgb;
}

void reproject(SurfaceInput input, inout SurfaceHistory history)
{
    history.previousTexcoord.x += (frame.time.x - history.previousTime) / 2.0;
}
