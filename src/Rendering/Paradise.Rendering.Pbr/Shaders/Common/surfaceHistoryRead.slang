// How temporal antialiasing and the temporal upscaler read the surface history (Surface/surfaceHistory.slang), in the programs that
// run where a frame has one. Included after their bindings surfaceHistory, previousSurfaceHistory and motionTexture.
#ifndef PARADISE_SURFACE_HISTORY_READ_SLANG
#define PARADISE_SURFACE_HISTORY_READ_SLANG

/// Whether the surface at a pixel says where its history is, and not only how far to trust it.
bool historyPlaced(int2 pixel)
{
    return surfaceHistory.Load(int3(pixel, 0)).z > 0.0;
}

/// The motion texture, or what the surface says in its place.
float4 historyMotion(int2 pixel)
{
    float4 history = surfaceHistory.Load(int3(pixel, 0));
    return history.z > 0.0 ? float4(history.xyz, 1.0) : motionTexture.Load(int3(pixel, 0));
}

/// Blended surfaces over each other add up.
float historyReactivity(int2 pixel)
{
    return saturate(surfaceHistory.Load(int3(pixel, 0)).w);
}

/// How much of the history at a pixel of the previous frame was of a surface that said the same, and the most reactive that it was there. Where a pane, a card of smoke or a
/// lamp has come or gone the reactivity has changed, and what was gathered holds its color. A surface that says where its
/// history is had none where there was no such surface: beyond the edge a pattern comes in from.
float2 historyShare(int2 pixel, int2 previousPixel, int2 last)
{
    float4 now = surfaceHistory.Load(int3(pixel, 0));
    float low = 1.0, high = 0.0;
    bool followed = false;
    for (int i = 0; i < 9; i++)
    {
        float4 before = previousSurfaceHistory.Load(int3(clamp(previousPixel + int2(i % 3, i / 3) - 1, int2(0), last), 0));
        low = min(low, saturate(before.w));
        high = max(high, saturate(before.w));
        followed = followed || before.z > 0.0;
    }
    if (now.z > 0.0 && !followed) return float2(0.0, high);
    return float2(1.0 - smoothstep(0.05, 0.25, max(saturate(now.w) - high, low - saturate(now.w))), high);
}

#endif // PARADISE_SURFACE_HISTORY_READ_SLANG
