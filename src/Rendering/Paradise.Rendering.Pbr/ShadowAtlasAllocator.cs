namespace Paradise.Rendering.Pbr;

/// <summary>A square region in the shared shadow depth atlas, in texels.</summary>
public readonly record struct ShadowAtlasTile(uint X, uint Y, uint Size);

/// <param name="Shares">Whether the light is lowered together with the others of its priority that share, rather than
/// in its turn.</param>
/// <param name="Held">Whether the light is dark and only keeps the place it had: placed as any other, but missed by nobody
/// where it finds none.</param>
internal readonly record struct ShadowAtlasRequest(int Light, int Views, uint Resolution, int Priority, bool Shares = false, bool Held = false);

/// <summary>Persistent, bounded atlas allocation. All faces of a light are admitted together;
/// budget pressure lowers their resolution together, then drops the whole light. Identical
/// requests retain their rectangles across frames. A deterministic priority order admits new
/// important lights before less important old allocations.</summary>
/// <remarks>Shadows are planned every frame, so the occupancy grid, the admission order and every
/// light's tiles (this call's and the previous call's, swapped per call) are kept, not allocated.</remarks>
internal sealed class ShadowAtlasAllocator
{
    public const uint MinimumResolution = 128;
    /// <summary>A point light's six faces; cascades and spot lights need fewer.</summary>
    public const int MaxViewsPerLight = 6;
    private const int InitialLights = 64;

    // Priority, descending; those that do not share before those that do; resolution, descending; then light index:
    // a total order over distinct lights, so the unstable sort admits in the same order a stable one would.
    private static readonly Comparison<ShadowAtlasRequest> s_admission = static (a, b) =>
    {
        var order = b.Priority.CompareTo(a.Priority);
        if (order == 0) order = a.Shares.CompareTo(b.Shares);
        if (order == 0) order = b.Resolution.CompareTo(a.Resolution);
        return order != 0 ? order : a.Light.CompareTo(b.Light);
    };

    // By the light's index in the scene, and as long as the highest index that ever asked for a tile needs.
    private ShadowAtlasTile[] _tiles = new ShadowAtlasTile[InitialLights * MaxViewsPerLight];
    private ShadowAtlasTile[] _previousTiles = new ShadowAtlasTile[InitialLights * MaxViewsPerLight];
    private int[] _counts = new int[InitialLights];
    private int[] _previousCounts = new int[InitialLights];
    private bool[] _requested = new bool[InitialLights];
    private bool[] _occupied = [];
    private ShadowAtlasRequest[] _order = [];
    private uint _size;
    private int _cells;
    private int _freeCells;

    /// <summary>Lights the last <see cref="Allocate"/> left without a tile because their views would have passed its view
    /// limit, whatever room the atlas had.</summary>
    public int PastViewLimit { get; private set; }

    /// <summary>Admits one request per light into a square atlas of <paramref name="size"/> texels, and no more than
    /// <paramref name="maxViews"/> views; <see cref="Tiles"/> reads the result until the next call.</summary>
    /// <remarks>Both limits are spent in admission order, so the lights left without a shadow are the least important
    /// ones, not the last in the scene. A light that would pass the view limit is dropped whole, and a later one that
    /// needs fewer views may still fit.
    /// <para>Lights of one priority that share (<see cref="ShadowAtlasRequest.Shares"/>) are placed as a group, at the
    /// highest ceiling on their resolution, a power of two, under which all of them fit beside the lights of their priority
    /// that do not share, which keep what they ask for. Only where they do not all fit at
    /// <see cref="MinimumResolution"/> are any dropped, the last in admission order.</para></remarks>
    public void Allocate(uint size, ReadOnlySpan<ShadowAtlasRequest> requests, int maxViews = int.MaxValue)
    {
        // Refused requests or sizes leave the last result and its retained rectangles as they were.
        var requested = _requested;
        Array.Clear(requested);
        foreach (var request in requests)
        {
            // A scene may list more lights than a frame shades, where the others are dark.
            ArgumentOutOfRangeException.ThrowIfNegative(request.Light, nameof(requests));
            if (request.Light >= requested.Length)
            {
                EnsureLights(request.Light + 1);
                requested = _requested;
            }
            if (request.Views is < 1 or > MaxViewsPerLight)
                throw new ArgumentOutOfRangeException(nameof(requests), $"Light {request.Light} requests {request.Views} views; a light has 1 to {MaxViewsPerLight}.");
            if (requested[request.Light])
                throw new ArgumentException($"Light {request.Light} is requested twice.", nameof(requests));
            requested[request.Light] = true;
        }
        var cells = checked((int)(size / MinimumResolution));
        var area = checked(cells * cells);
        (_tiles, _previousTiles) = (_previousTiles, _tiles);
        (_counts, _previousCounts) = (_previousCounts, _counts);
        Array.Clear(_counts);
        _size = size;
        _cells = cells;
        if (_occupied.Length != area) _occupied = new bool[area];
        else Array.Clear(_occupied);
        if (_order.Length < requests.Length) _order = new ShadowAtlasRequest[requests.Length];
        var order = _order.AsSpan(0, requests.Length);
        requests.CopyTo(order);
        order.Sort(s_admission);
        _freeCells = area;
        PastViewLimit = 0;
        var views = maxViews;
        for (var first = 0; first < order.Length;)
        {
            // One priority: the lights that do not share, then those that do.
            var sharing = first;
            while (sharing < order.Length && order[sharing].Priority == order[first].Priority && !order[sharing].Shares) sharing++;
            var end = sharing;
            while (end < order.Length && order[end].Priority == order[first].Priority) end++;
            var alone = order[first..sharing];
            var group = order[sharing..end];
            if (group.IsEmpty || !TryPlaceAll(alone, group, ref views))
            {
                foreach (var request in alone) PlaceInTurn(request, ref views);
                if (!group.IsEmpty) PlaceTogether(group, ref views);
            }
            first = end;
        }
    }

    /// <summary>Places one light at the highest resolution it can get, up to what it asks for.</summary>
    private void PlaceInTurn(in ShadowAtlasRequest request, ref int views)
    {
        if (request.Views > views)
        {
            if (!request.Held) PastViewLimit++;
            return;
        }
        for (var resolution = Resolution(request, _size); resolution >= MinimumResolution; resolution /= 2)
        {
            if (!TryPlace(request, resolution)) continue;
            views -= request.Views;
            return;
        }
    }

    /// <summary>Places a whole priority, the lights that do not share at what they ask for and the group under the highest
    /// ceiling that leaves room for all of them, or nothing.</summary>
    /// <remarks>Larger tiles first, whichever light they are for: power-of-two tiles placed in that order never leave a gap
    /// a later one needed whole, where a sun's cascades placed first can lie across the room of a larger light.</remarks>
    private bool TryPlaceAll(ReadOnlySpan<ShadowAtlasRequest> alone, ReadOnlySpan<ShadowAtlasRequest> group, ref int views)
    {
        var needed = 0;
        foreach (var request in alone) needed += request.Views;
        foreach (var request in group) needed += request.Views;
        if (needed > views) return false;
        for (var ceiling = Resolution(group[0], _size); ceiling >= MinimumResolution; ceiling /= 2)
        {
            if (Cells(alone, _size, views) + Cells(group, ceiling, views) > _freeCells) continue;
            int a = 0, g = 0;
            while (a < alone.Length || g < group.Length)
            {
                var single = g == group.Length || (a < alone.Length && Resolution(alone[a], _size) >= Resolution(group[g], ceiling));
                if (!(single ? TryPlace(alone[a], Resolution(alone[a], _size)) : TryPlace(group[g], Resolution(group[g], ceiling)))) break;
                if (single) a++;
                else g++;
            }
            if (a == alone.Length && g == group.Length)
            {
                views -= needed;
                return true;
            }
            for (var i = 0; i < a; i++) Release(alone[i].Light);
            for (var i = 0; i < g; i++) Release(group[i].Light);
        }
        return false;
    }

    /// <summary>Places a group under one ceiling, halved until every light of it fits; at the lowest, those that do.</summary>
    private void PlaceTogether(ReadOnlySpan<ShadowAtlasRequest> group, ref int views)
    {
        for (var ceiling = Resolution(group[0], _size); ceiling >= MinimumResolution; ceiling /= 2)
        {
            var lowest = ceiling == MinimumResolution;
            // What cannot fit by area needs no placing to find out.
            if (!lowest && Cells(group, ceiling, views) > _freeCells) continue;
            var left = views;
            var placed = 0;
            var pastLimit = 0;
            for (; placed < group.Length; placed++)
            {
                if (group[placed].Views > left)
                {
                    if (!group[placed].Held) pastLimit++;
                    continue;
                }
                if (TryPlace(group[placed], Resolution(group[placed], ceiling))) left -= group[placed].Views;
                else if (!lowest) break;
            }
            if (placed == group.Length)
            {
                views = left;
                PastViewLimit += pastLimit;
                return;
            }
            for (var i = 0; i < placed; i++) Release(group[i].Light);
        }
    }

    /// <summary>The cells the group's lights take under a ceiling, those past the view limit left out as placing them would.</summary>
    private static long Cells(ReadOnlySpan<ShadowAtlasRequest> group, uint ceiling, int views)
    {
        var cells = 0L;
        foreach (var request in group)
        {
            if (request.Views > views) continue;
            views -= request.Views;
            long side = Resolution(request, ceiling) / MinimumResolution;
            cells += side * side * request.Views;
        }
        return cells;
    }

    private static uint Resolution(in ShadowAtlasRequest request, uint ceiling) => Math.Min(ceiling, RoundResolution(request.Resolution));

    /// <summary>Places every view of a light at one resolution, on the tiles it had where they are free, or none.</summary>
    private bool TryPlace(in ShadowAtlasRequest request, uint resolution)
    {
        var tiles = _tiles.AsSpan(request.Light * MaxViewsPerLight, request.Views);
        var old = _previousTiles.AsSpan(request.Light * MaxViewsPerLight, _previousCounts[request.Light]);
        for (var count = 0; count < tiles.Length; count++)
        {
            var tile = count < old.Length && old[count].Size == resolution && Free(old[count]) ? old[count] : FirstFree(resolution);
            if (tile is null)
            {
                for (var i = 0; i < count; i++) Mark(tiles[i], false);
                return false;
            }
            tiles[count] = tile.Value;
            Mark(tile.Value, true);
        }
        _counts[request.Light] = tiles.Length;
        return true;
    }

    private void Release(int light)
    {
        foreach (var tile in Tiles(light)) Mark(tile, false);
        _counts[light] = 0;
    }

    /// <summary>The tiles the last <see cref="Allocate"/> admitted for <paramref name="light"/>; empty when it was dropped or not requested.</summary>
    public ReadOnlySpan<ShadowAtlasTile> Tiles(int light) =>
        light < _counts.Length ? _tiles.AsSpan(light * MaxViewsPerLight, _counts[light]) : default;

    /// <summary>Doubles the tables until they hold <paramref name="lights"/> slots, keeping what they hold.</summary>
    private void EnsureLights(int lights)
    {
        var capacity = _counts.Length;
        while (capacity < lights) capacity *= 2;
        Array.Resize(ref _tiles, capacity * MaxViewsPerLight);
        Array.Resize(ref _previousTiles, capacity * MaxViewsPerLight);
        Array.Resize(ref _counts, capacity);
        Array.Resize(ref _previousCounts, capacity);
        Array.Resize(ref _requested, capacity);
    }

    private ShadowAtlasTile? FirstFree(uint resolution)
    {
        for (uint y = 0; y + resolution <= _size; y += resolution)
            for (uint x = 0; x + resolution <= _size; x += resolution)
            {
                var candidate = new ShadowAtlasTile(x, y, resolution);
                if (Free(candidate)) return candidate;
            }
        return null;
    }

    private bool Free(ShadowAtlasTile tile)
    {
        if (tile.X + tile.Size > _size || tile.Y + tile.Size > _size) return false;
        for (var y = tile.Y / MinimumResolution; y < (tile.Y + tile.Size) / MinimumResolution; y++)
            for (var x = tile.X / MinimumResolution; x < (tile.X + tile.Size) / MinimumResolution; x++)
                if (_occupied[y * _cells + x]) return false;
        return true;
    }

    private void Mark(ShadowAtlasTile tile, bool value)
    {
        for (var y = tile.Y / MinimumResolution; y < (tile.Y + tile.Size) / MinimumResolution; y++)
            for (var x = tile.X / MinimumResolution; x < (tile.X + tile.Size) / MinimumResolution; x++)
                _occupied[y * _cells + x] = value;
        var side = (int)(tile.Size / MinimumResolution);
        _freeCells += value ? -side * side : side * side;
    }

    internal static uint RoundResolution(uint value)
    {
        uint result = MinimumResolution;
        while (result < value && result < 8192) result *= 2;
        return result;
    }
}
