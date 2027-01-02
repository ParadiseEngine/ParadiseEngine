// A screen that shows another picture, a part of its texture turned and tinted, eight times a second of frame time. It says so in the
// frame that changes, and nothing in the others.
#include "Common/surfaceShader.slang"

float screenPicture(float time)
{
    return floor(time * 8.0 + 0.001);
}

void surface(SurfaceInput input, inout PbrSurface s)
{
    float picture = screenPicture(frame.time.x);
    float2 uv = input.texcoord * 0.6 + frac(float2(0.37, 0.61) * picture);
    if (fmod(picture, 2.0) > 0.5) uv = uv.yx;
    s.baseColor.rgb = float3(0.0);
    s.emissive = baseColorTexture.Sample(baseColorSampler, uv).rgb * (0.4 + 0.6 * frac(float3(0.0, 0.41, 0.73) + picture * 0.29));
}

void reproject(SurfaceInput input, inout SurfaceHistory history)
{
    history.reactivity = screenPicture(frame.time.x) != screenPicture(history.previousTime) ? 1.0 : 0.0;
}
