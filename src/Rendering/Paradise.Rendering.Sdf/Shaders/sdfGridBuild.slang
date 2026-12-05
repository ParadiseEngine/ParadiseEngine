// Builds the grid of shape lists (Common/sdfField.slang's sdfGrid, SdfGrid.cs's layout) on the GPU,
// for scenes that change from frame to frame. The CPU chooses the grid (origin, cell, guard, dims),
// writes the header and the kept list, and uploads the bounded items: each one's grown sphere, its
// list entry and whether it blends. The passes below write every cell's record and list:
//
//   placeInstances each instance writes its group's shapes, placed, into the items after the scene's
//   clearCells    zero each cell's count, scatter cursor and blend flag
//   countItems    each item counts the cells its grown sphere comes within the guard of
//   scanLocal     each cell's list length (its items and the kept shapes, if it has items), summed
//   scanBlocks      to where its list starts, in blocks of 1024 cells and then over the blocks
//   scanAdd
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
// Every entry point shares one layout, so one bind group serves the whole build.

#define SDF_SHAPES_BINDING 5
#include "Common/sdfShapes.slang"

static const uint SDF_GRID_HEADER = 16u;
static const uint SDF_GRID_RECORD = 4u;
static const uint SDF_GRID_CLEAR_CELLS = 15u;
static const uint SDF_GRID_CAP = SDF_GRID_CLEAR_CELLS + 1u;
static const uint SDF_SCAN_BLOCK = 1024u;
static const uint SDF_SORT_LOCAL = 64u;

struct SdfGridBuildParams
{
    uint4 dims;    // xyz cells along each axis, w cells in all
    float4 origin; // xyz the grid's corner, w the cell size
    float4 sizes;  // x the guard
    uint4 counts;  // x items, y kept shapes, z where the kept list starts, w where the lists start
    uint4 placing; // x instances, y the scene's items (the instances' follow), z where each instance's first item sits in gridScratch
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
// Per cell, in thirds: counts, scatter cursors, blend flags.
[[vk::binding(3, 0)]] RWStructuredBuffer<Atomic<uint>> gridAtomics;
// Per cell: where its list starts; then the distance passes' two cell arrays; then the block sums.
[[vk::binding(4, 0)]] RWStructuredBuffer<uint> gridScratch;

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

uint sdfCells() { return gridBuild.dims.w; }
uint sdfCountAt(uint c) { return c; }
uint sdfCursorAt(uint c) { return sdfCells() + c; }
uint sdfFlagAt(uint c) { return 2u * sdfCells() + c; }
uint sdfStartAt(uint c) { return c; }
uint sdfDistanceA(uint c) { return sdfCells() + c; }
uint sdfDistanceB(uint c) { return 2u * sdfCells() + c; }
uint sdfBlockAt(uint b) { return 3u * sdfCells() + b; }

uint sdfCellIndex(uint3 at) { return at.x + gridBuild.dims.x * (at.y + gridBuild.dims.y * at.z); }

// The cells an item's grown sphere comes within the guard of, as SdfGrid.Visit finds them: the
// box of cells around it, each kept where its nearest point lies within the reach.
void sdfItemCells(SdfGridItem item, out int3 low, out int3 high)
{
    float3 origin = gridBuild.origin.xyz;
    float cell = gridBuild.origin.w;
    float reach = item.sphere.w + gridBuild.sizes.x;
    float3 lo = max((item.sphere.xyz - reach - origin) / cell, float3(0.0, 0.0, 0.0));
    float3 hi = (item.sphere.xyz + reach - origin) / cell;
    low = int3(lo);
    high = min(int3(hi), int3(gridBuild.dims.xyz) - 1);
}

bool sdfItemReaches(SdfGridItem item, int3 at)
{
    float3 origin = gridBuild.origin.xyz;
    float cell = gridBuild.origin.w;
    float reach = item.sphere.w + gridBuild.sizes.x;
    float3 boxMin = origin + float3(at) * cell;
    float3 nearest = clamp(item.sphere.xyz, boxMin, boxMin + cell);
    float3 away = nearest - item.sphere.xyz;
    return dot(away, away) <= reach * reach;
}

// An instance's shapes, placed as SdfSceneData places them for the CPU build: each one's bounds and
// blend margin carried into the world and scaled, or the instance's whole sphere for a group with an
// intersection. worldToLocal is a similarity: its linear part times the scale squared, transposed,
// undoes it.
[shader("compute")]
[numthreads(64, 1, 1)]
void placeInstances(uint3 id : SV_DispatchThreadID)
{
    uint k = id.x;
    if (k >= gridBuild.placing.x) return;
    SdfGridInstance placed = gridInstances[k];
    uint first = gridBuild.placing.y + gridScratch[gridBuild.placing.z + k];
    uint groupFirst = (uint)placed.group.x;
    uint count = (uint)placed.group.y;
    float scale = placed.group.z;
    bool whole = placed.group.w > 0.5;
    float4x4 m = placed.worldToLocal;
    float3x3 linear = (float3x3)m;
    float3 offset = float3(m[0][3], m[1][3], m[2][3]);
    for (uint s = 0u; s < count; s++)
    {
        SdfShape shape = gridGroupShapes[groupFirst + s];
        SdfGridItem item;
        item.sphere = whole
            ? placed.bounds
            : float4(scale * scale * mul(transpose(linear), shape.bounds.xyz - offset), (shape.bounds.w + shape.cull.x) * scale * 1.001 + 1e-4);
        item.entry = SDF_GRID_INSTANCE_BIT | (k << SDF_GRID_INSTANCE_SHAPE_BITS) | s;
        item.blends = 0u;
        item.pad0 = 0u;
        item.pad1 = 0u;
        gridItems[first + s] = item;
    }
}

[shader("compute")]
[numthreads(256, 1, 1)]
void clearCells(uint3 id : SV_DispatchThreadID)
{
    uint c = id.x;
    if (c >= sdfCells()) return;
    gridAtomics[sdfCountAt(c)].store(0u);
    gridAtomics[sdfCursorAt(c)].store(0u);
    gridAtomics[sdfFlagAt(c)].store(0u);
}

[shader("compute")]
[numthreads(256, 1, 1)]
void countItems(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= gridBuild.counts.x) return;
    SdfGridItem item = gridItems[id.x];
    int3 low;
    int3 high;
    sdfItemCells(item, low, high);
    for (int z = low.z; z <= high.z; z++)
    for (int y = low.y; y <= high.y; y++)
    for (int x = low.x; x <= high.x; x++)
    {
        if (!sdfItemReaches(item, int3(x, y, z))) continue;
        uint c = sdfCellIndex(uint3(x, y, z));
        gridAtomics[sdfCountAt(c)].add(1u);
        if (item.blends != 0u) gridAtomics[sdfFlagAt(c)].max(1u);
    }
}

groupshared uint s_scan[SDF_SCAN_BLOCK];

// An exclusive sum over s_scan's 1024 values, by 256 threads; returns the block's total.
uint sdfScanShared(uint thread)
{
    // Up-sweep, then down-sweep (Blelloch).
    uint offset = 1u;
    for (uint d = SDF_SCAN_BLOCK >> 1; d > 0u; d >>= 1)
    {
        GroupMemoryBarrierWithGroupSync();
        for (uint k = thread; k < d; k += 256u)
        {
            uint a = offset * (2u * k + 1u) - 1u;
            uint b = offset * (2u * k + 2u) - 1u;
            s_scan[b] += s_scan[a];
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
        for (uint k = thread; k < d; k += 256u)
        {
            uint a = offset * (2u * k + 1u) - 1u;
            uint b = offset * (2u * k + 2u) - 1u;
            uint t = s_scan[a];
            s_scan[a] = s_scan[b];
            s_scan[b] += t;
        }
    }
    GroupMemoryBarrierWithGroupSync();
    return total;
}

[shader("compute")]
[numthreads(256, 1, 1)]
void scanLocal(uint3 group : SV_GroupID, uint3 local : SV_GroupThreadID)
{
    uint thread = local.x;
    uint first = group.x * SDF_SCAN_BLOCK;
    for (uint k = thread; k < SDF_SCAN_BLOCK; k += 256u)
    {
        uint c = first + k;
        uint count = c < sdfCells() ? gridAtomics[sdfCountAt(c)].load() : 0u;
        s_scan[k] = count > 0u ? count + gridBuild.counts.y : 0u;
    }
    uint total = sdfScanShared(thread);
    for (uint k = thread; k < SDF_SCAN_BLOCK; k += 256u)
    {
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
    uint thread = local.x;
    uint blocks = (sdfCells() + SDF_SCAN_BLOCK - 1u) / SDF_SCAN_BLOCK;
    for (uint k = thread; k < SDF_SCAN_BLOCK; k += 256u)
        s_scan[k] = k < blocks ? gridScratch[sdfBlockAt(k)] : 0u;
    sdfScanShared(thread);
    for (uint k = thread; k < blocks; k += 256u)
        gridScratch[sdfBlockAt(k)] = s_scan[k];
}

[shader("compute")]
[numthreads(256, 1, 1)]
void scanAdd(uint3 id : SV_DispatchThreadID)
{
    uint c = id.x;
    if (c >= sdfCells()) return;
    gridScratch[sdfStartAt(c)] += gridScratch[sdfBlockAt(c / SDF_SCAN_BLOCK)] + gridBuild.counts.w;
}

[shader("compute")]
[numthreads(256, 1, 1)]
void scatterItems(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= gridBuild.counts.x) return;
    SdfGridItem item = gridItems[id.x];
    int3 low;
    int3 high;
    sdfItemCells(item, low, high);
    uint kept = gridBuild.counts.y;
    for (int z = low.z; z <= high.z; z++)
    for (int y = low.y; y <= high.y; y++)
    for (int x = low.x; x <= high.x; x++)
    {
        if (!sdfItemReaches(item, int3(x, y, z))) continue;
        uint c = sdfCellIndex(uint3(x, y, z));
        uint slot = gridAtomics[sdfCursorAt(c)].add(1u);
        gridOut[gridScratch[sdfStartAt(c)] + kept + slot] = item.entry;
    }
}

[shader("compute")]
[numthreads(256, 1, 1)]
void finishCells(uint3 id : SV_DispatchThreadID)
{
    uint c = id.x;
    if (c >= sdfCells()) return;
    uint record = SDF_GRID_HEADER + SDF_GRID_RECORD * c;
    uint count = gridAtomics[sdfCountAt(c)].load();
    uint kept = gridBuild.counts.y;
    if (count == 0u)
    {
        gridOut[record] = gridBuild.counts.z;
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
        for (uint k = 0u; k < kept; k++) list[k] = gridOut[gridBuild.counts.z + k];
        for (uint i = kept; i < length; i++)
        {
            uint entry = gridOut[start + i];
            uint j = i;
            while (j > 0u && list[j - 1u] > entry)
            {
                list[j] = list[j - 1u];
                j--;
            }
            list[j] = entry;
        }
        for (uint k = 0u; k < length; k++) gridOut[start + k] = list[k];
    }
    else
    {
        for (uint k = 0u; k < kept; k++) gridOut[start + k] = gridOut[gridBuild.counts.z + k];
        for (uint i = kept; i < length; i++)
        {
            uint entry = gridOut[start + i];
            uint j = i;
            while (j > 0u && gridOut[start + j - 1u] > entry)
            {
                gridOut[start + j] = gridOut[start + j - 1u];
                j--;
            }
            gridOut[start + j] = entry;
        }
    }
    gridOut[record] = start;
    gridOut[record + 1u] = length;
    gridOut[record + 2u] = gridAtomics[sdfFlagAt(c)].load();
    gridOut[record + 3u] = asuint(gridBuild.sizes.x);
}


// The least, over a window along one axis, of the larger of the offset and the last pass's distance.
uint sdfWindow(uint3 at, uint axis, bool fromB)
{
    uint3 dims = gridBuild.dims.xyz;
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
    uint3 dims = gridBuild.dims.xyz;
    return uint3(c % dims.x, (c / dims.x) % dims.y, c / (dims.x * dims.y));
}

// Along x: the distance to the nearest listed cell in the row within the window, as a scan of the
// row capped at SDF_GRID_CAP finds it. finishCells marks listed cells 0 and the rest the cap.
[shader("compute")]
[numthreads(256, 1, 1)]
void distanceX(uint3 id : SV_DispatchThreadID)
{
    uint c = id.x;
    if (c >= sdfCells()) return;
    gridScratch[sdfDistanceB(c)] = sdfWindow(sdfCellAt(c), 0u, false);
}

[shader("compute")]
[numthreads(256, 1, 1)]
void distanceY(uint3 id : SV_DispatchThreadID)
{
    uint c = id.x;
    if (c >= sdfCells()) return;
    gridScratch[sdfDistanceA(c)] = sdfWindow(sdfCellAt(c), 1u, true);
}

[shader("compute")]
[numthreads(256, 1, 1)]
void distanceZ(uint3 id : SV_DispatchThreadID)
{
    uint c = id.x;
    if (c >= sdfCells()) return;
    gridScratch[sdfDistanceB(c)] = sdfWindow(sdfCellAt(c), 2u, false);
}

[shader("compute")]
[numthreads(256, 1, 1)]
void emptyClearance(uint3 id : SV_DispatchThreadID)
{
    uint c = id.x;
    if (c >= sdfCells()) return;
    if (gridAtomics[sdfCountAt(c)].load() != 0u) return;
    float distance = (float)gridScratch[sdfDistanceB(c)];
    gridOut[SDF_GRID_HEADER + SDF_GRID_RECORD * c + 3u] = asuint(gridBuild.sizes.x + (distance - 1.0) * gridBuild.origin.w);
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

[shader("compute")]
[numthreads(256, 1, 1)]
void pruneCells(uint3 id : SV_DispatchThreadID)
{
    uint c = id.x;
    if (c >= sdfCells()) return;
    if (gridAtomics[sdfCountAt(c)].load() == 0u) return;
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
