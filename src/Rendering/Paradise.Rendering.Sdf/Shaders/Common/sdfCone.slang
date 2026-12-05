// What the cone prepass (sdfConeMain.slang) and the scene programs that read it (SDF_CONE) share:
// its uniforms, and the one mapping between a pixel and NDC both sides use, so that a tile's beam
// holds exactly the eye rays of the pixels that read it, whichever way a backend turns its
// framebuffer. SdfConeUniformsGpu mirrors the uniforms.
#ifndef PARADISE_SDF_CONE_SLANG
#define PARADISE_SDF_CONE_SLANG

// The side of a tile, in pixels: one beam and one start for each.
static const uint SDF_CONE_TILE = 8u;

struct SdfConeUniforms
{
    uint width;  // the frame, in pixels
    uint height;
    uint tilesX; // tiles across and down: the starts texture's size
    uint tilesY;
};

// NDC of a point given in pixels from the frame's top left.
float2 sdfConePixelToNdc(float2 pixel, float2 frame)
{
    return float2(pixel.x / frame.x * 2.0 - 1.0, 1.0 - pixel.y / frame.y * 2.0);
}

// The tile of the pixel whose centre is at NDC ndc.
uint2 sdfConeTile(float2 ndc, float2 frame)
{
    float2 pixel = clamp(float2(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5) * frame, float2(0.0, 0.0), frame - 1.0);
    return uint2(pixel) / SDF_CONE_TILE;
}

#endif // PARADISE_SDF_CONE_SLANG
