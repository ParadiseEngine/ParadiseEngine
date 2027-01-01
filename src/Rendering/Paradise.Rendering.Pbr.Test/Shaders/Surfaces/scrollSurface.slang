// A sign: its texture moves along U by one texture a second of frame time while its geometry stays, which no motion vector tells.
#include "Common/surfaceShader.slang"

void surface(SurfaceInput input, inout PbrSurface s)
{
    s.baseColor.rgb = baseColorTexture.Sample(baseColorSampler, input.texcoord * float2(2.0, 8.0 / 7.0) + float2(frame.time.x, 0.0)).rgb;
}
