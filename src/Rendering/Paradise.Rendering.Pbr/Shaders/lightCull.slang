// Forward+ binning: each thread tests light spheres against one view-space froxel and writes that froxel's light
// set into froxelLightsOut (Common/froxelLights.slang's layout): the lights before cull.firstListed as bits of two mask
// words, which it owns, needing no atomics; the lights from there on, whose slots are past every masked one, as a
// list of their slots in ascending order. For the list a thread counts its lights, its workgroup adds the counts up and
// reserves the group's words with one atomic add on listCursor, and the thread fills its own run: no two threads
// write the same word, and a list is never cut short, because the CPU sizes the buffer from a bound on every list
// together (ClusterBinning.SlotBound). A frame of no more lights than the masks hold makes no list at all.
// Upload compact light centers, radii and scene slots; lighting.slang would add unused mandatory bindings.
// Upload CPU slice boundaries too: WGSL pow rounding can differ from MathF.Pow and change a froxel's lights.
//
// The same dispatch bins the frame's decals and fog volumes (#621), each a unit cube under a transform, as view-space
// boxes: a table of records of its own for each kind, after the lights' records and in their format, their lists
// reserved with the lights' in the group's one reservation. A frame that has none of a kind holds no table of it and
// runs none of its loops. Fog volumes are binned a froxel for the fog's froxel integration, which samples points, and
// a tile column for the march, which clips whole rays.

// A kind of box, decals or fog volumes, and where its sets go.
struct CullBoxSet
{
    uint first;       // its boxes in cullBoxes, in ascending slot order, from first to end
    uint end;
    uint firstListed; // the first of them a list holds rather than a mask; end where none is
    uint records;     // the record of froxel 0's set; zero where the frame bins none of the kind
};

struct LightCullUniforms
{
    float4 origin; // xy: NDC scale, zw: offset
    float4 depth;  // xy: NDC scale per view depth, zw: offset per view depth
    float4 params;  // x: near, y: far, z: tile size in pixels, w: light count in cullLights
    float4 screen;  // x: width, y: height, z: tilesX, w: tilesY
    float4 grid;    // x: zSlices, y: froxel count, zw unused
    uint listWords;   // words froxelLightsOut holds
    uint firstListed; // the first light of cullLights a list holds rather than a mask
    uint4 unbounded; // record 0, the point and spot lights of no range, which the CPU builds and the first thread writes
    CullBoxSet decals;
    CullBoxSet fogVolumes;
    uint fogColumns; // nonzero where the fog volumes are binned a tile column (record t for tile t), not a froxel
    uint lists;      // nonzero where any kind has a slot past its masks: the frame reserves list words
};

// One light as binning sees it. A directional light comes with a range that reaches every froxel
// (ClusterBinning.UnboundedRange), so every list holds it in its place among the others: the
// scene pass then walks one list, and binning needs no branch for it.
struct CullLight
{
    float4 viewPositionRange; // xyz: view-space centre, w: range
    uint slot;                // scene light slot (frameLights): what a froxel's set names this light by
};

// One decal or fog volume as binning sees it: its unit cube, transformed into view space and padded by the float
// steps a reader's own position may be off by (ClusterBinning.CullBox). Tested by its bounding box and its bounding
// sphere, both of which hold it, so a set may name a box that does not reach its froxel, never miss one that does.
struct CullBox
{
    float3 centre; // view space
    float radius;  // of the sphere about the centre that holds the box
    float3 extent; // half the view-space bounding box, along each view axis
    uint slot;     // what a set names this box by: the decal's or the volume's index in its buffer
};

[[vk::binding(0, 0)]]
ConstantBuffer<LightCullUniforms> cull;

// In ascending slot order, so each list comes out sorted.
[[vk::binding(1, 0)]]
StructuredBuffer<CullLight> cullLights;

[[vk::binding(2, 0)]]
RWStructuredBuffer<uint> froxelLightsOut;

// zSlices + 1 positive view distances: the near and far plane of every slice.
[[vk::binding(3, 0)]]
StructuredBuffer<float> sliceDepths;

// The first word no list holds yet: set by the CPU each frame to just past the records and the frame's own lists.
[[vk::binding(4, 0)]]
RWStructuredBuffer<Atomic<uint>> listCursor;

// The frame's decals, then its fog volumes, each kind in ascending slot order (cull.decals, cull.fogVolumes).
[[vk::binding(5, 0)]]
StructuredBuffer<CullBox> cullBoxes;

// Record r is the RecordWords words from RecordWords · r: two mask words, the list's first slot word and its count;
// froxel f's is record FirstFroxelRecord + f.
static const uint UnboundedRecord = 0;
static const uint FirstFroxelRecord = 1;
static const uint RecordWords = 4;
static const uint Workgroup = 64;

groupshared uint s_words[Workgroup];
groupshared uint s_groupFirst;

float2 ndcCorner(float pixelX, float pixelY)
{
    float ndcX = pixelX / cull.screen.x * 2.0 - 1.0;
    float ndcY = 1.0 - pixelY / cull.screen.y * 2.0;
    return float2(ndcX, ndcY);
}

// Same depth-parametric mapping as ViewDepthMapping.AtDepth, for both projection types.
float3 atDepth(float2 ndc, float depth)
{
    float2 origin = ndc * cull.origin.xy + cull.origin.zw;
    float2 slope = ndc * cull.depth.xy + cull.depth.zw;
    return float3(origin + depth * slope, -depth);
}

// The view-space bounding box of one tile between two view depths. Conservative: the box around its frustum, never
// smaller.
void tileBounds(int tileX, int tileY, float near, float far, out float3 aabbMin, out float3 aabbMax)
{
    // The tile's pixel rect, clamped to the frame: the last tile in a row is a partial one, and
    // letting it claim a full tile would bound lights into froxels no pixel occupies.
    float tileSize = cull.params.z;
    float x0 = (float)tileX * tileSize;
    float y0 = (float)tileY * tileSize;
    float x1 = min(x0 + tileSize, cull.screen.x);
    float y1 = min(y0 + tileSize, cull.screen.y);

    float2 corner00 = ndcCorner(x0, y0);
    float2 corner11 = ndcCorner(x1, y1);
    // Validated projections have no XY mixing, so these diagonals contain every axis extremum.
    float3 near00 = atDepth(corner00, near);
    float3 near11 = atDepth(corner11, near);
    float3 far00 = atDepth(corner00, far);
    float3 far11 = atDepth(corner11, far);
    aabbMin = min(min(near00, near11), min(far00, far11));
    aabbMax = max(max(near00, near11), max(far00, far11));
}

// Whether a box may reach bounds: its bounding box against them, and its bounding sphere. `widen` is 1 for the test a
// set is filled by, and a hair more for the count that reserves a list's words (see the lights' count below).
bool boxReaches(CullBox box, float3 aabbMin, float3 aabbMax, float widen)
{
    float3 delta = abs(box.centre - clamp(box.centre, aabbMin, aabbMax));
    return all(delta <= box.extent * widen) && dot(delta, delta) <= box.radius * box.radius * widen;
}

// Whether a box may reach a tile's column: the tile's bounds over the depths the box spans. What a ray through any
// pixel of the tile can meet of the box lies there, at whatever depth, also before the near plane and past the far
// one. Depths behind the eye are left out, which no ray reaches.
bool boxReachesColumn(CullBox box, int tileX, int tileY, float widen)
{
    float near = max(-box.centre.z - box.extent.z, 0.0);
    float far = -box.centre.z + box.extent.z;
    float3 aabbMin;
    float3 aabbMax;
    tileBounds(tileX, tileY, near, max(far, 0.0), aabbMin, aabbMax);
    // The count and the fill each work these bounds out, where a froxel's are worked out once for both: the count
    // takes them wider by more than two compilations of the same arithmetic can differ by.
    if (widen > 1.0)
    {
        float3 slack = (abs(aabbMin) + abs(aabbMax)) * 0.00001;
        aabbMin -= slack;
        aabbMax += slack;
    }
    return far >= 0.0 && boxReaches(box, aabbMin, aabbMax, widen);
}

// What one thread bins a kind of box against: its froxel's bounds, or its tile's column, which the threads of the
// first slice bin and the others leave alone.
struct BoxBin
{
    bool active;
    bool column;
    int tileX;
    int tileY;
    float3 aabbMin;
    float3 aabbMax;

    bool reaches(CullBox box, float widen)
    {
        bool reached;
        if (column) reached = boxReachesColumn(box, tileX, tileY, widen);
        else reached = boxReaches(box, aabbMin, aabbMax, widen);
        return reached;
    }
};

// The mask words of a kind's set: its boxes before set.firstListed, whose slots are below the mask limit.
uint2 boxMask(CullBoxSet set, BoxBin bin)
{
    uint2 mask = uint2(0u, 0u);
    uint end = bin.active ? set.firstListed : set.first;
    for (uint i = set.first; i < end; i++)
    {
        CullBox box = cullBoxes[i];
        if (!bin.reaches(box, 1.0)) continue;
        if (box.slot < 32u) mask.x |= 1u << box.slot;
        else mask.y |= 1u << (box.slot - 32u);
    }
    return mask;
}

// How many slots a kind's list may hold: its boxes from set.firstListed on, by the wider test.
uint boxListCount(CullBoxSet set, BoxBin bin)
{
    uint reserved = 0;
    uint end = bin.active ? set.end : set.firstListed;
    for (uint i = set.firstListed; i < end; i++)
    {
        if (bin.reaches(cullBoxes[i], 1.0001)) reserved++;
    }
    return reserved;
}

// Fills a kind's list, of at most `room` slots, from word `first` on, in slot order; returns how many it holds.
uint boxListFill(CullBoxSet set, BoxBin bin, uint first, uint room)
{
    uint count = 0;
    uint pending = 0;
    for (uint i = set.firstListed; i < set.end && count < room; i++)
    {
        CullBox box = cullBoxes[i];
        if (!bin.reaches(box, 1.0)) continue;
        uint slot = box.slot & 0xffffu;
        if ((count & 1u) == 0u) pending = slot;
        else froxelLightsOut[first + count / 2] = pending | (slot << 16);
        count++;
    }
    if ((count & 1u) != 0u) froxelLightsOut[first + count / 2] = pending;
    return count;
}

void writeRecord(uint record, uint2 mask, uint first, uint count)
{
    uint at = record * RecordWords;
    froxelLightsOut[at] = mask.x;
    froxelLightsOut[at + 1] = mask.y;
    froxelLightsOut[at + 2] = first;
    froxelLightsOut[at + 3] = count;
}

// Squared distance from a light's centre to the box, against its squared range: the one test binning makes.
float distanceSquared(CullLight light, float3 aabbMin, float3 aabbMax)
{
    float3 closest = clamp(light.viewPositionRange.xyz, aabbMin, aabbMax);
    float3 delta = light.viewPositionRange.xyz - closest;
    return dot(delta, delta);
}

[shader("compute")]
[numthreads(64, 1, 1)]
void lightCullMain(uint3 id: SV_DispatchThreadID, uint3 local: SV_GroupThreadID)
{
    uint froxel = id.x;
    bool inGrid = froxel < (uint)cull.grid.y;
    int lightCount = (int)cull.params.w;
    int firstListed = (int)cull.firstListed;
    int tilesX = (int)cull.screen.z;
    int tilesY = (int)cull.screen.w;
    int tileX = (int)(froxel % (uint)tilesX);
    int tileY = (int)((froxel / (uint)tilesX) % (uint)tilesY);
    int slice = (int)(froxel / (uint)(tilesX * tilesY));
    float3 aabbMin = float3(0.0, 0.0, 0.0);
    float3 aabbMax = float3(0.0, 0.0, 0.0);
    uint2 mask = uint2(0u, 0u);
    if (inGrid)
    {
        tileBounds(tileX, tileY, sliceDepths[slice], sliceDepths[slice + 1], aabbMin, aabbMax);
        for (int i = 0; i < firstListed; i++)
        {
            CullLight light = cullLights[i];
            float range = light.viewPositionRange.w;
            if (distanceSquared(light, aabbMin, aabbMax) > range * range) continue;
            uint bit = light.slot;
            if (bit < 32u) mask.x |= 1u << bit;
            else mask.y |= 1u << (bit - 32u);
        }
    }

    BoxBin decalBin = { inGrid, false, tileX, tileY, aabbMin, aabbMax };
    BoxBin fogBin = decalBin;
    if (cull.fogColumns != 0u)
    {
        fogBin.column = true;
        fogBin.active = inGrid && slice == 0;
    }
    uint2 decalMask = boxMask(cull.decals, decalBin);
    uint2 fogMask = boxMask(cull.fogVolumes, fogBin);

    // The slots past the masks, which a frame of up to MaskedSlots lights, decals and fog volumes has none of: a
    // branch every thread takes alike, as it reads a uniform.
    uint first = 0;
    uint count = 0;
    uint decalFirst = 0;
    uint decalCount = 0;
    uint fogFirst = 0;
    uint fogCount = 0;
    if (cull.lists != 0u)
    {
        // The count reserves room only: it takes a range a hair wider than the fill's test, so that a compiler that
        // contracts the two loops' arithmetic differently can never find more lights to fill than were counted.
        uint reserved = 0;
        if (inGrid)
        {
            for (int i = firstListed; i < lightCount; i++)
            {
                CullLight light = cullLights[i];
                float range = light.viewPositionRange.w;
                if (distanceSquared(light, aabbMin, aabbMax) <= range * range * 1.0001) reserved++;
            }
        }

        uint reservedDecals = boxListCount(cull.decals, decalBin);
        uint reservedFog = boxListCount(cull.fogVolumes, fogBin);

        // An inclusive prefix sum of the group's words (two slots a word, each list on words of its own), then one
        // reservation for the group.
        uint lightWords = (reserved + 1) / 2;
        uint decalWords = (reservedDecals + 1) / 2;
        uint words = lightWords + decalWords + (reservedFog + 1) / 2;
        s_words[local.x] = words;
        GroupMemoryBarrierWithGroupSync();
        for (uint offset = 1; offset < Workgroup; offset <<= 1)
        {
            uint before = local.x >= offset ? s_words[local.x - offset] : 0;
            GroupMemoryBarrierWithGroupSync();
            s_words[local.x] += before;
            GroupMemoryBarrierWithGroupSync();
        }
        if (local.x == Workgroup - 1) s_groupFirst = listCursor[0].add(s_words[Workgroup - 1]);
        GroupMemoryBarrierWithGroupSync();

        first = s_groupFirst + s_words[local.x] - words;
        // The CPU's bound makes this unreachable; it keeps a wrong bound from writing past the buffer.
        uint capacity = cull.listWords;
        bool fits = inGrid && first + words <= capacity;
        uint room = fits ? reserved : 0;
        uint pending = 0;
        for (int i = firstListed; i < lightCount && count < room; i++)
        {
            CullLight light = cullLights[i];
            float range = light.viewPositionRange.w;
            if (distanceSquared(light, aabbMin, aabbMax) > range * range) continue;
            uint slot = light.slot & 0xffffu;
            if ((count & 1u) == 0u) pending = slot;
            else froxelLightsOut[first + count / 2] = pending | (slot << 16);
            count++;
        }
        if ((count & 1u) != 0u) froxelLightsOut[first + count / 2] = pending;

        decalFirst = first + lightWords;
        decalCount = boxListFill(cull.decals, decalBin, decalFirst, fits ? reservedDecals : 0);
        fogFirst = decalFirst + decalWords;
        fogCount = boxListFill(cull.fogVolumes, fogBin, fogFirst, fits ? reservedFog : 0);
    }
    if (id.x == 0)
    {
        uint unbounded = UnboundedRecord * RecordWords;
        froxelLightsOut[unbounded] = cull.unbounded.x;
        froxelLightsOut[unbounded + 1] = cull.unbounded.y;
        froxelLightsOut[unbounded + 2] = cull.unbounded.z;
        froxelLightsOut[unbounded + 3] = cull.unbounded.w;
    }
    if (!inGrid) return;

    // Every word is written unconditionally: nothing clears this buffer between frames, so a froxel no light reaches
    // must be told it is empty rather than keep the last frame's set.
    uint record = (FirstFroxelRecord + froxel) * RecordWords;
    froxelLightsOut[record] = mask.x;
    froxelLightsOut[record + 1] = mask.y;
    froxelLightsOut[record + 2] = first;
    froxelLightsOut[record + 3] = count;

    // The tables a frame has: a froxel's decals, and its fog volumes or, by column, its tile's (froxel t of the first
    // slice is tile t).
    if (cull.decals.records != 0u) writeRecord(cull.decals.records + froxel, decalMask, decalFirst, decalCount);
    if (cull.fogVolumes.records != 0u && fogBin.active) writeRecord(cull.fogVolumes.records + froxel, fogMask, fogFirst, fogCount);
}
