// Forward+ light sets: the scene light slots that shade each froxel of the camera's light grid (a 32x32-pixel tile
// in one of frame.clusterParams.z logarithmic depth slices), rebuilt every frame by lightCull.slang. Shared by the
// scene programs (through uniforms.slang) and the fog's; the probe tracer, which has no room for another storage
// buffer, never includes it. Read the sets through the functions below, never the words: their layout is the
// engine's, and changes with the light limit (#553).
#ifndef PARADISE_PBR_FROXEL_LIGHTS_SLANG
#define PARADISE_PBR_FROXEL_LIGHTS_SLANG

#include "lighting.slang"

// Records, then lists. Record r is the four words from 4r: two mask words (bit s & 31 of word s >> 5 for each slot s
// the set holds below binning's mask limit, MaskedSlots at most), the first word of its list and how many slots the
// list holds: the set's slots from that limit up, 16 bits each, two a word, the lower first, in ascending order. Every
// masked slot is below every listed one, so the mask's bits, lowest first, then the list are the set in ascending
// order. A frame of no more lights than the limit lists none (frame.lightSets.lists is zero). Record 0 holds the point and
// spot lights of no range, which the fog shades wherever it is, and record 1 + f every light that reaches froxel f,
// directional ones included. Binned conservatively (a light's sphere against the froxel's bounding box), so a set may
// hold a light that adds nothing there (its attenuation is zero), never miss one that adds something: the sets cull
// and must not change a pixel. Valid while clustering is on (frame.clusterParams.x >= 1).
//
// After the lights' records the buffer holds a table of records for each other kind of thing a frame bins (#621): the
// decals a froxel's fragments may lie in, and the fog volumes a froxel's points may lie in or, in a frame that marches
// its fog, the fog volumes a screen tile's rays may cross. Each record is a light record's four words over that kind's
// slots, its list among the lights' lists. Where a table starts is told to its readers (decalFrame.settings.y, the
// fog's uniforms), zero where the frame holds none; read one through slotRecord.
[[vk::binding(3, 1)]]
StructuredBuffer<uint> froxelLights;

static const uint UnboundedLightRecord = 0;
static const uint FirstFroxelRecord = 1;
static const uint LightRecordWords = 4;
static const uint MaskedSlots = 64;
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

/// The scene light slot at a position of a list in froxelLights: a 16-bit half of a word.
uint listedSlotAt(uint position)
{
    return (froxelLights[position >> 1] >> ((position & 1u) << 4)) & 0xffffu;
}

/// The scene light slot at a position of a list: listedSlotAt's, or a slot itself from EverySlotPosition on.
uint sceneLightAt(uint position)
{
    if (position >= EverySlotPosition) return position - EverySlotPosition;
    return listedSlotAt(position);
}

/// The n-th lowest set bit of a word with more than n set.
uint nthSetBit(uint word, uint n)
{
    for (uint k = 0; k < n; k++) word &= word - 1u;
    return firstbitlow(word);
}

/// A set of scene light slots, lowest first: the bits of a mask over 64 slots from a base, then a list's slots.
///
/// The scene program walks it as windows: the mask's slots, then the list's next ones within 64 of the lowest moved
/// into the mask (nextWindow), and so on. Its light loop then picks a slot as the masks it replaced did, and keeps
/// the list out of it: a loop that took each slot from the mask or the list cost the scene pass 2-3% on AMD's Vulkan
/// compiler, and its variants up to 25% on D3D12 (docs/development/rendering.md).
struct LightSet
{
    uint2 mask; // bit k & 31 of word k >> 5 for slot base + k
    uint base;
    uint2 list; // the list's positions for sceneLightAt: x the next, y one past the last

    /// Takes the mask's lowest slot.
    [mutating]
    bool nextMasked(out uint slot)
    {
        if (mask.x != 0u)
        {
            slot = base + firstbitlow(mask.x);
            mask.x &= mask.x - 1u;
            return true;
        }
        if (mask.y != 0u)
        {
            slot = base + 32u + firstbitlow(mask.y);
            mask.y &= mask.y - 1u;
            return true;
        }
        slot = NoLightSlot;
        return false;
    }

    /// Moves the list's next slots, those within 64 of the lowest of them, into the empty mask; false once the list
    /// is empty.
    [mutating]
    bool nextWindow()
    {
        if (list.x >= list.y) return false;
        if (list.x >= EverySlotPosition)
        {
            // Every live slot from list.x on: the next 64 of them, without reading a word.
            base = list.x - EverySlotPosition;
            uint left = list.y - list.x;
            mask.x = left >= 32u ? 0xffffffffu : (1u << left) - 1u;
            mask.y = left >= 64u ? 0xffffffffu : left > 32u ? (1u << (left - 32u)) - 1u : 0u;
            list.x += min(left, 64u);
            return true;
        }
        base = listedSlotAt(list.x);
        while (list.x < list.y)
        {
            uint offset = listedSlotAt(list.x) - base;
            if (offset >= 64u) break;
            if (offset < 32u) mask.x |= 1u << offset;
            else mask.y |= 1u << (offset - 32u);
            list.x++;
        }
        return true;
    }

    /// Takes the set's lowest slot: for loops that are not the scene pass's.
    [mutating]
    bool next(out uint slot)
    {
        if (nextMasked(slot)) return true;
        if (!nextWindow()) return false;
        return nextMasked(slot);
    }
};

/// A record's set. Its list is read only where frame.lightSets.lists says the frame lists any slot, so that a frame of no
/// more lights than the masks hold costs a fragment the two words the masks did.
LightSet lightRecord(uint record)
{
    uint at = record * LightRecordWords;
    LightSet set;
    set.mask = uint2(froxelLights[at], froxelLights[at + 1u]);
    set.base = 0u;
    set.list = uint2(0u, 0u);
    if (frame.lightSets.lists != 0u)
    {
        uint first = froxelLights[at + 2u] * 2u;
        set.list = uint2(first, first + froxelLights[at + 3u]);
    }
    return set;
}

/// Every live slot: what shades without clustering. The slots past the masks come as list positions from
/// EverySlotPosition on, which the frame uniforms carry: computed here, they too cost the scene program registers on
/// AMD's D3D12 compiler.
LightSet everySceneLight()
{
    uint count = (uint)sceneLightCount();
    LightSet set;
    set.mask.x = count >= 32u ? 0xffffffffu : (1u << count) - 1u;
    set.mask.y = count >= MaskedSlots ? 0xffffffffu : count > 32u ? (1u << (count - 32u)) - 1u : 0u;
    set.base = 0u;
    set.list = uint2(frame.lightSets.everyFirst, frame.lightSets.everyEnd);
    return set;
}

/// A set of decals or of fog volumes: slots, lowest first, as a light set is.
typealias SlotSet = LightSet;

/// The set a record of a decal or fog volume table holds. Its list is read only where `lists` says the frame's sets
/// of that kind hold any, as a light record's is.
SlotSet slotRecord(uint record, bool lists)
{
    uint at = record * LightRecordWords;
    SlotSet set;
    set.mask = uint2(froxelLights[at], froxelLights[at + 1u]);
    set.base = 0u;
    set.list = uint2(0u, 0u);
    if (lists)
    {
        uint first = froxelLights[at + 2u] * 2u;
        set.list = uint2(first, first + froxelLights[at + 3u]);
    }
    return set;
}

/// Every slot below a count: what a reader walks where the frame binned no sets of its kind.
SlotSet everySlot(uint count)
{
    SlotSet set;
    set.mask.x = count >= 32u ? 0xffffffffu : (1u << count) - 1u;
    set.mask.y = count >= MaskedSlots ? 0xffffffffu : count > 32u ? (1u << (count - 32u)) - 1u : 0u;
    set.base = 0u;
    set.list = count > MaskedSlots ? uint2(EverySlotPosition + MaskedSlots, EverySlotPosition + count) : uint2(0u, 0u);
    return set;
}

/// The screen tile under a pixel: the record, within its table, of a set binned by tile column.
uint tileAt(float2 pixel)
{
    int tilesX = (int)frame.clusterParams.x;
    int tilesY = (int)frame.clusterParams.y;
    int tileX = clamp((int)(pixel.x / 32.0), 0, tilesX - 1);
    int tileY = clamp((int)(pixel.y / 32.0), 0, tilesY - 1);
    return (uint)(tileY * tilesX + tileX);
}

/// The lights that reach froxel f, lowest slot first, while clustering is on: the lights a point there shades.
/// Without clustering every live slot shades (everySceneLight). A caller that finds the froxel from a view depth it
/// needs for nothing else computes the depth under its test of frame.clusterParams.x: computed before it, the scene
/// pass was 18% slower on D3D12 on an RX 6900 XT, its program holding more registers.
LightSet froxelLightSet(uint froxel) { return lightRecord(FirstFroxelRecord + froxel); }

/// The point and spot lights of no range, while clustering is on.
LightSet unboundedLightSet() { return lightRecord(UnboundedLightRecord); }

/// How many lights reach froxel f: its point and spot lights, and every directional light.
uint froxelLightCount(uint froxel)
{
    uint at = (FirstFroxelRecord + froxel) * LightRecordWords;
    return countbits(froxelLights[at]) + countbits(froxelLights[at + 1u]) + froxelLights[at + 3u];
}

/// The scene light slot of the n-th light (in ascending slot order, n below froxelLightCount(f)) that reaches froxel f.
uint froxelLight(uint froxel, uint n)
{
    uint at = (FirstFroxelRecord + froxel) * LightRecordWords;
    uint low = froxelLights[at];
    uint high = froxelLights[at + 1u];
    if (n < countbits(low)) return nthSetBit(low, n);
    n -= countbits(low);
    if (n < countbits(high)) return 32u + nthSetBit(high, n);
    return sceneLightAt(froxelLights[at + 2u] * 2u + n - countbits(high));
}

/// Two sets walked as one, in ascending slot order, a slot both hold once: the lights one point of the fog shades,
/// summed in the order a loop over every slot would sum them. The masks are joined; the lists, past every masked
/// slot of either, are merged.
struct LightWalk
{
    LightSet masks;
    uint2 a;
    uint2 b;
    uint headA;
    uint headB;

    [mutating]
    bool next(out uint slot)
    {
        if (masks.nextMasked(slot)) return true;
        slot = min(headA, headB);
        if (slot == NoLightSlot) return false;
        if (headA == slot) headA = ++a.x < a.y ? sceneLightAt(a.x) : NoLightSlot;
        if (headB == slot) headB = ++b.x < b.y ? sceneLightAt(b.x) : NoLightSlot;
        return true;
    }
};

LightWalk lightWalk(LightSet first, LightSet second)
{
    LightWalk walk;
    walk.masks.mask = first.mask | second.mask;
    walk.masks.base = 0u;
    walk.masks.list = uint2(0u, 0u);
    walk.a = first.list;
    walk.b = second.list;
    walk.headA = first.list.x < first.list.y ? sceneLightAt(first.list.x) : NoLightSlot;
    walk.headB = second.list.x < second.list.y ? sceneLightAt(second.list.x) : NoLightSlot;
    return walk;
}

#endif // PARADISE_PBR_FROXEL_LIGHTS_SLANG
