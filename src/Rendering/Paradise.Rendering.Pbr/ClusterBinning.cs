using System.Numerics;

namespace Paradise.Rendering.Pbr;

/// <summary>The froxel grid one frame is binned against: everything the assignment depends on
/// besides the lights themselves.</summary>
internal readonly record struct ClusterGrid(
    ViewDepthMapping Mapping, uint Width, uint Height, int TilesX, int TilesY, float Near, float Far)
{
    public int FroxelCount => TilesX * TilesY * ClusterBinning.ZSlices;

    /// <summary>The grid covering a frame of this size under this projection.</summary>
    public static ClusterGrid For(in Matrix4x4 projection, uint width, uint height, float near, float far)
    {
        if (!ViewDepthMapping.TryCreate(projection, out var mapping, out _, out _))
            throw new ArgumentException("Require a supported projection with a finite positive depth range.", nameof(projection));
        return new ClusterGrid(
            mapping, Math.Max(1, width), Math.Max(1, height),
            ClusterBinning.TilesFor(width), ClusterBinning.TilesFor(height), near, far);
    }
}

/// <summary>Provides the CPU reference for lightCull.slang bounds and sphere tests.</summary>
/// <remarks>Used by tests against the shader and a brute-force oracle; production binning runs on
/// the GPU.</remarks>
internal static class ClusterBinning
{
    /// <summary>Froxel tile edge in pixels, shared with the uploaded GPU grid parameters.</summary>
    public const int TileSize = 32;

    /// <summary>Logarithmic depth slices per froxel column.</summary>
    public const int ZSlices = 32;

    /// <summary>The range binning gives a directional light, around the camera: beyond every froxel, so every list
    /// holds it, and small enough that its square, and the compute pass's 1.0001 times that, stay finite in 32 bits,
    /// which a shader compiler that assumes finite arithmetic needs.</summary>
    public const float UnboundedRange = 1e18f;

    public static int TilesFor(uint pixels) => (int)Math.Max(1u, (pixels + TileSize - 1) / TileSize);

    /// <summary>The <see cref="ZSlices"/> + 1 slice boundaries, as positive view distances:
    /// <c>near·(far/near)^(k/N)</c>, the inverse of <see cref="SliceOf"/>.
    ///
    /// <para>These are computed once and uploaded rather than derived in the shader, because
    /// WGSL's <c>pow</c> and <c>MathF.Pow</c> agree only to a few ULP and a light sitting on a
    /// boundary would then land in different froxels on the two sides.</para></summary>
    public static void FillSliceDepths(float near, float far, Span<float> depths)
    {
        var ratio = far / near;
        for (var k = 0; k <= ZSlices; k++)
        {
            depths[k] = near * MathF.Pow(ratio, k / (float)ZSlices);
        }
    }

    /// <summary>Which slice a view depth falls in — the mapping lighting.slang performs per
    /// fragment to find its froxel. Paired with <see cref="FillSliceDepths"/>; a test pins the
    /// round trip.</summary>
    public static int SliceOf(float viewZ, float near, float far) =>
        Math.Clamp(
            (int)(MathF.Log(Math.Max(viewZ, near) / near) / MathF.Log(far / near) * ZSlices),
            0, ZSlices - 1);

    private static Vector2 NdcCorner(in ClusterGrid grid, float pixelX, float pixelY)
    {
        var ndcX = pixelX / grid.Width * 2f - 1f;
        var ndcY = 1f - pixelY / grid.Height * 2f;
        return new Vector2(ndcX, ndcY);
    }

    /// <summary>The view-space bounding box of one froxel. Conservative: the box around the
    /// froxel's frustum, never smaller than it.</summary>
    public static void FroxelBounds(
        in ClusterGrid grid, ReadOnlySpan<float> sliceDepths, int tileX, int tileY, int slice,
        out Vector3 min, out Vector3 max) =>
        TileBounds(grid, tileX, tileY, sliceDepths[slice], sliceDepths[slice + 1], out min, out max);

    /// <summary>The view-space bounding box of one tile between two view depths: a froxel's between its slice's, a
    /// tile column's between the depths a box spans.</summary>
    public static void TileBounds(
        in ClusterGrid grid, int tileX, int tileY, float near, float far, out Vector3 min, out Vector3 max)
    {
        var x0 = tileX * (float)TileSize;
        var y0 = tileY * (float)TileSize;
        var x1 = MathF.Min(x0 + TileSize, grid.Width);
        var y1 = MathF.Min(y0 + TileSize, grid.Height);

        var corner00 = NdcCorner(grid, x0, y0);
        var corner11 = NdcCorner(grid, x1, y1);
        var mapping = grid.Mapping;

        // Validated projections have no XY mixing, so these diagonals contain every axis extremum.
        var near00 = mapping.AtDepth(corner00, near);
        var near11 = mapping.AtDepth(corner11, near);
        var far00 = mapping.AtDepth(corner00, far);
        var far11 = mapping.AtDepth(corner11, far);
        min = Vector3.Min(Vector3.Min(near00, near11), Vector3.Min(far00, far11));
        max = Vector3.Max(Vector3.Max(near00, near11), Vector3.Max(far00, far11));
    }

    /// <summary>A light as binning sees it: its centre in view space and its range, with the scene slot it owns; a
    /// directional light reaches every froxel. The frame's upload and <see cref="LightGridOccupancy"/> both make it
    /// here, so they bin the same sphere.</summary>
    public static CullLightGpu CullLight(PbrLight light, in Matrix4x4 view, int slot) => new()
    {
        ViewPositionRange = light.Type == PbrLightType.Directional
            ? new Vector4(Vector3.Zero, UnboundedRange)
            : new Vector4(Vector3.Transform(light.Position, view), MathF.Max(light.Range, 0.01f)),
        Slot = (uint)slot,
    };

    /// <summary>A unit cube under <paramref name="transform"/>, which a decal and a fog volume both are (#621), as binning
    /// sees it: its centre in view space, half its view-space bounding box and the radius of its bounding sphere.</summary>
    /// <remarks>Padded by the float steps a reader's position may be off by: a fragment finds its froxel from its pixel
    /// and tests the box with its interpolated world position, which agree to a few steps of the coordinates'
    /// magnitude, and a decal's edge, unlike a light's range, can be hard. A box that is not finite reaches every
    /// froxel.</remarks>
    public static CullBoxGpu CullBox(in Matrix4x4 transform, in Matrix4x4 view, Vector3 eye, int slot)
    {
        var toView = transform * view;
        var centre = toView.Translation;
        var x = new Vector3(toView.M11, toView.M12, toView.M13) * 0.5f;
        var y = new Vector3(toView.M21, toView.M22, toView.M23) * 0.5f;
        var z = new Vector3(toView.M31, toView.M32, toView.M33) * 0.5f;
        var extent = Vector3.Abs(x) + Vector3.Abs(y) + Vector3.Abs(z);
        var radius = MathF.Sqrt(MathF.Max(
            MathF.Max((x + y + z).LengthSquared(), (x + y - z).LengthSquared()),
            MathF.Max((x - y + z).LengthSquared(), (x - y - z).LengthSquared())));
        var pad = radius * 1e-4f + (eye.Length() + centre.Length() + radius) * 1e-5f + 1e-5f;
        if (!float.IsFinite(pad) || !(radius + pad < UnboundedRange))
            return new CullBoxGpu { Extent = new Vector3(UnboundedRange), Radius = UnboundedRange, Slot = (uint)slot };
        return new CullBoxGpu { Centre = centre, Radius = radius + pad, Extent = extent + new Vector3(pad), Slot = (uint)slot };
    }

    /// <summary>Whether a box may reach bounds, by its bounding box and its bounding sphere: the test binning makes of
    /// a decal or a fog volume against a froxel.</summary>
    public static bool Reaches(in CullBoxGpu box, Vector3 min, Vector3 max)
    {
        var delta = Vector3.Abs(box.Centre - Vector3.Clamp(box.Centre, min, max));
        return delta.X <= box.Extent.X && delta.Y <= box.Extent.Y && delta.Z <= box.Extent.Z
            && Vector3.Dot(delta, delta) <= box.Radius * box.Radius;
    }

    /// <summary>Whether a box may reach a tile's column: the tile's bounds over the depths the box spans, in front of
    /// the eye. What a ray through any pixel of the tile can meet of the box lies there, whatever the camera's near
    /// and far planes.</summary>
    public static bool ReachesColumn(in ClusterGrid grid, in CullBoxGpu box, int tileX, int tileY)
    {
        var near = MathF.Max(-box.Centre.Z - box.Extent.Z, 0f);
        var far = -box.Centre.Z + box.Extent.Z;
        if (far < 0f) return false;
        TileBounds(grid, tileX, tileY, near, far, out var min, out var max);
        return Reaches(box, min, max);
    }

    /// <summary>How many of <paramref name="boxes"/> reach one froxel: the length of its set from <see cref="BinBoxes"/>.</summary>
    public static int CountBoxes(
        in ClusterGrid grid, ReadOnlySpan<float> sliceDepths, ReadOnlySpan<CullBoxGpu> boxes, int froxel)
    {
        var tileX = froxel % grid.TilesX;
        var tileY = froxel / grid.TilesX % grid.TilesY;
        var slice = froxel / (grid.TilesX * grid.TilesY);
        FroxelBounds(grid, sliceDepths, tileX, tileY, slice, out var min, out var max);
        var count = 0;
        foreach (ref readonly var box in boxes)
            if (Reaches(box, min, max)) count++;
        return count;
    }

    /// <summary>How many of <paramref name="boxes"/> reach one tile's column: the length of its set from
    /// <see cref="BinColumns"/>.</summary>
    public static int CountColumn(in ClusterGrid grid, ReadOnlySpan<CullBoxGpu> boxes, int tile)
    {
        var count = 0;
        foreach (ref readonly var box in boxes)
            if (ReachesColumn(grid, box, tile % grid.TilesX, tile / grid.TilesX)) count++;
        return count;
    }

    /// <summary>Every froxel's set of boxes, exactly as the compute pass writes it: froxel f's slots are
    /// <c>slots[starts[f]..starts[f + 1]]</c>, in the order of <paramref name="boxes"/> (ascending slots).</summary>
    public static void BinBoxes(
        in ClusterGrid grid, ReadOnlySpan<float> sliceDepths, ReadOnlySpan<CullBoxGpu> boxes,
        Span<int> starts, List<ushort> slots)
    {
        slots.Clear();
        for (var froxel = 0; froxel < grid.FroxelCount; froxel++)
        {
            starts[froxel] = slots.Count;
            var tileX = froxel % grid.TilesX;
            var tileY = froxel / grid.TilesX % grid.TilesY;
            var slice = froxel / (grid.TilesX * grid.TilesY);
            FroxelBounds(grid, sliceDepths, tileX, tileY, slice, out var min, out var max);
            foreach (ref readonly var box in boxes)
                if (Reaches(box, min, max)) slots.Add((ushort)box.Slot);
        }
        starts[grid.FroxelCount] = slots.Count;
    }

    /// <summary>Every tile column's set of boxes, as the compute pass writes it for a frame that marches its fog: tile
    /// t's slots are <c>slots[starts[t]..starts[t + 1]]</c>, t being <c>tileY · tilesX + tileX</c>.</summary>
    public static void BinColumns(in ClusterGrid grid, ReadOnlySpan<CullBoxGpu> boxes, Span<int> starts, List<ushort> slots)
    {
        slots.Clear();
        var tiles = grid.TilesX * grid.TilesY;
        for (var tile = 0; tile < tiles; tile++)
        {
            starts[tile] = slots.Count;
            foreach (ref readonly var box in boxes)
                if (ReachesColumn(grid, box, tile % grid.TilesX, tile / grid.TilesX)) slots.Add((ushort)box.Slot);
        }
        starts[tiles] = slots.Count;
    }

    /// <summary>Whether a light's sphere reaches a froxel's bounding box: the one test binning makes.</summary>
    private static bool Reaches(in CullLightGpu light, Vector3 min, Vector3 max)
    {
        var centre = new Vector3(light.ViewPositionRange.X, light.ViewPositionRange.Y, light.ViewPositionRange.Z);
        var delta = centre - Vector3.Clamp(centre, min, max);
        var range = light.ViewPositionRange.W;
        return Vector3.Dot(delta, delta) <= range * range;
    }

    /// <summary>How many of <paramref name="lights"/> reach one froxel: the length of its list from <see cref="Bin"/>,
    /// by the same test.</summary>
    /// <param name="froxel">In the shader's froxel order, <c>((slice · tilesY + tileY) · tilesX + tileX)</c>.</param>
    public static int CountFroxel(
        in ClusterGrid grid, ReadOnlySpan<float> sliceDepths, ReadOnlySpan<CullLightGpu> lights, int froxel)
    {
        var tileX = froxel % grid.TilesX;
        var tileY = froxel / grid.TilesX % grid.TilesY;
        var slice = froxel / (grid.TilesX * grid.TilesY);
        FroxelBounds(grid, sliceDepths, tileX, tileY, slice, out var min, out var max);
        var count = 0;
        foreach (ref readonly var light in lights)
            if (Reaches(light, min, max)) count++;
        return count;
    }

    /// <summary>Every froxel's light list, exactly as the compute pass writes it: froxel f's slots are
    /// <c>slots[starts[f]..starts[f + 1]]</c>, in the order of <paramref name="lights"/> (ascending slots).</summary>
    /// <param name="starts">The froxel count + 1 starts, in the shader's froxel order,
    /// <c>((slice · tilesY + tileY) · tilesX + tileX)</c>.</param>
    public static void Bin(
        in ClusterGrid grid, ReadOnlySpan<float> sliceDepths, ReadOnlySpan<CullLightGpu> lights,
        Span<int> starts, List<ushort> slots)
    {
        slots.Clear();
        for (var froxel = 0; froxel < grid.FroxelCount; froxel++)
        {
            starts[froxel] = slots.Count;
            var tileX = froxel % grid.TilesX;
            var tileY = froxel / grid.TilesX % grid.TilesY;
            var slice = froxel / (grid.TilesX * grid.TilesY);
            FroxelBounds(grid, sliceDepths, tileX, tileY, slice, out var min, out var max);
            foreach (ref readonly var light in lights)
                if (Reaches(light, min, max)) slots.Add((ushort)light.Slot);
        }
        starts[grid.FroxelCount] = slots.Count;
    }

    /// <summary>At least as many froxel-light pairs as <see cref="Bin"/> (and the compute pass's count, which takes a
    /// range a hair wider) finds, from each light's extent in froxels: never fewer, so the words
    /// <see cref="FroxelLightLayout.SlotWordsBound"/> makes of it hold every list. Given the lights the lists hold,
    /// those past the masks.</summary>
    /// <remarks>A froxel's box can meet a light's sphere only where it meets the sphere's box, axis by axis. For each
    /// slice whose depths meet the sphere's, the tiles a box can meet it in are those whose NDC range meets the NDC
    /// the sphere's box spans between that slice's near and far depth: the mapping from NDC and depth to view space
    /// is linear in NDC and its inverse monotonic in depth, so the four corners bound that span. A tile and a slice
    /// more on every side absorb the rounding the GPU's float arithmetic adds. A count of the froxels in that extent,
    /// not a test of each: the work is the slices a light spans, not the froxels.</remarks>
    public static long SlotBound(in ClusterGrid grid, ReadOnlySpan<float> sliceDepths, ReadOnlySpan<CullLightGpu> lights)
    {
        var bound = 0L;
        foreach (ref readonly var light in lights)
            bound += FroxelExtent(grid, sliceDepths, light);
        return bound;
    }

    /// <summary><see cref="SlotBound"/> for boxes binned a froxel (<see cref="BinBoxes"/>): each box's extent in
    /// froxels by its view-space bounding box, never fewer than its sets name it in.</summary>
    public static long BoxSlotBound(in ClusterGrid grid, ReadOnlySpan<float> sliceDepths, ReadOnlySpan<CullBoxGpu> boxes)
    {
        var bound = 0L;
        foreach (ref readonly var box in boxes)
        {
            bound += box.Radius >= UnboundedRange
                ? grid.FroxelCount
                : FroxelExtent(grid, sliceDepths, box.Centre, Widened(box.Extent.X), Widened(box.Extent.Y), Widened(box.Extent.Z));
        }
        return bound;
    }

    /// <summary><see cref="SlotBound"/> for boxes binned a tile column (<see cref="BinColumns"/>): the tiles each box's
    /// bounding box can meet over the depths it spans.</summary>
    public static long ColumnSlotBound(in ClusterGrid grid, ReadOnlySpan<CullBoxGpu> boxes)
    {
        var bound = 0L;
        var tiles = (long)grid.TilesX * grid.TilesY;
        foreach (ref readonly var box in boxes)
        {
            var depth = Widened(box.Extent.Z);
            var far = -box.Centre.Z + depth;
            if (box.Radius >= UnboundedRange || !double.IsFinite(far) || !float.IsFinite(box.Centre.X) || !float.IsFinite(box.Centre.Y))
            {
                bound += tiles;
                continue;
            }
            if (far < 0) continue;
            var near = (float)Math.Max(-box.Centre.Z - depth, 0.0);
            var columns = TileSpan(grid.Mapping.OriginScale.X, grid.Mapping.OriginOffset.X, grid.Mapping.DepthScale.X,
                grid.Mapping.DepthOffset.X, box.Centre.X, Widened(box.Extent.X), near, (float)far, grid.Width, grid.TilesX, flip: false);
            var rows = TileSpan(grid.Mapping.OriginScale.Y, grid.Mapping.OriginOffset.Y, grid.Mapping.DepthScale.Y,
                grid.Mapping.DepthOffset.Y, box.Centre.Y, Widened(box.Extent.Y), near, (float)far, grid.Height, grid.TilesY, flip: true);
            bound += (long)columns * rows;
        }
        return bound;
    }

    /// <summary>A reach a hair wider than the compute pass's count takes (1.0001 times), for a bound.</summary>
    private static double Widened(float reach) => (double)reach * 1.001 + 1e-4;

    private static long FroxelExtent(in ClusterGrid grid, ReadOnlySpan<float> sliceDepths, in CullLightGpu light)
    {
        if (light.ViewPositionRange.W >= UnboundedRange) return grid.FroxelCount;
        var radius = Widened(light.ViewPositionRange.W);
        var centre = new Vector3(light.ViewPositionRange.X, light.ViewPositionRange.Y, light.ViewPositionRange.Z);
        return FroxelExtent(grid, sliceDepths, centre, radius, radius, radius);
    }

    /// <summary>The froxels the box of half extents <paramref name="reachX"/>, <paramref name="reachY"/> and
    /// <paramref name="reachZ"/> about a view-space centre can meet.</summary>
    private static long FroxelExtent(
        in ClusterGrid grid, ReadOnlySpan<float> sliceDepths, Vector3 centre, double reachX, double reachY, double reachZ)
    {
        if (!double.IsFinite(reachX + reachY + reachZ) || !float.IsFinite(centre.X) || !float.IsFinite(centre.Y) || !float.IsFinite(centre.Z))
            return (long)grid.FroxelCount;

        // View space looks down -Z: the box spans depths -z - r to -z + r.
        var nearest = -centre.Z - reachZ;
        var farthest = -centre.Z + reachZ;
        var firstSlice = 0;
        while (firstSlice < ZSlices && sliceDepths[firstSlice + 1] < nearest) firstSlice++;
        var lastSlice = ZSlices - 1;
        while (lastSlice >= 0 && sliceDepths[lastSlice] > farthest) lastSlice--;
        firstSlice = Math.Max(firstSlice - 1, 0);
        lastSlice = Math.Min(lastSlice + 1, ZSlices - 1);

        var froxels = 0L;
        for (var slice = firstSlice; slice <= lastSlice; slice++)
        {
            var columns = TileSpan(grid.Mapping.OriginScale.X, grid.Mapping.OriginOffset.X, grid.Mapping.DepthScale.X,
                grid.Mapping.DepthOffset.X, centre.X, reachX, sliceDepths[slice], sliceDepths[slice + 1], grid.Width, grid.TilesX, flip: false);
            var rows = TileSpan(grid.Mapping.OriginScale.Y, grid.Mapping.OriginOffset.Y, grid.Mapping.DepthScale.Y,
                grid.Mapping.DepthOffset.Y, centre.Y, reachY, sliceDepths[slice], sliceDepths[slice + 1], grid.Height, grid.TilesY, flip: true);
            froxels += (long)columns * rows;
        }
        return froxels;
    }

    /// <summary>How many tiles along one axis a froxel box of a slice can meet a sphere's extent along it in, a
    /// tile more on each side; every tile where the arithmetic is not finite.</summary>
    /// <param name="flip">Whether pixels run against NDC on this axis, as Y does.</param>
    private static int TileSpan(
        float originScale, float originOffset, float depthScale, float depthOffset,
        float centre, double radius, float near, float far, uint pixels, int tiles, bool flip)
    {
        var lowest = double.PositiveInfinity;
        var highest = double.NegativeInfinity;
        foreach (var position in (ReadOnlySpan<double>)[centre - radius, centre + radius])
        {
            foreach (var depth in (ReadOnlySpan<double>)[near, far])
            {
                // position = ndc · (originScale + depth · depthScale) + originOffset + depth · depthOffset
                var ndc = (position - originOffset - depth * depthOffset) / (originScale + depth * depthScale);
                lowest = Math.Min(lowest, ndc);
                highest = Math.Max(highest, ndc);
            }
        }
        if (!double.IsFinite(lowest) || !double.IsFinite(highest)) return tiles;

        var low = (flip ? 1 - highest : lowest + 1) * 0.5 * pixels / TileSize;
        var high = (flip ? 1 - lowest : highest + 1) * 0.5 * pixels / TileSize;
        var first = (int)Math.Clamp(Math.Floor(low) - 1, 0, tiles - 1);
        var last = (int)Math.Clamp(Math.Floor(high) + 1, 0, tiles - 1);
        return Math.Max(last - first + 1, 0);
    }
}

/// <summary>The tables of records one frame's <c>froxelLights</c> holds (#621): the lights' records, then a record a
/// froxel for the decals where the frame has any, then one a froxel for the fog volumes or, where the fog is marched,
/// one a screen tile. The lists follow the last table.</summary>
internal readonly record struct FroxelTables(int Froxels, int Tiles, bool Decals, bool FogVolumes, bool FogColumns)
{
    /// <summary>The record of froxel 0's decal set; zero where the frame has no decal table.</summary>
    public int DecalRecord => Decals ? FroxelLightLayout.FirstFroxelRecord + Froxels : 0;

    /// <summary>The record of the first fog volume set, froxel 0's or tile 0's; zero where the frame has no such table.</summary>
    public int FogVolumeRecord => FogVolumes ? FroxelLightLayout.FirstFroxelRecord + Froxels + (Decals ? Froxels : 0) : 0;

    /// <summary>The sets the fog volumes' table holds: a froxel's each, or a tile's.</summary>
    public int FogVolumeSets => !FogVolumes ? 0 : FogColumns ? Tiles : Froxels;

    /// <summary>The words every record takes, before the first slot word.</summary>
    public int RecordsWords =>
        (FroxelLightLayout.FirstFroxelRecord + Froxels + (Decals ? Froxels : 0) + FogVolumeSets) * FroxelLightLayout.RecordWords;
}

/// <summary>The layout of <c>froxelLights</c> (Common/froxelLights.slang), which <c>lightCull.slang</c> writes and
/// the scene and fog programs read: records, then lists of 16-bit slots, two a word, each list on words of its own.
/// A record holds its set's slots below a limit (<see cref="MaskedSlots"/> at most) as two mask words and the rest
/// in a list.</summary>
internal static class FroxelLightLayout
{
    /// <summary>The point and spot lights of no range, which the fog shades wherever it is.</summary>
    public const int UnboundedRecord = 0;

    /// <summary>Froxel f's record is this + f.</summary>
    public const int FirstFroxelRecord = 1;

    /// <summary>Words of one record: two mask words, the list's first slot word, then its count.</summary>
    public const int RecordWords = 4;

    /// <summary>The slots a record's mask words can hold: a frame of no more lights than this makes no list.</summary>
    public const int MaskedSlots = 64;

    /// <summary>A record's words for a set: the slots below <paramref name="maskedSlots"/> as mask bits, the rest as a
    /// list of <paramref name="listed"/> slots from word <paramref name="firstWord"/>.</summary>
    public static void WriteRecord(Span<uint> record, ReadOnlySpan<ushort> slots, int maskedSlots, int firstWord, out int listed)
    {
        record[0] = 0;
        record[1] = 0;
        listed = 0;
        foreach (var slot in slots)
        {
            if (slot < maskedSlots) record[slot >> 5] |= 1u << (slot & 31);
            else listed++;
        }
        record[2] = listed > 0 ? (uint)firstWord : 0u;
        record[3] = (uint)listed;
    }

    /// <summary>The words the lights' records take: all of the records of a frame without decals or fog volumes.</summary>
    public static int RecordsWords(int froxels) => (FirstFroxelRecord + froxels) * RecordWords;

    /// <summary>Words a list of <paramref name="slots"/> slots takes.</summary>
    public static int SlotWords(int slots) => (slots + 1) / 2;

    /// <summary>The slot words that hold every froxel's list when their lists hold <paramref name="slots"/> slots
    /// together at most: a list of an odd count leaves half a word, and at most one froxel a slot has one.</summary>
    public static long SlotWordsBound(long slots, int froxels) => (slots + Math.Min(slots, froxels) + 1) / 2;

    /// <summary>Packs slots two a word, the lower first, into the first <see cref="SlotWords"/> words.</summary>
    public static void PackSlots(Span<uint> words, ReadOnlySpan<ushort> slots)
    {
        for (var n = 0; n < slots.Length; n += 2)
            words[n / 2] = slots[n] | (n + 1 < slots.Length ? (uint)slots[n + 1] << 16 : 0u);
    }

    /// <summary>The first word of one record's list, and how many slots it holds.</summary>
    public static (int FirstWord, int Count) ListOf(ReadOnlySpan<uint> words, int record) =>
        ((int)words[record * RecordWords + 2], (int)words[record * RecordWords + 3]);

    /// <summary>The slots of one record's set in the order a reader walks them, as a reader of the buffer finds them:
    /// the mask's bits, lowest first, then the list.</summary>
    public static ushort[] ReadList(ReadOnlySpan<uint> words, int record)
    {
        var slots = new List<ushort>();
        for (var word = 0; word < 2; word++)
        {
            var mask = words[record * RecordWords + word];
            for (; mask != 0; mask &= mask - 1)
                slots.Add((ushort)(word * 32 + BitOperations.TrailingZeroCount(mask)));
        }
        var (first, count) = ListOf(words, record);
        for (var n = 0; n < count; n++)
            slots.Add((ushort)(words[first + n / 2] >> (n % 2 * 16)));
        return [.. slots];
    }
}
