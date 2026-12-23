// Builds the grid of shape lists (Common/sdfField.slang's sdfGrid, SdfGrid.cs's layout) on the GPU,
// for scenes that change from frame to frame. The CPU chooses the grid (origin, cell, guard, dims),
// writes the header and the kept list, and uploads the bounded items: each one's grown sphere, its
// list entry and whether it blends. The passes below write every cell's record and list:
//
//   placeInstances each instance writes its group's shapes, placed, into the items after the scene's
//   clearStamps   (with whole lists kept) zero the stamps patches mark moved shapes and instances with
//   clearCells    zero each cell's count, scatter cursor, blend flag and patch mark
//   countItems    each item counts the cells its grown sphere comes within the guard of
//   scanLocal     each cell's slot (its items and the kept shapes, if it has items, and the slack a
//   scanBlocks      patch may grow into), summed to where it starts, in blocks of 1024 cells and
//   scanAdd         then over the blocks
//   scatterItems  each item writes its entry into those cells, in no particular order
//   finishCells   each listed cell merges in the kept shapes and sorts its list: entries number the
//                 fold order (scene shapes, then each instance's shapes), so sorting them is that
//                 order. Writes every record but the empty cells' clearance.
//   distanceX/Y/Z each cell's distance, in cells (the largest of three axes), to the nearest listed
//                 cell, up to SDF_GRID_CLEAR_CELLS + 1, as SdfGrid.Distances finds it
//   emptyClearance the empty cells' clearance from it
//   pruneCells    each listed cell's list shortened to what its fold needs within it, as
//                 SdfGrid.Prune shortens it (see there): exact, for distance and material
//
// A scene that moves in part keeps every cell's whole list as well (gridLists, beside the pruned one
// in gridOut, at the same place), and a frame that moves only some items patches the grid instead
// of building it again: only the cells a moved item reached before or reaches now are listed again,
// from their whole lists less the moved items plus the moved items that reach them now, and pruned.
// Each list comes out as the build would make it, entry for entry:
//
//   patchBegin    zero the frame's counters
//   patchMove     each moved item notes where it was, stamps its shape or instance, and takes its
//                 new place (an instance's shapes placed as placeInstances places them)
//   patchMark     each moved item lists the cells it reached and reaches, once each
//   patchCount    each moved item counts the cells it reaches now
//   patchAlloc    each listed-again cell counts what it keeps and gains, and takes its slot again or
//                 a larger one from the arena past the lists
//   patchScatter  each moved item writes its entry into the cells it reaches now
//   patchFinish   each listed-again cell writes its whole list, sorted, its record, and prunes it
//   patchListed, patchDistanceX/Y/Z, patchClearance
//                 where a cell turned empty or listed, every empty cell's clearance found again
//
// The arena can run out: then the patch stops before writing a list, and the build's passes, which
// a patch frame also dispatches but which return at once otherwise, build the whole grid again, all
// but the empty cells' clearance, which the patch's last passes find.
//
// Every entry point shares one layout, so one bind group serves the whole build.

#define SDF_SHAPES_BINDING 5
#include "Common/sdfShapes.slang"

static const uint SDF_GRID_HEADER = 16u;
static const uint SDF_GRID_RECORD = 4u;
static const uint SDF_GRID_CLEAR_CELLS = 15u;
static const uint SDF_GRID_CAP = SDF_GRID_CLEAR_CELLS + 1u;
static const uint SDF_SCAN_BLOCK = 1024u;
static const uint SDF_SORT_LOCAL = 64u;
// Uints a moved item takes in gridScratch: its new sphere, its old one, its item, its entry, whether
// it blends, and one unused.
static const uint SDF_MOVE_UINTS = 12u;

struct SdfGridBuildParams
{
    uint3 dims;       // cells along each axis
    uint cells;       // and in all
    float4 origin;    // xyz the grid's corner, w the cell size
    float4 sizes;     // x the guard
    uint items;
    uint kept;        // kept shapes
    uint keptStart;   // where the kept list starts
    uint poolStart;   // where the lists start
    uint instances;
    uint sceneItems;  // the scene's items; the instances' follow
    uint firstsAt;    // where each instance's first item sits in gridScratch
    uint keepsLists;  // 1 where the whole lists are kept in gridLists
    uint slack;       // a slot's slack
    uint arenaStart;
    uint arenaEnd;
    uint moves;       // moved items; 0 is a build, not a patch
    uint movesAt;     // where they sit in gridScratch
    uint reachBound;  // cells they can reach at most
    uint stamp;       // this patch's stamp
    uint stampsAt;    // where the stamps sit in gridScratch
    uint sceneShapes; // scene shapes, whose stamps the instances' follow
    uint reachedAt;   // where the reached cells' list sits
    uint stagedAt;    // where the new entries are staged
    uint stageBound;  // entries a patch can stage at most
};

struct SdfGridItem
{
    float4 sphere; // xyz center, w grown radius
    uint entry;    // the list entry: a scene shape, or an instance's shape
    uint blends;   // 1 where planes blend toward it
    uint pad0;
    uint pad1;
};

[[vk::binding(0, 0)]] ConstantBuffer<SdfGridBuildParams> gridBuild;
[[vk::binding(1, 0)]] RWStructuredBuffer<SdfGridItem> gridItems;
[[vk::binding(2, 0)]] RWStructuredBuffer<uint> gridOut;
// Per cell, in quarters: counts, scatter cursors, blend flags, patch marks; then the counters a
// patch shares (SDF_GLOBAL_*).
[[vk::binding(3, 0)]] RWStructuredBuffer<Atomic<uint>> gridAtomics;
// Per cell, in quarters: where its slot starts, the distance passes' two arrays, its slot's size;
// then the block sums, each instance's first item, the stamps, and a patch's own data.
[[vk::binding(4, 0)]] RWStructuredBuffer<uint> gridScratch;
// The whole lists, where gridOut holds the pruned ones, when gridBuild.keepsLists is 1.
[[vk::binding(8, 0)]] RWStructuredBuffer<uint> gridLists;

// The placed instances and their groups' shapes, as sdfField.slang's SdfInstance and
// sdfGroupShapes hold them, for the pruning.
struct SdfGridInstance
{
    float4x4 worldToLocal;
    float4 bounds;
    float4 group; // x first shape in gridGroupShapes, y their count, z uniform scale
};
[[vk::binding(6, 0)]] StructuredBuffer<SdfGridInstance> gridInstances;
[[vk::binding(7, 0)]] StructuredBuffer<SdfShape> gridGroupShapes;

static const uint SDF_GRID_INSTANCE_BIT = 0x80000000u;
static const uint SDF_GRID_INSTANCE_SHAPE_BITS = 13u;
static const float SDF_PRUNE_SLACK = 1e-5;

static const uint SDF_GLOBAL_REACHED = 0u;
static const uint SDF_GLOBAL_STAGED = 1u;
static const uint SDF_GLOBAL_ARENA = 2u;
static const uint SDF_GLOBAL_OVERFLOW = 3u;
static const uint SDF_GLOBAL_FLIPPED = 4u;

uint sdfCells() { return gridBuild.cells; }
uint sdfCountAt(uint c) { return c; }
uint sdfCursorAt(uint c) { return sdfCells() + c; }
uint sdfFlagAt(uint c) { return 2u * sdfCells() + c; }
uint sdfMarkAt(uint c) { return 3u * sdfCells() + c; }
uint sdfGlobalAt(uint g) { return 4u * sdfCells() + g; }
uint sdfStartAt(uint c) { return c; }
uint sdfDistanceA(uint c) { return sdfCells() + c; }
uint sdfDistanceB(uint c) { return 2u * sdfCells() + c; }
uint sdfSlotAt(uint c) { return 3u * sdfCells() + c; }
uint sdfBlockAt(uint b) { return 4u * sdfCells() + b; }

uint sdfCellIndex(uint3 at) { return at.x + gridBuild.dims.x * (at.y + gridBuild.dims.y * at.z); }

bool sdfKeepsLists() { return gridBuild.keepsLists != 0u; }

// The list being built: in gridLists where the whole lists are kept, in gridOut otherwise.
uint sdfListLoad(uint at) { return sdfKeepsLists() ? gridLists[at] : gridOut[at]; }
void sdfListStore(uint at, uint entry)
{
    if (sdfKeepsLists()) gridLists[at] = entry;
    else gridOut[at] = entry;
}

// Whether the build's passes run: in a build, or in a patch whose arena ran out.
bool sdfBuilds() { return gridBuild.moves == 0u || gridAtomics[sdfGlobalAt(SDF_GLOBAL_OVERFLOW)].load() != 0u; }

// Whether a patch finds the empty cells' clearance again: one turned empty or listed, or the build's
// passes ran in its place, which leave it to these.
bool sdfPatchFlipped()
{
    return gridAtomics[sdfGlobalAt(SDF_GLOBAL_FLIPPED)].load() != 0u || gridAtomics[sdfGlobalAt(SDF_GLOBAL_OVERFLOW)].load() != 0u;
}

// The cells an item's grown sphere comes within the guard of, as SdfGrid.Visit finds them: the
// box of cells around it, each kept where its nearest point lies within the reach.
void sdfSphereCells(float4 sphere, out int3 low, out int3 high)
{
    float3 origin = gridBuild.origin.xyz;
    float cell = gridBuild.origin.w;
    float reach = sphere.w + gridBuild.sizes.x;
    float3 lo = max((sphere.xyz - reach - origin) / cell, float3(0.0, 0.0, 0.0));
    float3 hi = (sphere.xyz + reach - origin) / cell;
    low = int3(lo);
    high = min(int3(hi), int3(gridBuild.dims) - 1);
}

bool sdfSphereReaches(float4 sphere, int3 at)
{
    float3 origin = gridBuild.origin.xyz;
    float cell = gridBuild.origin.w;
    float reach = sphere.w + gridBuild.sizes.x;
    float3 boxMin = origin + float3(at) * cell;
    float3 nearest = clamp(sphere.xyz, boxMin, boxMin + cell);
    float3 away = nearest - sphere.xyz;
    return dot(away, away) <= reach * reach;
}

// Shape s of instance k, placed as SdfSceneData places it for the CPU build: its bounds and blend
// margin carried into the world and scaled, or the instance's whole sphere for a group with an
// intersection. worldToLocal is a similarity: its linear part times the scale squared, transposed,
// undoes it.
SdfGridItem sdfPlaceShape(uint k, uint s)
{
    SdfGridInstance placed = gridInstances[k];
    float scale = placed.group.z;
    float4x4 m = placed.worldToLocal;
    float3x3 linear = (float3x3)m;
    float3 offset = float3(m[0][3], m[1][3], m[2][3]);
    SdfShape shape = gridGroupShapes[(uint)placed.group.x + s];
    SdfGridItem item;
    item.sphere = placed.group.w > 0.5
        ? placed.bounds
        : float4(scale * scale * mul(transpose(linear), shape.bounds.xyz - offset), (shape.bounds.w + shape.cull.x) * scale * 1.001 + 1e-4);
    item.entry = SDF_GRID_INSTANCE_BIT | (k << SDF_GRID_INSTANCE_SHAPE_BITS) | s;
    item.blends = 0u;
    item.pad0 = 0u;
    item.pad1 = 0u;
    return item;
}

[shader("compute")]
[numthreads(64, 1, 1)]
void placeInstances(uint3 id : SV_DispatchThreadID)
{
    uint k = id.x;
    if (k >= gridBuild.instances) return;
    uint first = gridBuild.sceneItems + gridScratch[gridBuild.firstsAt + k];
    uint count = (uint)gridInstances[k].group.y;
    for (uint s = 0u; s < count; s++) gridItems[first + s] = sdfPlaceShape(k, s);
}

[shader("compute")]
[numthreads(256, 1, 1)]
void clearStamps(uint3 id : SV_DispatchThreadID)
{
    if (id.x < gridBuild.sceneShapes + gridBuild.instances) gridScratch[gridBuild.stampsAt + id.x] = 0u;
}

[shader("compute")]
[numthreads(256, 1, 1)]
void clearCells(uint3 id : SV_DispatchThreadID)
{
    if (!sdfBuilds()) return;
    uint c = id.x;
    if (c == 0u) gridAtomics[sdfGlobalAt(SDF_GLOBAL_ARENA)].store(gridBuild.arenaStart);
    if (c >= sdfCells()) return;
    gridAtomics[sdfCountAt(c)].store(0u);
    gridAtomics[sdfCursorAt(c)].store(0u);
    gridAtomics[sdfFlagAt(c)].store(0u);
    gridAtomics[sdfMarkAt(c)].store(0u);
}

[shader("compute")]
[numthreads(256, 1, 1)]
void countItems(uint3 id : SV_DispatchThreadID)
{
    if (!sdfBuilds()) return;
    if (id.x >= gridBuild.items) return;
    SdfGridItem item = gridItems[id.x];
    int3 low;
    int3 high;
    sdfSphereCells(item.sphere, low, high);
    for (int z = low.z; z <= high.z; z++)
    for (int y = low.y; y <= high.y; y++)
    for (int x = low.x; x <= high.x; x++)
    {
        if (!sdfSphereReaches(item.sphere, int3(x, y, z))) continue;
        uint c = sdfCellIndex(uint3(x, y, z));
        gridAtomics[sdfCountAt(c)].add(1u);
        if (item.blends != 0u) gridAtomics[sdfFlagAt(c)].max(1u);
    }
}

groupshared uint s_scan[SDF_SCAN_BLOCK];

// Thread t of the scan's 256 takes values t, t + 256, t + 512 and t + 768. Its loops run that fixed
// count and test the value inside: FXC, which compiles Dawn's D3D12 shaders, rejects a barrier in a
// loop it can't prove uniform, and a loop from the thread's index nested in the barrier's makes it
// so (X3663). Dawn then leaves the pipeline invalid and the grid unwritten.
static const uint SDF_SCAN_THREADS = 256u;
static const uint SDF_SCAN_EACH = SDF_SCAN_BLOCK / SDF_SCAN_THREADS;

// An exclusive sum over s_scan's 1024 values, by 256 threads; returns the block's total.
uint sdfScanShared(uint thread)
{
    // Up-sweep, then down-sweep (Blelloch).
    uint offset = 1u;
    for (uint d = SDF_SCAN_BLOCK >> 1; d > 0u; d >>= 1)
    {
        GroupMemoryBarrierWithGroupSync();
        for (uint e = 0u; e < SDF_SCAN_EACH; e++)
        {
            uint k = thread + e * SDF_SCAN_THREADS;
            if (k < d)
            {
                uint a = offset * (2u * k + 1u) - 1u;
                uint b = offset * (2u * k + 2u) - 1u;
                s_scan[b] += s_scan[a];
            }
        }
        offset <<= 1;
    }
    GroupMemoryBarrierWithGroupSync();
    uint total = s_scan[SDF_SCAN_BLOCK - 1u];
    GroupMemoryBarrierWithGroupSync();
    if (thread == 0u) s_scan[SDF_SCAN_BLOCK - 1u] = 0u;
    for (uint d = 1u; d < SDF_SCAN_BLOCK; d <<= 1)
    {
        offset >>= 1;
        GroupMemoryBarrierWithGroupSync();
        for (uint e = 0u; e < SDF_SCAN_EACH; e++)
        {
            uint k = thread + e * SDF_SCAN_THREADS;
            if (k < d)
            {
                uint a = offset * (2u * k + 1u) - 1u;
                uint b = offset * (2u * k + 2u) - 1u;
                uint t = s_scan[a];
                s_scan[a] = s_scan[b];
                s_scan[b] += t;
            }
        }
    }
    GroupMemoryBarrierWithGroupSync();
    return total;
}

// A listed cell's slot: its items, the kept shapes, and room for a patch to grow its list into.
uint sdfSlotSize(uint items) { return items > 0u ? items + gridBuild.kept + gridBuild.slack : 0u; }

[shader("compute")]
[numthreads(256, 1, 1)]
void scanLocal(uint3 group : SV_GroupID, uint3 local : SV_GroupThreadID)
{
    // Every thread reaches the barriers, as WGSL requires; where the build does not run, nothing is written.
    bool builds = sdfBuilds();
    uint thread = local.x;
    uint first = group.x * SDF_SCAN_BLOCK;
    for (uint e = 0u; e < SDF_SCAN_EACH; e++)
    {
        uint k = thread + e * SDF_SCAN_THREADS;
        uint c = first + k;
        s_scan[k] = sdfSlotSize(builds && c < sdfCells() ? gridAtomics[sdfCountAt(c)].load() : 0u);
    }
    uint total = sdfScanShared(thread);
    if (!builds) return;
    for (uint e = 0u; e < SDF_SCAN_EACH; e++)
    {
        uint k = thread + e * SDF_SCAN_THREADS;
        uint c = first + k;
        if (c < sdfCells()) gridScratch[sdfStartAt(c)] = s_scan[k];
    }
    if (thread == 0u) gridScratch[sdfBlockAt(group.x)] = total;
}

// The block sums, one block of up to 1024 of them: a grid holds at most 2^20 cells.
[shader("compute")]
[numthreads(256, 1, 1)]
void scanBlocks(uint3 local : SV_GroupThreadID)
{
    bool builds = sdfBuilds();
    uint thread = local.x;
    uint blocks = (sdfCells() + SDF_SCAN_BLOCK - 1u) / SDF_SCAN_BLOCK;
    for (uint e = 0u; e < SDF_SCAN_EACH; e++)
    {
        uint k = thread + e * SDF_SCAN_THREADS;
        s_scan[k] = builds && k < blocks ? gridScratch[sdfBlockAt(k)] : 0u;
    }
    sdfScanShared(thread);
    if (!builds) return;
    for (uint e = 0u; e < SDF_SCAN_EACH; e++)
    {
        uint k = thread + e * SDF_SCAN_THREADS;
        if (k < blocks) gridScratch[sdfBlockAt(k)] = s_scan[k];
    }
}

[shader("compute")]
[numthreads(256, 1, 1)]
void scanAdd(uint3 id : SV_DispatchThreadID)
{
    if (!sdfBuilds()) return;
    uint c = id.x;
    if (c >= sdfCells()) return;
    gridScratch[sdfStartAt(c)] += gridScratch[sdfBlockAt(c / SDF_SCAN_BLOCK)] + gridBuild.poolStart;
}

[shader("compute")]
[numthreads(256, 1, 1)]
void scatterItems(uint3 id : SV_DispatchThreadID)
{
    if (!sdfBuilds()) return;
    if (id.x >= gridBuild.items) return;
    SdfGridItem item = gridItems[id.x];
    int3 low;
    int3 high;
    sdfSphereCells(item.sphere, low, high);
    uint kept = gridBuild.kept;
    for (int z = low.z; z <= high.z; z++)
    for (int y = low.y; y <= high.y; y++)
    for (int x = low.x; x <= high.x; x++)
    {
        if (!sdfSphereReaches(item.sphere, int3(x, y, z))) continue;
        uint c = sdfCellIndex(uint3(x, y, z));
        uint slot = gridAtomics[sdfCursorAt(c)].add(1u);
        sdfListStore(gridScratch[sdfStartAt(c)] + kept + slot, item.entry);
    }
}

[shader("compute")]
[numthreads(256, 1, 1)]
void finishCells(uint3 id : SV_DispatchThreadID)
{
    if (!sdfBuilds()) return;
    uint c = id.x;
    if (c >= sdfCells()) return;
    uint record = SDF_GRID_HEADER + SDF_GRID_RECORD * c;
    uint count = gridAtomics[sdfCountAt(c)].load();
    uint kept = gridBuild.kept;
    gridScratch[sdfSlotAt(c)] = sdfSlotSize(count);
    if (count == 0u)
    {
        gridOut[record] = gridBuild.keptStart;
        gridOut[record + 1u] = kept;
        gridOut[record + 2u] = 0u;
        gridScratch[sdfDistanceA(c)] = SDF_GRID_CAP;
        return;
    }
    gridScratch[sdfDistanceA(c)] = 0u;
    uint start = gridScratch[sdfStartAt(c)];
    uint length = count + kept;
    // Insertion sort into fold order. Lists hold a few entries: sorted in a local array, one read
    // and one write of the buffer an entry; a longer list sorts where it lies.
    if (length <= SDF_SORT_LOCAL)
    {
        uint list[SDF_SORT_LOCAL];
        for (uint k = 0u; k < kept; k++) list[k] = gridOut[gridBuild.keptStart + k];
        for (uint i = kept; i < length; i++)
        {
            uint entry = sdfListLoad(start + i);
            uint j = i;
            while (j > 0u && list[j - 1u] > entry)
            {
                list[j] = list[j - 1u];
                j--;
            }
            list[j] = entry;
        }
        for (uint k = 0u; k < length; k++)
        {
            if (sdfKeepsLists()) gridLists[start + k] = list[k];
            gridOut[start + k] = list[k];
        }
    }
    else
    {
        for (uint k = 0u; k < kept; k++) sdfListStore(start + k, gridOut[gridBuild.keptStart + k]);
        for (uint i = kept; i < length; i++)
        {
            uint entry = sdfListLoad(start + i);
            uint j = i;
            while (j > 0u && sdfListLoad(start + j - 1u) > entry)
            {
                sdfListStore(start + j, sdfListLoad(start + j - 1u));
                j--;
            }
            sdfListStore(start + j, entry);
        }
        if (sdfKeepsLists())
            for (uint k = 0u; k < length; k++) gridOut[start + k] = gridLists[start + k];
    }
    gridOut[record] = start;
    gridOut[record + 1u] = length;
    gridOut[record + 2u] = gridAtomics[sdfFlagAt(c)].load();
    gridOut[record + 3u] = asuint(gridBuild.sizes.x);
}


// The least, over a window along one axis, of the larger of the offset and the last pass's distance.
uint sdfWindow(uint3 at, uint axis, bool fromB)
{
    uint3 dims = gridBuild.dims;
    int p = (int)at[axis];
    int length = (int)dims[axis];
    uint best = SDF_GRID_CAP;
    for (int q = max(0, p - (int)SDF_GRID_CLEAR_CELLS); q <= min(length - 1, p + (int)SDF_GRID_CLEAR_CELLS); q++)
    {
        uint3 other = at;
        other[axis] = (uint)q;
        uint c = sdfCellIndex(other);
        uint d = fromB ? gridScratch[sdfDistanceB(c)] : gridScratch[sdfDistanceA(c)];
        best = min(best, max((uint)abs(p - q), d));
    }
    return best;
}

uint3 sdfCellAt(uint c)
{
    uint3 dims = gridBuild.dims;
    return uint3(c % dims.x, (c / dims.x) % dims.y, c / (dims.x * dims.y));
}

// Along x: the distance to the nearest listed cell in the row within the window, as a scan of the
// row capped at SDF_GRID_CAP finds it. finishCells marks listed cells 0 and the rest the cap.
void sdfDistanceX(uint c) { gridScratch[sdfDistanceB(c)] = sdfWindow(sdfCellAt(c), 0u, false); }
void sdfDistanceY(uint c) { gridScratch[sdfDistanceA(c)] = sdfWindow(sdfCellAt(c), 1u, true); }
void sdfDistanceZ(uint c) { gridScratch[sdfDistanceB(c)] = sdfWindow(sdfCellAt(c), 2u, false); }

void sdfEmptyClearance(uint c)
{
    if (gridAtomics[sdfCountAt(c)].load() != 0u) return;
    float distance = (float)gridScratch[sdfDistanceB(c)];
    gridOut[SDF_GRID_HEADER + SDF_GRID_RECORD * c + 3u] = asuint(gridBuild.sizes.x + (distance - 1.0) * gridBuild.origin.w);
}

[shader("compute")]
[numthreads(256, 1, 1)]
void distanceX(uint3 id : SV_DispatchThreadID)
{
    if (sdfBuilds() && id.x < sdfCells()) sdfDistanceX(id.x);
}

[shader("compute")]
[numthreads(256, 1, 1)]
void distanceY(uint3 id : SV_DispatchThreadID)
{
    if (sdfBuilds() && id.x < sdfCells()) sdfDistanceY(id.x);
}

[shader("compute")]
[numthreads(256, 1, 1)]
void distanceZ(uint3 id : SV_DispatchThreadID)
{
    if (sdfBuilds() && id.x < sdfCells()) sdfDistanceZ(id.x);
}

[shader("compute")]
[numthreads(256, 1, 1)]
void emptyClearance(uint3 id : SV_DispatchThreadID)
{
    if (sdfBuilds() && id.x < sdfCells()) sdfEmptyClearance(id.x);
}

// Whether a fold whose value within the cell lies in [low, high] needs the shape, and the fold's
// interval after it; restarts when the shape is the whole fold throughout the cell. SdfGrid.Keeps.
bool sdfPruneKeeps(SdfShape shape, float3 center, float radius, inout float low, inout float high, out bool restarts, inout float atCenter)
{
    restarts = false;
    float3 q = mul(shape.worldToLocal, float4(center, 1.0)).xyz;
    float d = sdfPrimitive(shape.params.x, q, shape.size) * shape.params.w;
    float centerWeight;
    atCenter = sdfCombine(shape.params.y, atCenter, d, shape.params.z, centerWeight);
    float l = d - radius;
    float u = d + radius;
    float k = shape.params.z;
    float operation = shape.params.y;
    float weight;
    if (operation > 0.5 && operation < 1.5)
    {
        // Nothing to carve yet, or -d stays a blend radius below the fold: max(F, -d) is F.
        if (low >= SDF_FAR || -l <= low - k - SDF_PRUNE_SLACK) return false;
        float nextLow = sdfCombine(operation, low, u, k, weight);
        high = sdfCombine(operation, high, l, k, weight);
        low = nextLow;
        return true;
    }
    if (operation >= 1.5)
    {
        // Nothing to clip yet, or the cell lies a blend radius inside: max(F, d) is F.
        if (low >= SDF_FAR || u <= low - k - SDF_PRUNE_SLACK) return false;
        float nextLow = sdfCombine(operation, low, l, k, weight);
        high = sdfCombine(operation, high, u, k, weight);
        low = nextLow;
        return true;
    }
    if (high < SDF_FAR && l >= high + k + SDF_PRUNE_SLACK) return false;
    restarts = low >= SDF_FAR || u <= low - k - SDF_PRUNE_SLACK;
    float nextLow = sdfCombine(operation, low, l, k, weight);
    high = sdfCombine(operation, high, u, k, weight);
    low = nextLow;
    return true;
}

// Shortens listed cell c's list in gridOut, in place, and marks it far where it is.
void sdfPrune(uint c)
{
    uint record = SDF_GRID_HEADER + SDF_GRID_RECORD * c;
    uint start = gridOut[record];
    uint length = gridOut[record + 1u];
    float cell = gridBuild.origin.w;
    float3 center = gridBuild.origin.xyz + (float3(sdfCellAt(c)) + 0.5) * cell;
    float radius = cell * 0.8660254 * 1.0001 + 1e-5;
    float low = SDF_FAR;
    float high = SDF_FAR;
    // The whole list's fold at the center: a shape pruned changes it nowhere in the cell.
    float atCenter = SDF_FAR;
    uint kept = 0u;
    uint n = 0u;
    while (n < length)
    {
        uint entry = gridOut[start + n];
        bool restarts;
        if (entry < SDF_GRID_INSTANCE_BIT)
        {
            n++;
            if (sdfPruneKeeps(sdfShapes[entry], center, radius, low, high, restarts, atCenter))
            {
                if (restarts) kept = 0u;
                gridOut[start + kept] = entry;
                kept++;
            }
            continue;
        }

        // A run: one instance's shapes, folded in its space and unioned hard after the rest.
        uint instance = (entry - SDF_GRID_INSTANCE_BIT) >> SDF_GRID_INSTANCE_SHAPE_BITS;
        SdfGridInstance placed = gridInstances[instance];
        uint first = (uint)placed.group.x;
        float scale = placed.group.z;
        float3 local = mul(placed.worldToLocal, float4(center, 1.0)).xyz;
        float localRadius = radius / scale;
        float runLow = SDF_FAR;
        float runHigh = SDF_FAR;
        float runAtCenter = SDF_FAR;
        uint runStart = kept;
        for (; n < length; n++)
        {
            uint member = gridOut[start + n];
            if (member < SDF_GRID_INSTANCE_BIT || ((member - SDF_GRID_INSTANCE_BIT) >> SDF_GRID_INSTANCE_SHAPE_BITS) != instance) break;
            SdfShape shape = gridGroupShapes[first + (member & ((1u << SDF_GRID_INSTANCE_SHAPE_BITS) - 1u))];
            if (sdfPruneKeeps(shape, local, localRadius, runLow, runHigh, restarts, runAtCenter))
            {
                if (restarts) kept = runStart;
                gridOut[start + kept] = member;
                kept++;
            }
        }
        if (runAtCenter < SDF_FAR) atCenter = min(atCenter, runAtCenter * scale);
        if (kept == runStart || runLow >= SDF_FAR)
        {
            kept = runStart;
            continue;
        }
        float worldLow = runLow * scale;
        float worldHigh = runHigh * scale;
        if (high < SDF_FAR && worldLow >= high + SDF_PRUNE_SLACK)
        {
            kept = runStart;
            continue;
        }
        if (low < SDF_FAR && worldHigh <= low - SDF_PRUNE_SLACK && runStart > 0u)
        {
            for (uint k = runStart; k < kept; k++) gridOut[start + k - runStart] = gridOut[start + k];
            kept -= runStart;
        }
        low = min(low, worldLow);
        high = min(high, worldHigh);
    }
    gridOut[record + 1u] = kept;
    // Far field (Barbier et al. 2025, C = 2): outside every listed shape and more than 2R from their
    // surface at the center, they all lie at least atCenter - R from any point of the cell. The cell
    // answers that for them instead of folding them; its clearance stays the guard.
    if (atCenter < SDF_FAR && atCenter > 2.0 * radius)
    {
        gridOut[record + 2u] |= 2u;
        gridOut[record + 3u] = asuint(atCenter - radius);
    }
}

[shader("compute")]
[numthreads(256, 1, 1)]
void pruneCells(uint3 id : SV_DispatchThreadID)
{
    if (!sdfBuilds()) return;
    uint c = id.x;
    if (c >= sdfCells()) return;
    if (gridAtomics[sdfCountAt(c)].load() == 0u) return;
    sdfPrune(c);
}

// A patch's data in gridScratch: moved item j, the cells it reaches (listed once each), and the
// entries staged for them.
uint sdfMoveAt(uint j) { return gridBuild.movesAt + SDF_MOVE_UINTS * j; }
uint sdfReachedAt(uint r) { return gridBuild.reachedAt + r; }
uint sdfStagedAt(uint s) { return gridBuild.stagedAt + s; }

float4 sdfMoveSphere(uint j, uint which)
{
    uint at = sdfMoveAt(j) + 4u * which;
    return asfloat(uint4(gridScratch[at], gridScratch[at + 1u], gridScratch[at + 2u], gridScratch[at + 3u]));
}

// Where an entry's stamp sits: a scene shape's, or its instance's.
uint sdfStampAt(uint entry)
{
    return gridBuild.stampsAt + (entry < SDF_GRID_INSTANCE_BIT
        ? entry
        : gridBuild.sceneShapes + ((entry - SDF_GRID_INSTANCE_BIT) >> SDF_GRID_INSTANCE_SHAPE_BITS));
}

bool sdfMovedNow(uint entry) { return gridScratch[sdfStampAt(entry)] == gridBuild.stamp; }

void sdfFlagOverflow() { gridAtomics[sdfGlobalAt(SDF_GLOBAL_OVERFLOW)].store(1u); }

[shader("compute")]
[numthreads(1, 1, 1)]
void patchBegin()
{
    gridAtomics[sdfGlobalAt(SDF_GLOBAL_REACHED)].store(0u);
    gridAtomics[sdfGlobalAt(SDF_GLOBAL_STAGED)].store(0u);
    gridAtomics[sdfGlobalAt(SDF_GLOBAL_OVERFLOW)].store(0u);
    gridAtomics[sdfGlobalAt(SDF_GLOBAL_FLIPPED)].store(0u);
}

[shader("compute")]
[numthreads(64, 1, 1)]
void patchMove(uint3 id : SV_DispatchThreadID)
{
    uint j = id.x;
    if (j >= gridBuild.moves) return;
    uint at = sdfMoveAt(j);
    uint index = gridScratch[at + 8u];
    uint entry = gridScratch[at + 9u];
    float4 before = gridItems[index].sphere;
    gridScratch[at + 4u] = asuint(before.x);
    gridScratch[at + 5u] = asuint(before.y);
    gridScratch[at + 6u] = asuint(before.z);
    gridScratch[at + 7u] = asuint(before.w);
    SdfGridItem item;
    if (entry < SDF_GRID_INSTANCE_BIT)
    {
        item.sphere = sdfMoveSphere(j, 0u);
        item.entry = entry;
        item.blends = gridScratch[at + 10u];
        item.pad0 = 0u;
        item.pad1 = 0u;
    }
    else
    {
        item = sdfPlaceShape((entry - SDF_GRID_INSTANCE_BIT) >> SDF_GRID_INSTANCE_SHAPE_BITS, entry & ((1u << SDF_GRID_INSTANCE_SHAPE_BITS) - 1u));
        gridScratch[at] = asuint(item.sphere.x);
        gridScratch[at + 1u] = asuint(item.sphere.y);
        gridScratch[at + 2u] = asuint(item.sphere.z);
        gridScratch[at + 3u] = asuint(item.sphere.w);
    }
    gridItems[index] = item;
    gridScratch[sdfStampAt(entry)] = gridBuild.stamp;
}

// Lists cell c among the cells the patch reaches, the first time a moved item reaches it, and zeroes
// its counters for the passes that follow.
void sdfReach(uint c)
{
    if (gridAtomics[sdfMarkAt(c)].exchange(gridBuild.stamp) == gridBuild.stamp) return;
    gridAtomics[sdfCursorAt(c)].store(0u);
    gridAtomics[sdfFlagAt(c)].store(0u);
    uint r = gridAtomics[sdfGlobalAt(SDF_GLOBAL_REACHED)].add(1u);
    if (r < gridBuild.reachBound) gridScratch[sdfReachedAt(r)] = c;
    else sdfFlagOverflow();
}

// The patch's passes over the moved items' cells run a group of SDF_PATCH_GROUP threads an item,
// which share its box of cells: a few hundred items each looping over their boxes alone left most of
// the GPU idle.
static const uint SDF_PATCH_GROUP = 64u;
// Groups a dispatch has at most along x; past it a group takes every this-many-th item.
static const uint SDF_MOST_GROUPS = 65535u;

// The n-th cell of a sphere's box, and whether the sphere reaches it; false past the box.
bool sdfBoxCell(float4 sphere, uint n, out uint c)
{
    c = 0u;
    int3 low;
    int3 high;
    sdfSphereCells(sphere, low, high);
    if (any(high < low)) return false;
    uint3 size = uint3(high - low + 1);
    if (n >= size.x * size.y * size.z) return false;
    int3 at = low + int3(uint3(n % size.x, (n / size.x) % size.y, n / (size.x * size.y)));
    if (!sdfSphereReaches(sphere, at)) return false;
    c = sdfCellIndex(uint3(at));
    return true;
}

uint sdfBoxCells(float4 sphere)
{
    int3 low;
    int3 high;
    sdfSphereCells(sphere, low, high);
    if (any(high < low)) return 0u;
    uint3 size = uint3(high - low + 1);
    return size.x * size.y * size.z;
}

[shader("compute")]
[numthreads(SDF_PATCH_GROUP, 1, 1)]
void patchMark(uint3 group : SV_GroupID, uint3 local : SV_GroupThreadID)
{
    for (uint j = group.x; j < gridBuild.moves; j += SDF_MOST_GROUPS)
    for (uint which = 0u; which < 2u; which++)
    {
        float4 sphere = sdfMoveSphere(j, which);
        uint cells = sdfBoxCells(sphere);
        for (uint n = local.x; n < cells; n += SDF_PATCH_GROUP)
        {
            uint c;
            if (sdfBoxCell(sphere, n, c)) sdfReach(c);
        }
    }
}

[shader("compute")]
[numthreads(SDF_PATCH_GROUP, 1, 1)]
void patchCount(uint3 group : SV_GroupID, uint3 local : SV_GroupThreadID)
{
    for (uint j = group.x; j < gridBuild.moves; j += SDF_MOST_GROUPS)
    {
        float4 sphere = sdfMoveSphere(j, 0u);
        uint cells = sdfBoxCells(sphere);
        for (uint n = local.x; n < cells; n += SDF_PATCH_GROUP)
        {
            uint c;
            if (sdfBoxCell(sphere, n, c)) gridAtomics[sdfCursorAt(c)].add(1u);
        }
    }
}

uint sdfReachedCount() { return min(gridAtomics[sdfGlobalAt(SDF_GLOBAL_REACHED)].load(), gridBuild.reachBound); }

// Each reached cell: its items after the patch (those of its whole list no moved item is, and the
// moved ones that reach it now), into distance A, which the patch's distance passes find again; its
// slot, kept where the list still fits and taken from the arena where it does not; and where its new
// entries are staged, into distance B.
[shader("compute")]
[numthreads(64, 1, 1)]
void patchAlloc(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= sdfReachedCount()) return;
    uint c = gridScratch[sdfReachedAt(id.x)];
    uint kept = gridBuild.kept;
    uint before = gridAtomics[sdfCountAt(c)].load();
    uint stays = 0u;
    if (before > 0u)
    {
        uint start = gridScratch[sdfStartAt(c)];
        for (uint n = 0u; n < before + kept; n++)
            if (!sdfMovedNow(gridLists[start + n])) stays++;
        // The kept shapes never move in a patch.
        stays -= kept;
    }
    uint gained = gridAtomics[sdfCursorAt(c)].load();
    uint after = stays + gained;
    gridScratch[sdfDistanceA(c)] = after;
    if ((before == 0u) != (after == 0u)) gridAtomics[sdfGlobalAt(SDF_GLOBAL_FLIPPED)].store(1u);
    uint staged = gridAtomics[sdfGlobalAt(SDF_GLOBAL_STAGED)].add(gained);
    gridScratch[sdfDistanceB(c)] = staged;
    if (staged + gained > gridBuild.stageBound)
    {
        sdfFlagOverflow();
        return;
    }
    if (after + kept > gridScratch[sdfSlotAt(c)] && after > 0u)
    {
        uint size = after + kept + gridBuild.slack;
        uint at = gridAtomics[sdfGlobalAt(SDF_GLOBAL_ARENA)].add(size);
        if (at + size > gridBuild.arenaEnd)
        {
            sdfFlagOverflow();
            return;
        }
        // Where the cell's list lay stays in its record (gridOut) for patchFinish to read.
        gridScratch[sdfStartAt(c)] = at;
        gridScratch[sdfSlotAt(c)] = size;
    }
}

[shader("compute")]
[numthreads(SDF_PATCH_GROUP, 1, 1)]
void patchScatter(uint3 group : SV_GroupID, uint3 local : SV_GroupThreadID)
{
    // Past the staging room or the arena, nothing more is written: the build's passes follow.
    if (gridAtomics[sdfGlobalAt(SDF_GLOBAL_OVERFLOW)].load() != 0u) return;
    for (uint j = group.x; j < gridBuild.moves; j += SDF_MOST_GROUPS)
    {
        float4 sphere = sdfMoveSphere(j, 0u);
        uint entry = gridScratch[sdfMoveAt(j) + 9u];
        uint cells = sdfBoxCells(sphere);
        for (uint n = local.x; n < cells; n += SDF_PATCH_GROUP)
        {
            uint c;
            if (!sdfBoxCell(sphere, n, c)) continue;
            uint slot = gridAtomics[sdfFlagAt(c)].add(1u);
            gridScratch[sdfStagedAt(gridScratch[sdfDistanceB(c)] + slot)] = entry;
        }
    }
}

// Whether a scene shape is an item, binned by its bounds, rather than one every list keeps: SdfGrid.Collect.
bool sdfIsItem(uint entry) { return !(sdfShapes[entry].cull.y >= 0.5 || !(sdfShapes[entry].bounds.w < 1e29)); }

[shader("compute")]
[numthreads(64, 1, 1)]
void patchFinish(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= sdfReachedCount()) return;
    if (gridAtomics[sdfGlobalAt(SDF_GLOBAL_OVERFLOW)].load() != 0u) return;
    uint c = gridScratch[sdfReachedAt(id.x)];
    uint record = SDF_GRID_HEADER + SDF_GRID_RECORD * c;
    uint kept = gridBuild.kept;
    uint before = gridAtomics[sdfCountAt(c)].load();
    uint after = gridScratch[sdfDistanceA(c)];
    gridAtomics[sdfCountAt(c)].store(after);
    if (after == 0u)
    {
        gridOut[record] = gridBuild.keptStart;
        gridOut[record + 1u] = kept;
        gridOut[record + 2u] = 0u;
        return;
    }

    // What stays of the whole list, in order, at the cell's slot: where it lay, kept in front of
    // where it is read, or in the arena; then the new entries, each sorted into place.
    uint start = gridScratch[sdfStartAt(c)];
    uint length = 0u;
    if (before == 0u)
    {
        for (uint k = 0u; k < kept; k++) gridLists[start + k] = gridOut[gridBuild.keptStart + k];
        length = kept;
    }
    else
    {
        uint from = gridOut[record];
        for (uint n = 0u; n < before + kept; n++)
        {
            uint entry = gridLists[from + n];
            if (sdfMovedNow(entry)) continue;
            gridLists[start + length] = entry;
            length++;
        }
    }
    uint staged = gridScratch[sdfDistanceB(c)];
    uint gained = gridAtomics[sdfFlagAt(c)].load();
    if (gained <= SDF_SORT_LOCAL)
    {
        // The new entries sorted in a local array, then merged in from the back, where the slot's
        // room lies: each write lands past every entry still to be read.
        uint news[SDF_SORT_LOCAL];
        for (uint g = 0u; g < gained; g++)
        {
            uint entry = gridScratch[sdfStagedAt(staged + g)];
            uint j = g;
            while (j > 0u && news[j - 1u] > entry)
            {
                news[j] = news[j - 1u];
                j--;
            }
            news[j] = entry;
        }
        int read = (int)length - 1;
        int g = (int)gained - 1;
        uint write = length + gained;
        while (g >= 0)
        {
            write--;
            if (read >= 0 && gridLists[start + (uint)read] > news[g])
            {
                gridLists[start + write] = gridLists[start + (uint)read];
                read--;
            }
            else
            {
                gridLists[start + write] = news[g];
                g--;
            }
        }
        length += gained;
    }
    else
    {
        for (uint g = 0u; g < gained; g++)
        {
            uint entry = gridScratch[sdfStagedAt(staged + g)];
            uint j = length;
            while (j > 0u && gridLists[start + j - 1u] > entry)
            {
                gridLists[start + j] = gridLists[start + j - 1u];
                j--;
            }
            gridLists[start + j] = entry;
            length++;
        }
    }

    uint blends = 0u;
    for (uint n = 0u; n < length; n++)
    {
        uint entry = gridLists[start + n];
        gridOut[start + n] = entry;
        if (entry < SDF_GRID_INSTANCE_BIT && sdfIsItem(entry) && sdfShapes[entry].cull.x > 0.0) blends = 1u;
    }
    gridOut[record] = start;
    gridOut[record + 1u] = length;
    gridOut[record + 2u] = blends;
    gridOut[record + 3u] = asuint(gridBuild.sizes.x);
    sdfPrune(c);
}

[shader("compute")]
[numthreads(256, 1, 1)]
void patchListed(uint3 id : SV_DispatchThreadID)
{
    uint c = id.x;
    if (c >= sdfCells() || !sdfPatchFlipped()) return;
    gridScratch[sdfDistanceA(c)] = gridAtomics[sdfCountAt(c)].load() > 0u ? 0u : SDF_GRID_CAP;
}

[shader("compute")]
[numthreads(256, 1, 1)]
void patchDistanceX(uint3 id : SV_DispatchThreadID)
{
    if (id.x < sdfCells() && sdfPatchFlipped()) sdfDistanceX(id.x);
}

[shader("compute")]
[numthreads(256, 1, 1)]
void patchDistanceY(uint3 id : SV_DispatchThreadID)
{
    if (id.x < sdfCells() && sdfPatchFlipped()) sdfDistanceY(id.x);
}

[shader("compute")]
[numthreads(256, 1, 1)]
void patchDistanceZ(uint3 id : SV_DispatchThreadID)
{
    if (id.x < sdfCells() && sdfPatchFlipped()) sdfDistanceZ(id.x);
}

[shader("compute")]
[numthreads(256, 1, 1)]
void patchClearance(uint3 id : SV_DispatchThreadID)
{
    if (id.x < sdfCells() && sdfPatchFlipped()) sdfEmptyClearance(id.x);
}
