// Forward+ light lists: the scene light slots that shade each froxel of the camera's light grid (a 32x32-pixel tile
// in one of frame.clusterParams.z logarithmic depth slices), in ascending slot order, rebuilt every frame by
// lightCull.slang. Shared by the scene programs (through uniforms.slang) and the fog's; the probe tracer, which has
// no room for another storage buffer, never includes it. Read the lists through the functions below, never the words:
// their layout is the engine's, and changes with the light limit (#553).
#ifndef PARADISE_PBR_FROXEL_LIGHTS_SLANG
#define PARADISE_PBR_FROXEL_LIGHTS_SLANG

#include "lighting.slang"

// Records, then slots. Record r is words 2r (the first word of its slots) and 2r + 1 (how many): record 0 lists the
// point and spot lights of no range, which the fog shades wherever it is, and record 1 + f every light that reaches
// froxel f, directional ones included. A slot is 16 bits, two a word, the lower first, and each list starts on a word
// of its own. Binned conservatively (a light's sphere against the froxel's bounding box), so a list may hold a light
// that adds nothing there (its attenuation is zero), never miss one that adds something: the lists cull and must not
// change a pixel. Valid while clustering is on (frame.clusterParams.x >= 1).
[[vk::binding(3, 1)]]
StructuredBuffer<uint> froxelLights;

static const uint UnboundedLightRecord = 0;
static const uint FirstFroxelRecord = 1;
// Positions from this one on name slots themselves (slot = position - EverySlotPosition), not 16-bit halves of
// froxelLights, which a buffer binding's 32-bit size keeps below it.
static const uint EverySlotPosition = 0x80000000u;
static const uint NoLightSlot = 0xffffffffu;

/// The froxel holding a pixel (its x and y in the frame, as SV_Position gives them) at a view depth (along the camera's
/// forward axis): the tile under the pixel and the slice of the depth, both clamped to the grid.
uint froxelAt(float2 pixel, float viewDepth)
{
    int tilesX = (int)frame.clusterParams.x;
    int tilesY = (int)frame.clusterParams.y;
    int zSlices = (int)frame.clusterParams.z;
    int tileX = clamp((int)(pixel.x / 32.0), 0, tilesX - 1);
    int tileY = clamp((int)(pixel.y / 32.0), 0, tilesY - 1);
    float nearZ = frame.cameraForward.w;
    float farZ = frame.clusterParams.w;
    int slice = clamp((int)(log(viewDepth / nearZ) / log(farZ / nearZ) * (float)zSlices), 0, zSlices - 1);
    return (uint)((slice * tilesY + tileY) * tilesX + tileX);
}

/// A list's slots as a run of positions: x the first, y one past the last.
uint2 lightListPositions(uint record)
{
    uint first = froxelLights[record * 2] * 2;
    return uint2(first, first + froxelLights[record * 2 + 1]);
}

/// Every live slot as a run of positions: what shades without clustering.
uint2 everySceneLightPositions()
{
    return uint2(EverySlotPosition, EverySlotPosition + (uint)sceneLightCount());
}

/// The scene light slot at a position of a run.
uint sceneLightAt(uint position)
{
    if (position >= EverySlotPosition) return position - EverySlotPosition;
    return (froxelLights[position >> 1] >> ((position & 1u) << 4)) & 0xffffu;
}

/// How many lights reach froxel f: its point and spot lights, and every directional light.
uint froxelLightCount(uint froxel) { return froxelLights[(FirstFroxelRecord + froxel) * 2 + 1]; }

/// The scene light slot of the n-th light (in ascending slot order) that reaches froxel f.
uint froxelLight(uint froxel, uint n) { return sceneLightAt(lightListPositions(FirstFroxelRecord + froxel).x + n); }

/// The lights a point shades, as a run of positions for sceneLightAt, in ascending slot order: its froxel's list
/// while clustering is on, every live slot while it is off. Two words a fragment carries through its light loop, as
/// the masks this replaced did.
uint2 sceneLightPositions(float2 pixel, float viewDepth)
{
    if (frame.clusterParams.x < 1.0) return everySceneLightPositions();
    return lightListPositions(FirstFroxelRecord + froxelAt(pixel, viewDepth));
}

/// The point and spot lights of no range, while clustering is on.
uint2 unboundedLightPositions() { return lightListPositions(UnboundedLightRecord); }

/// Two runs of positions walked as one, in ascending slot order, a slot both hold once: the lights one point of the
/// fog shades, summed in the order a loop over every slot would sum them.
struct LightWalk
{
    uint2 a;
    uint2 b;
    uint headA;
    uint headB;

    [mutating]
    bool next(out uint slot)
    {
        slot = min(headA, headB);
        if (slot == NoLightSlot) return false;
        if (headA == slot) headA = ++a.x < a.y ? sceneLightAt(a.x) : NoLightSlot;
        if (headB == slot) headB = ++b.x < b.y ? sceneLightAt(b.x) : NoLightSlot;
        return true;
    }
};

LightWalk lightWalk(uint2 a, uint2 b)
{
    LightWalk walk;
    walk.a = a;
    walk.b = b;
    walk.headA = a.x < a.y ? sceneLightAt(a.x) : NoLightSlot;
    walk.headB = b.x < b.y ? sceneLightAt(b.x) : NoLightSlot;
    return walk;
}

#endif // PARADISE_PBR_FROXEL_LIGHTS_SLANG
