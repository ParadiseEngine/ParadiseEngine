// The texel of the fallback pass's results (SdfTargets.FallbackResults) that holds its index-th
// result: SDF_FALLBACK_RESULTS a listed pixel, in list order, SDF_FALLBACK_ROW to a row.
static const uint SDF_FALLBACK_ROW = 2048u;
#ifdef SDF_GBUFFER
static const uint SDF_FALLBACK_RESULTS = 3u;
#else
static const uint SDF_FALLBACK_RESULTS = 1u;
#endif

uint2 sdfFallbackTexel(uint index)
{
    return uint2(index % SDF_FALLBACK_ROW, index / SDF_FALLBACK_ROW);
}
