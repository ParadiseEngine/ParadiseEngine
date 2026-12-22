using System.Numerics;
using System.Runtime.InteropServices;

namespace Paradise.Rendering.Pbr;

/// <summary>One light as Forward+ binning sees it. Mirrors <c>CullLight</c> in
/// lightCull.slang byte for byte.</summary>
[StructLayout(LayoutKind.Sequential, Size = 32)]
internal struct CullLightGpu
{
    /// <summary>xyz: the light's centre in VIEW space, w: its range; a directional light's is
    /// <see cref="ClusterBinning.UnboundedRange"/> around the camera.</summary>
    public Vector4 ViewPositionRange;

    /// <summary>Scene light slot (element of <c>frameLights</c>): what a froxel's list names this light by.</summary>
    public uint Slot;

    private uint _pad0;
    private uint _pad1;
    private uint _pad2;
}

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
        out Vector3 min, out Vector3 max)
    {
        var x0 = tileX * (float)TileSize;
        var y0 = tileY * (float)TileSize;
        var x1 = MathF.Min(x0 + TileSize, grid.Width);
        var y1 = MathF.Min(y0 + TileSize, grid.Height);

        var corner00 = NdcCorner(grid, x0, y0);
        var corner11 = NdcCorner(grid, x1, y1);
        var near = sliceDepths[slice];
        var far = sliceDepths[slice + 1];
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

    private static long FroxelExtent(in ClusterGrid grid, ReadOnlySpan<float> sliceDepths, in CullLightGpu light)
    {
        if (light.ViewPositionRange.W >= UnboundedRange) return grid.FroxelCount;
        var radius = (double)light.ViewPositionRange.W * 1.001 + 1e-4;
        var centre = new Vector3(light.ViewPositionRange.X, light.ViewPositionRange.Y, light.ViewPositionRange.Z);
        if (!double.IsFinite(radius) || !float.IsFinite(centre.X) || !float.IsFinite(centre.Y) || !float.IsFinite(centre.Z))
            return (long)grid.FroxelCount;

        // View space looks down -Z: the sphere spans depths -z - r to -z + r.
        var nearest = -centre.Z - radius;
        var farthest = -centre.Z + radius;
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
                grid.Mapping.DepthOffset.X, centre.X, radius, sliceDepths[slice], sliceDepths[slice + 1], grid.Width, grid.TilesX, flip: false);
            var rows = TileSpan(grid.Mapping.OriginScale.Y, grid.Mapping.OriginOffset.Y, grid.Mapping.DepthScale.Y,
                grid.Mapping.DepthOffset.Y, centre.Y, radius, sliceDepths[slice], sliceDepths[slice + 1], grid.Height, grid.TilesY, flip: true);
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

    /// <summary>The words every record takes, before the first slot word.</summary>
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
