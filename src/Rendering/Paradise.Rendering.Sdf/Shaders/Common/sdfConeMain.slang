// The eye rays' cone prepass (SdfConeFeature): one thread for each 8x8 tile of the frame marches a
// beam that holds every eye ray of the tile, padded by a pixel, and writes how far along its ray
// each of them may start. Up to there the beam, and with it every ray of the tile, stays farther
// than a ray's hit threshold from every surface, so a ray that starts there hits what it would
// have hit from the eye.
//
// The beam: the tile's centre ray c(s) = o + d s and, for every eye ray q(s) = o' + d' s of the
// tile, |q(s) - c(s)| <= |o' - o| + s |d' - d| <= r0 + k s. Near-plane origins are affine in NDC, and
// the angle to d is largest at a corner, so the tile's four corner rays give r0 and k. A frame's
// jitter is in the view-projection both passes read, so the corners move with the pixels.
//
// A step from s by delta is safe when every beam point up to s + delta, which lies within
// delta + r(s + delta) of c(s), stays a hit threshold clear: of the listed shapes, by the
// field's 1-Lipschitz bound, L - delta - r(s + delta) >= thr(s + delta); of those the cell leaves
// out, by staying within the cell's clearance of the cell, max(0, delta - exit) + r(s + delta)
// + thr(s + delta) <= clear. Or, with no direction at all, min(L, clear) in place of both.
// Every step is safe, so the march may stop anywhere: it stops where the beam comes near a
// surface, or after SDF_CONE_STEPS samples, past which a tile's few far rays cost more than the
// starts save.
#define SDF_CONE_PASS 1
#include "sdfField.slang"
#include "sdfCone.slang"

static const int SDF_CONE_STEPS = 32;

[[vk::binding(13, 0)]] [format("r32f")] WTexture2D<float> sdfConeStartsOut;
[[vk::binding(14, 0)]] ConstantBuffer<SdfConeUniforms> sdfCone;

[shader("compute")]
[numthreads(8, 8, 1)]
void coneMain(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= sdfCone.tilesX || id.y >= sdfCone.tilesY) return;
    float2 frame = float2((float)sdfCone.width, (float)sdfCone.height);

    // The tile's pixels, and one more on every side.
    float2 low = float2(id.xy * SDF_CONE_TILE) - 1.0;
    float2 high = float2((id.xy + 1u) * SDF_CONE_TILE) + 1.0;
    float2 ndcLow = sdfConePixelToNdc(float2(low.x, high.y), frame);
    float2 ndcHigh = sdfConePixelToNdc(float2(high.x, low.y), frame);

    SdfEyeRay centre = sdfEyeRay(0.5 * (ndcLow + ndcHigh));
    float r0 = 0.0;
    float k = 0.0;
    float reach = centre.reach;
    for (int c = 0; c < 4; c++)
    {
        SdfEyeRay corner = sdfEyeRay(float2((c & 1) != 0 ? ndcHigh.x : ndcLow.x, (c & 2) != 0 ? ndcHigh.y : ndcLow.y));
        r0 = max(r0, length(corner.origin - centre.origin));
        k = max(k, length(corner.direction - centre.direction));
        reach = max(reach, corner.reach);
    }
    // A hair wider, for rounding in the unprojection.
    r0 = r0 * 1.001 + 1e-6;
    k = k * 1.001 + 1e-6;

    // Every union plane takes part from the start: an eye ray reads one only from where it
    // comes near it, so the beam's field is never above a ray's.
    gCandidateCount = 1;
    gBandFrom = SDF_FAR;
    gBandUntil = -SDF_FAR;
    gPlanesFrom = 0.0;
    gRayDirection = centre.direction;

    float epsilon = sdfFrame.trace.x;
    float grow = k + epsilon;
    float s = 0.0;
    for (int i = 0; i < SDF_CONE_STEPS; i++)
    {
        gRayT = s;
        float field = sceneDistance(centre.origin + centre.direction * s);
        float r = r0 + k * s;
        float threshold = epsilon * (1.0 + s);
        float anyWay = (field - r - threshold) / (1.0 + grow);
        float listed = (gListDistance - r - threshold) / (1.0 + grow);
        float leftOut = min((gStepLimit - r - threshold) / (1.0 + grow), (gCellClear - r - threshold) / grow);
        float step = max(anyWay, min(listed, leftOut));
        // Near a surface the steps shrink toward nothing: the rays go on from here.
        if (step < max(0.05 * (r + threshold), 1e-5)) break;
        s += step;
        if (s >= reach) break;
    }
    sdfConeStartsOut.Store(id.xy, max(s, 0.0));
}
