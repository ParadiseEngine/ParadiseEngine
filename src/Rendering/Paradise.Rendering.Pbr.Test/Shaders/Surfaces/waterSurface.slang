// Water: a pattern laid out in the world that flows along X, with a fainter one across it that flows the other way, over what shows
// through. It follows the first, which is most of what is seen.
#include "Common/surfaceShader.slang"

static const float2 WaterFlow = float2(0.5, 0.12);

void surface(SurfaceInput input, inout PbrSurface s)
{
    float2 at = input.worldPos.xz;
    float3 waves = baseColorTexture.Sample(baseColorSampler, (at - WaterFlow * frame.time.x) * 0.35).rgb;
    float3 ripples = baseColorTexture.Sample(baseColorSampler, (at.yx + WaterFlow.yx * frame.time.x) * 0.21).rgb;
    s.baseColor = float4(lerp(float3(0.02, 0.12, 0.2), waves * 0.8 + ripples * 0.2, 0.7), 0.8);
}

void reproject(SurfaceInput input, inout SurfaceHistory history)
{
    history.previousWorldPos.xz -= WaterFlow * (frame.time.x - history.previousTime);
}
