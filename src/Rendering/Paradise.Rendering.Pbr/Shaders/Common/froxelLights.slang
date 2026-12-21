// Forward+ light lists: the scene light slots that reach each froxel of the camera's light grid (a 32x32-pixel tile
// in one of frame.clusterParams.z logarithmic depth slices), in ascending slot order, rebuilt every frame by
// lightCull.slang. Shared by the scene programs (through uniforms.slang) and the fog's; the probe tracer, which has
// no room for another storage buffer, never includes it. Read the lists through the functions below, never the words:
// their layout is the engine's, and changes with the light limit (#553).
#ifndef PARADISE_PBR_FROXEL_LIGHTS_SLANG
#define PARADISE_PBR_FROXEL_LIGHTS_SLANG

#include "lighting.slang"

// Records, then slots. Record r is words 2r (the first word of its slots) and 2r + 1 (how many): record 0 lists the
// frame's directional lights, record 1 every light the fog shades wherever it is (directional, or of no range), and
// record 2 + f the point and spot lights of froxel f. A slot is 16 bits, two a word, the lower first, and each list
// starts on a word of its own. Binned conservatively (a light's sphere against the froxel's bounding box), so a list
// may hold a light that adds nothing there (its attenuation is zero), never miss one that adds something: the lists
// cull and must not change a pixel. Valid while clustering is on (frame.clusterParams.x >= 1).
[[vk::binding(3, 1)]]
StructuredBuffer<uint> froxelLights;

static const uint DirectionalLightRecord = 0;
static const uint UnboundedLightRecord = 1;
static const uint FirstFroxelRecord = 2;

/// Slots in ascending order: `count` of them from word `first` of froxelLights, or, where `first` is
/// EverySceneLightList, the slots 0 to count - 1.
struct LightList
{
    uint first;
    uint count;
};

static const uint EverySceneLightList = 0xffffffffu;
/// Past every slot: what a walked-out list reads as.
static const uint NoLightSlot = 0xffffffffu;

LightList lightListRecord(uint record)
{
    LightList list;
    list.first = froxelLights[record * 2];
    list.count = froxelLights[record * 2 + 1];
    return list;
}

/// Every live slot, as a list: what shades without clustering.
LightList everySceneLightList()
{
    LightList list;
    list.first = EverySceneLightList;
    list.count = (uint)sceneLightCount();
    return list;
}

LightList emptyLightList()
{
    LightList list;
    list.first = 0;
    list.count = 0;
    return list;
}

/// Slot n of a list, for n below its count.
uint lightListSlot(LightList list, uint n)
{
    if (list.first == EverySceneLightList) return n;
    return (froxelLights[list.first + (n >> 1)] >> ((n & 1u) << 4)) & 0xffffu;
}

uint lightListSlotOrNone(LightList list, uint n)
{
    return n < list.count ? lightListSlot(list, n) : NoLightSlot;
}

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

LightList froxelLightList(uint froxel) { return lightListRecord(FirstFroxelRecord + froxel); }

/// How many point and spot lights reach froxel f.
uint froxelLightCount(uint froxel) { return froxelLights[(FirstFroxelRecord + froxel) * 2 + 1]; }

/// The scene light slot of the n-th point or spot light (in ascending slot order) that reaches froxel f.
uint froxelLight(uint froxel, uint n) { return lightListSlot(froxelLightList(froxel), n); }

LightList directionalLightList() { return lightListRecord(DirectionalLightRecord); }

/// How many directional lights the frame has: they reach every froxel, and no froxel's list holds them.
uint directionalLightCount() { return froxelLights[DirectionalLightRecord * 2 + 1]; }

/// The scene light slot of the frame's n-th directional light, in ascending slot order.
uint directionalLight(uint n) { return lightListSlot(directionalLightList(), n); }

/// Lights a participating medium shades wherever it is: the directional ones, and point and spot lights of no range.
LightList unboundedLightList() { return lightListRecord(UnboundedLightRecord); }

/// Two lists walked as one, in ascending slot order, a slot both hold once: the lights one point shades, summed in the
/// order a loop over every slot would have summed them.
struct LightWalk
{
    LightList a;
    LightList b;
    uint nextA;
    uint nextB;
    uint headA;
    uint headB;

    [mutating]
    bool next(out uint slot)
    {
        slot = min(headA, headB);
        if (slot == NoLightSlot) return false;
        if (headA == slot) headA = lightListSlotOrNone(a, ++nextA);
        if (headB == slot) headB = lightListSlotOrNone(b, ++nextB);
        return true;
    }
};

LightWalk lightWalk(LightList a, LightList b)
{
    LightWalk walk;
    walk.a = a;
    walk.b = b;
    walk.nextA = 0;
    walk.nextB = 0;
    walk.headA = lightListSlotOrNone(a, 0);
    walk.headB = lightListSlotOrNone(b, 0);
    return walk;
}

#endif // PARADISE_PBR_FROXEL_LIGHTS_SLANG
