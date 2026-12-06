using System.Numerics;

namespace Paradise.Rendering.Sdf;

/// <summary>A uniform grid of shape lists over a large field, which a field sample reads instead of
/// a ray's selection (sdfField.slang, <c>sdfGrid</c>).</summary>
/// <remarks>
/// <para>A ray selects the shapes it comes near once and folds them at every sample, at most
/// <c>SDF_MAX_CANDIDATES</c>; past that it folds every shape. A ray that crosses a crowded field
/// passes more than that, and at thousands of shapes folding them all is seconds a frame. The grid
/// has no such limit: a sample folds only the list of the cell it is in.</para>
/// <para>A cell lists, in fold order, every shape whose bounds grown by its ray margin
/// (<c>cull.x</c>) come within <see cref="Guard"/> of the cell, merged with the shapes every ray
/// keeps (intersections, unbounded planes). Every shape left out of a cell is therefore farther
/// than the cell's clearance from any point in it, and a sample returns no more than that
/// clearance: a step never reaches a shape the sample did not read, a penumbra or an occlusion is
/// never lighter than the whole field would make it, and where the field is nearer than the
/// clearance it is exact.</para>
/// <para>An empty cell is clear by the guard plus the cells between it and the nearest listed one,
/// so rays cross open space in long steps. Outside the grid, which holds every grown bound, the
/// field is the kept shapes and the clearance the guard plus the distance to the grid.</para>
/// <para>A cell whose shapes blend (a margin above zero) also reads the union planes, which can
/// rise toward them; elsewhere a march reads planes only from where it reaches them.</para>
/// </remarks>
internal sealed class SdfGrid
{
    /// <summary>Above this many shapes the renderer folds through the grid; the shader's
    /// <c>SDF_GRID_SHAPES</c> is its twin.</summary>
    public const int MinShapes = 1024;

    /// <summary>Uints before the cell records: dims xyz, kept count, origin xyz, cell size, guard,
    /// the kept list's start, and padding.</summary>
    public const int HeaderUints = 16;

    /// <summary>Uints per cell: list start, list length, flags (1 = its shapes blend), clearance.</summary>
    public const int CellUints = 4;

    /// <summary>Cells at most (16 MiB of records), so that a sparse field over a wide area cannot
    /// exhaust memory; past it the cells widen.</summary>
    public const int MaxCells = 1 << 20;

    /// <summary>The most the grid's buffer may hold, header, cells and lists together: a buffer
    /// doubling from 64 elements that holds it is 128 MiB, the storage binding size WebGPU allows by
    /// default. Every listed cell repeats the shapes every ray keeps, so a dense grid of a field
    /// with many intersections could pass it; past it the cells widen.</summary>
    public const int MaxUints = 1 << 25;

    /// <summary>A cell's width as a share of the mean diameter of the shapes' grown bounds.</summary>
    /// <remarks>Measured on the benchmark's 4,096 to 65,536-shape fields: half a diameter, with a
    /// guard of half a cell, gave the least GPU time; a cell then lists about five shapes. Narrower
    /// cells cost more to build than they saved on the GPU, wider ones lengthened the lists.</remarks>
    private const float CellPerDiameter = 0.5f;

    /// <summary>The guard as a share of the cell.</summary>
    private const float GuardPerCell = 0.5f;

    /// <summary>The bit that marks a list entry as one shape of an instance, not a scene shape: the
    /// instance in the bits from <see cref="InstanceShapeBits"/> up, the shape's place in its group
    /// below. They come after every scene shape in fold order, an instance's together.</summary>
    public const uint InstanceBit = 0x80000000u;

    /// <summary>The bits of an instance entry that hold the shape's place in its group.</summary>
    public const int InstanceShapeBits = 13;

    /// <summary>The list entry of shape <paramref name="shape"/> of instance <paramref name="instance"/>.</summary>
    public static uint InstanceEntry(int instance, int shape) => InstanceBit | ((uint)instance << InstanceShapeBits) | (uint)shape;

    private uint[] _data = new uint[HeaderUints];
    private int[] _counts = [];
    private int[] _offsets = [];
    private int[] _local = [];
    private int[] _distance = [];
    private readonly List<int> _kept = [];
    // The bounded items in fold order: shapes, then instances. Their grown spheres, their list
    // entries, and whether they blend with planes.
    private Vector4[] _spheres = [];
    private uint[] _entries = [];
    private bool[] _blends = [];
    private int _items;

    /// <summary>The buffer the shader reads.</summary>
    public ReadOnlySpan<uint> Data => _data.AsSpan(0, Length);

    public int Length { get; private set; } = HeaderUints;

    public Vector3 Origin { get; private set; }
    public float Cell { get; private set; }
    public float Guard { get; private set; }
    public (int X, int Y, int Z) Dims { get; private set; }

    /// <summary>An empty grid: every sample folds the kept shapes, of which there are none.</summary>
    public void Clear()
    {
        Array.Clear(_data, 0, HeaderUints);
        _data[10] = HeaderUints;
        Length = HeaderUints;
        Dims = (0, 0, 0);
    }

    private SdfShapeGpu[] _copy = [];
    private int[] _starts = [];

    /// <summary>Builds the grid over a copy of <paramref name="shapes"/>.</summary>
    public void Build(ReadOnlySpan<SdfShapeGpu> shapes)
    {
        if (_copy.Length < shapes.Length) _copy = new SdfShapeGpu[shapes.Length];
        shapes.CopyTo(_copy);
        Build(_copy, shapes.Length);
    }

    /// <summary>Builds the grid over the first <paramref name="count"/> of <paramref name="packed"/>
    /// and the instances' shapes, whose grown world spheres are <paramref name="instanceSpheres"/>
    /// and list entries <paramref name="instanceEntries"/>, in increasing order.</summary>
    /// <remarks>Cells are filled in slabs along z, one a thread: each slab visits every item in
    /// fold order and writes only its own cells, so every list still comes out in fold order.</remarks>
    /// <param name="placed">The instances, for the groups they place.</param>
    /// <param name="standInGroups">Which groups stand in for others: their instances' shapes size no
    /// cells (<see cref="CellOf"/>).</param>
    public void Build(SdfShapeGpu[] packed, int count, ReadOnlySpan<Vector4> instanceSpheres = default, ReadOnlySpan<uint> instanceEntries = default,
        SdfInstance[]? placed = null, ReadOnlySpan<bool> standInGroups = default)
    {
        var (min, max, sizing) = Collect(packed, count, instanceSpheres, instanceEntries, placed, standInGroups);
        if (_items == 0)
        {
            Empty();
            return;
        }

        // Cells narrower than an item's grown bounds, so that a cell lists a few items.
        var cell = CellOf(sizing);
        float guard;
        Vector3 origin;
        (int X, int Y, int Z) dims;
        int cells, slabs;
        (Vector3 Origin, float Cell, float Guard, (int X, int Y, int Z) Dims) grid;
        while (true)
        {
            (origin, cell, guard, dims) = _forced ?? Fit(min, max, cell);
            cells = dims.X * dims.Y * dims.Z;
            if (_counts.Length < cells)
            {
                _counts = new int[cells];
                _offsets = new int[cells + 1];
                _distance = new int[cells];
                _starts = new int[cells];
            }
            Array.Clear(_counts, 0, cells);
            slabs = Math.Clamp(Environment.ProcessorCount, 1, dims.Z);
            grid = (origin, cell, guard, dims);

            // Count each cell's items; they are placed once the buffer they make fits a binding.
            var counting = grid;
            var countingSlabs = slabs;
            Parallel.For(0, slabs, slab => Slab(counting, slab, countingSlabs, count: true));
            if (_forced is not null || Fits(cells) || cells == 1) break;
            cell *= 1.25f;
        }
        var layer = dims.X * dims.Y;

        _offsets[0] = 0;
        for (var c = 0; c < cells; c++) _offsets[c + 1] = _offsets[c] + _counts[c];
        var entries = _offsets[cells];
        if (_local.Length < entries) _local = new int[Math.Max(entries, _local.Length * 2)];
        Array.Clear(_counts, 0, cells);
        Parallel.For(0, slabs, slab => Slab(grid, slab, slabs, count: false));

        // Where each listed cell's merged list starts: its items and the kept shapes.
        var cellsStart = HeaderUints;
        var keptStart = cellsStart + CellUints * cells;
        var poolStart = keptStart + _kept.Count;
        var at = poolStart;
        for (var c = 0; c < cells; c++)
        {
            _starts[c] = at;
            if (_counts[c] > 0) at += _counts[c] + _kept.Count;
        }
        Ensure(at);
        Header(origin, cell, guard, dims, keptStart);
        for (var k = 0; k < _kept.Count; k++) _data[keptStart + k] = (uint)_kept[k];

        Distances(dims, cells);
        Parallel.For(0, slabs, slab =>
        {
            var from = slab * dims.Z / slabs * layer;
            var to = (slab + 1) * dims.Z / slabs * layer;
            for (var c = from; c < to; c++) Record(c, keptStart, cellsStart, cell, guard);
        });
        Length = at;
        Pruned = false;
    }

    private (Vector3 Origin, float Cell, float Guard, (int X, int Y, int Z) Dims)? _forced;

    /// <summary>Builds the lists on the CPU on <paramref name="other"/>'s grid: a reference for the
    /// lists the GPU builds on a grid it planned.</summary>
    internal void BuildOnGridOf(SdfGrid other, SdfShapeGpu[] packed, int count, ReadOnlySpan<Vector4> instanceSpheres, ReadOnlySpan<uint> instanceEntries)
    {
        _forced = (other.Origin, other.Cell, other.Guard, other.Dims);
        try
        {
            Build(packed, count, instanceSpheres, instanceEntries, null, default);
        }
        finally
        {
            _forced = null;
        }
    }

    /// <summary>Cells over the bounds <paramref name="min"/> to <paramref name="max"/> grown by their
    /// guard, <paramref name="cell"/> wide, or past <see cref="MaxCells"/> about the narrowest that
    /// keep within it.</summary>
    /// <remarks>Widened in steps of a quarter, the crowds of 16,384 and 65,536 instances got cells
    /// 10–16% wider than they needed, and took 9–11% more GPU time (#493). Past the limit the search
    /// starts from the bounds alone, so the cells do not follow the shapes' mean size: a scene whose
    /// instances change to and from stand-ins as the camera moves keeps its grid, and its plan
    /// updates only what changed.</remarks>
    internal static (Vector3 Origin, float Cell, float Guard, (int X, int Y, int Z) Dims) Fit(Vector3 min, Vector3 max, float cell)
    {
        var extent = max - min;
        var started = false;
        while (true)
        {
            var guard = cell * GuardPerCell;
            var size = max - min + new Vector3(2f * guard);
            var dims = (Math.Max(1, (int)MathF.Ceiling(size.X / cell)), Math.Max(1, (int)MathF.Ceiling(size.Y / cell)),
                Math.Max(1, (int)MathF.Ceiling(size.Z / cell)));
            var cells = (long)dims.Item1 * dims.Item2 * dims.Item3;
            if (cells <= MaxCells) return (min - new Vector3(guard), cell, guard, dims);
            if (!started)
            {
                // No narrower than the bounds alone allow, which is narrower than any that fits.
                started = true;
                var lowest = MathF.Cbrt(extent.X * extent.Y * extent.Z / MaxCells);
                if (lowest > 0f)
                {
                    cell = lowest;
                    continue;
                }
            }
            // By the cube root of the excess, which the guard and the rounding up of each axis leave a
            // little short, and at least a percent.
            cell *= MathF.Max(1.01f, MathF.Cbrt((float)cells / MaxCells));
        }
    }

    /// <summary>What sizes the cells: the radii of the items' grown spheres summed in list order, all
    /// of them and those of the items not of a stand-in, and how many of each.</summary>
    internal readonly record struct Sizing(double RadiusSum, long Items, double DetailedRadiusSum, long DetailedItems);

    /// <summary>A cell half the mean grown diameter of the items not of a stand-in, or of every item
    /// where all are.</summary>
    /// <remarks>A stand-in's shapes are larger than the shapes it stands in for, and lie far from the
    /// eye. Counted, they widened the cells the detailed shapes near the eye are listed in, and
    /// lengthened those lists: with one-shape stand-ins past 30 m, a crowd at eye height took 12%
    /// more GPU time than with none (#493). Left out, a stand-in is listed in more cells, each of
    /// which lists about as few shapes.</remarks>
    private static float CellOf(Sizing sizing) => sizing.DetailedItems > 0
        ? CellPerDiameter * (float)(2.0 * sizing.DetailedRadiusSum / sizing.DetailedItems)
        : CellPerDiameter * (float)(2.0 * sizing.RadiusSum / sizing.Items);

    /// <summary>The bounded items in fold order, and the shapes every list keeps; the bounds of
    /// the items' grown spheres and what sizes the cells.</summary>
    private (Vector3 Min, Vector3 Max, Sizing Sizing) Collect(SdfShapeGpu[] packed, int count, ReadOnlySpan<Vector4> instanceSpheres, ReadOnlySpan<uint> instanceEntries,
        SdfInstance[]? placed, ReadOnlySpan<bool> standInGroups)
    {
        var shapes = packed.AsSpan(0, count);
        _planned = false;
        _kept.Clear();
        if (_itemOf.Length < count) _itemOf = new int[Math.Max(count, _itemOf.Length * 2)];
        var bounded = count + instanceSpheres.Length;
        if (_spheres.Length < bounded)
        {
            _spheres = new Vector4[Math.Max(bounded, _spheres.Length * 2)];
            _entries = new uint[_spheres.Length];
            _blends = new bool[_spheres.Length];
        }
        _items = 0;
        double radiusSum = 0.0, detailedSum = 0.0;
        long detailed = 0;
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        void Add(Vector3 center, float reach, uint entry, bool blends, bool standsIn)
        {
            _spheres[_items] = new Vector4(center, reach);
            _entries[_items] = entry;
            _blends[_items] = blends;
            _items++;
            radiusSum += reach;
            if (!standsIn)
            {
                detailedSum += reach;
                detailed++;
            }
            min = Vector3.Min(min, center - new Vector3(reach));
            max = Vector3.Max(max, center + new Vector3(reach));
        }
        for (var i = 0; i < shapes.Length; i++)
        {
            if (shapes[i].Cull.Y >= 0.5f || !(shapes[i].Bounds.W < 1e29f))
            {
                _kept.Add(i);
                _itemOf[i] = -1;
            }
            else
            {
                _itemOf[i] = _items;
                Add(Center(in shapes[i]), Reach(in shapes[i]), (uint)i, shapes[i].Cull.X > 0f, false);
            }
        }
        // An instance unions hard with the scene: no plane blends toward it.
        for (var k = 0; k < instanceSpheres.Length; k++)
        {
            var standsIn = placed is not null && StandsIn(placed[(int)((instanceEntries[k] - InstanceBit) >> InstanceShapeBits)].Group, standInGroups);
            Add(new Vector3(instanceSpheres[k].X, instanceSpheres[k].Y, instanceSpheres[k].Z), instanceSpheres[k].W, instanceEntries[k], false, standsIn);
        }
        return (min, max, new Sizing(radiusSum, _items, detailedSum, detailed));
    }

    private static bool StandsIn(int group, ReadOnlySpan<bool> standInGroups) => (uint)group < (uint)standInGroups.Length && standInGroups[group];

    /// <summary>A grid of no cells: every sample folds the kept shapes.</summary>
    private void Empty()
    {
        Ensure(HeaderUints + _kept.Count);
        Header(default, 0f, 0f, (0, 0, 0), HeaderUints);
        for (var k = 0; k < _kept.Count; k++) _data[HeaderUints + k] = (uint)_kept[k];
        Length = HeaderUints + _kept.Count;
        Pruned = true;
    }

    /// <summary>What the GPU needs to build a grid (Shaders/sdfGridBuild.slang): how many items it
    /// bins, of which the first <paramref name="SceneItems"/> the CPU hands it and the rest it places
    /// from the instances, where its lists start, and room for them all.</summary>
    /// <param name="Capacity">Uints the buffer needs: the header, records and kept list, then a
    /// list for every cell an item's box of cells covers, each with the kept shapes. The GPU counts
    /// what each item's sphere really reaches; the box bounds it without a readback.</param>
    /// <param name="Listed">Cells with items at most: the cells of every item's box, or every cell.</param>
    internal readonly record struct GpuPlan(int Items, int SceneItems, int Cells, int KeptStart, int PoolStart, int Capacity, int Listed = 0);

    /// <summary>Chooses a grid for the first <paramref name="count"/> of <paramref name="packed"/> and
    /// the shapes of <paramref name="instanceCount"/> instances, and writes its header and kept list
    /// (<see cref="Data"/> up to the lists); the GPU places the instances' shapes and builds the rest
    /// from them and the scene's items, which <see cref="CopyItems"/> hands it.</summary>
    /// <remarks>
    /// <para>A plan that does not follow the last chooses it as <see cref="Build(SdfShapeGpu[], int, ReadOnlySpan{Vector4}, ReadOnlySpan{uint}, SdfInstance[], ReadOnlySpan{bool})"/>
    /// does, to the bit: the instances' shapes are placed as the CPU build places them, on the
    /// fly, for their bounds and boxes of cells, and their radii summed in list order. None of them is
    /// stored or uploaded; the GPU places them again for its build. One that follows it keeps the
    /// last grid's box and cell width while the scene's items allow (<see cref="Steady"/>), so that
    /// the GPU can patch the grid rather than build it.</para>
    /// <para>The cells widen past <see cref="MaxCells"/>, and while the bounded capacity would pass
    /// <see cref="MaxUints"/>: on bounds, so a little sooner than the CPU build, which counts.</para>
    /// </remarks>
    /// <param name="changed">Whether only <paramref name="changedShapes"/> and
    /// <paramref name="changedInstances"/> changed since the last plan, of a scene of as many shapes
    /// and instances: then only the bounds and boxes of cells of the parts they lie in are found
    /// again, and the radii summed again only if one changed.</param>
    /// <param name="standInGroups">Which groups stand in for others: their instances' shapes size no
    /// cells (<see cref="CellOf"/>).</param>
    internal GpuPlan PlanGpu(SdfShapeGpu[] packed, int count, SdfInstance[] placed, SdfInstanceGpu[] instances, int instanceCount, SdfShapeGpu[] groupShapes,
        bool changed = false, ReadOnlySpan<int> changedShapes = default, ReadOnlySpan<int> changedInstances = default, ReadOnlySpan<bool> standInGroups = default)
    {
        var follows = changed && _planned && _plannedShapes == count && _plannedInstances == instanceCount;
        _planned = false;
        _movedItems.Clear();
        MovedKept = false;
        if (follows)
        {
            MoveItems(packed, changedShapes);
        }
        else
        {
            Collect(packed, count, default, default, null, default);
            _boxesOn = null;
        }
        var sceneItems = _items;
        if (_itemCells.Length < sceneItems) _itemCells = new long[Math.Max(sceneItems, _itemCells.Length * 2)];
        if (_instanceCells.Length < instanceCount)
        {
            _instanceCells = new long[Math.Max(instanceCount, _instanceCells.Length * 2)];
            _instanceBounds = new (Vector3, Vector3)[_instanceCells.Length];
        }

        // The bounds of the items' grown spheres, and their radii summed in list order, as Collect
        // sums them.
        var spheres = _spheres;
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        var sceneRadiusSum = 0.0;
        for (var i = 0; i < sceneItems; i++)
        {
            var center = new Vector3(spheres[i].X, spheres[i].Y, spheres[i].Z);
            min = Vector3.Min(min, center - new Vector3(spheres[i].W));
            max = Vector3.Max(max, center + new Vector3(spheres[i].W));
            sceneRadiusSum += spheres[i].W;
        }

        // The instances' shapes as the CPU build places them, never stored: each instance's bounds,
        // and their radii summed in list order after the scene's, so that the grid is the one the
        // CPU build would choose, to the bit.
        var instanceBounds = _instanceBounds;
        if (follows)
        {
            foreach (var k in changedInstances) instanceBounds[k] = InstanceBounds(placed, instances, groupShapes, k);
        }
        else
        {
            Parallel.For(0, (instanceCount + InstancePart - 1) / InstancePart, part =>
            {
                for (int k = part * InstancePart, end = Math.Min(instanceCount, k + InstancePart); k < end; k++)
                    instanceBounds[k] = InstanceBounds(placed, instances, groupShapes, k);
            });
        }
        for (var k = 0; k < instanceCount; k++) (min, max) = (Vector3.Min(min, instanceBounds[k].Min), Vector3.Max(max, instanceBounds[k].Max));
        var keptGroups = follows && SameGroups(instances, changedInstances);
        var sameRadii = keptGroups && BitConverter.DoubleToInt64Bits(sceneRadiusSum) == BitConverter.DoubleToInt64Bits(_sceneRadiusSum);
        if (!sameRadii) SumRadii(sceneRadiusSum, placed, instances, instanceCount, groupShapes, standInGroups);
        (Followed, KeptGroups) = (follows, keptGroups);
        var items = sceneItems + _instanceItems;
        if (items == 0)
        {
            _box = null;
            Empty();
            return new GpuPlan(0, 0, 0, HeaderUints, Length, Length);
        }
        var cell = CellOf(new Sizing(_radiusSum, items, _detailedRadiusSum, sceneItems + _detailedInstanceItems));
        (min, max, cell) = Steady(follows, min, max, cell);
        float guard;
        Vector3 origin;
        (int X, int Y, int Z) dims;
        long capacity;
        long listed;
        while (true)
        {
            (origin, cell, guard, dims) = _plannedOn ?? Fit(min, max, cell);
            var cellCount = dims.X * dims.Y * dims.Z;
            var boxes = Boxes((origin, cell, guard, dims), sceneItems, placed, instances, instanceCount, groupShapes, changedInstances);
            listed = Math.Min(cellCount, boxes);
            capacity = HeaderUints + (long)CellUints * cellCount + _kept.Count + boxes + listed * _kept.Count;
            if (capacity <= MaxUints || cellCount == 1 || _plannedOn is not null) break;
            cell *= 1.25f;
        }
        (_planned, _plannedShapes, _plannedInstances) = (true, count, instanceCount);
        var cells = dims.X * dims.Y * dims.Z;
        var keptStart = HeaderUints + CellUints * cells;
        Ensure(keptStart + _kept.Count);
        Header(origin, cell, guard, dims, keptStart);
        for (var k = 0; k < _kept.Count; k++) _data[keptStart + k] = (uint)_kept[k];
        Length = keptStart + _kept.Count;
        Pruned = true;
        return new GpuPlan((int)items, sceneItems, cells, keptStart, keptStart + _kept.Count, (int)Math.Min(capacity, MaxUints), (int)listed);
    }

    /// <summary>The grown radius of an instance's shape, as the GPU places it (sdfGridBuild.slang's
    /// placeInstances) and SdfSceneData places it for the CPU build: the shape's bounds and blend
    /// margin scaled, or the instance's whole sphere for a group with an intersection.</summary>
    internal static float InstanceShapeRadius(in SdfShapeGpu shape, in SdfInstanceGpu instance, float scale, bool whole) =>
        whole ? instance.Bounds.W : (shape.Bounds.W + shape.Cull.X) * scale * 1.001f + 1e-4f;

    /// <summary>An instance's shape placed as SdfSceneData places it for the CPU build: its center
    /// carried into the world, and <see cref="InstanceShapeRadius"/>.</summary>
    internal static Vector4 PlacedShape(in SdfShapeGpu shape, in SdfInstance placed, in SdfInstanceGpu instance)
    {
        var (scale, whole) = (instance.Group.Z, instance.Group.W > 0.5f);
        return whole
            ? instance.Bounds
            : new Vector4(Vector3.Transform(new Vector3(shape.Bounds.X, shape.Bounds.Y, shape.Bounds.Z), placed.Transform),
                InstanceShapeRadius(in shape, in instance, scale, whole));
    }

    // What the last plan was made from, for the next to update rather than redo: each scene shape's
    // item; each instance's bounds; each item's and instance's cells on the grid _boxesOn; the
    // radii's sum and each instance's terms in it.
    private const int InstancePart = 1024;
    private bool _planned;

    /// <summary>Whether the last plan followed the one before, updating only what changed: then only
    /// <see cref="MovedItems"/> of its items differ from that plan's.</summary>
    internal bool Followed { get; private set; }

    /// <summary>Whether, besides, every instance kept its group, scale and bounds' radius.</summary>
    internal bool KeptGroups { get; private set; }

    /// <summary>Whether a shape every list keeps changed in the last plan, which then
    /// <see cref="Followed"/> the one before: every listed cell's pruning reads it.</summary>
    internal bool MovedKept { get; private set; }

    /// <summary>The items the last plan moved, if it <see cref="Followed"/> the one before.</summary>
    internal ReadOnlySpan<int> MovedItems => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_movedItems);

    /// <summary>Item <paramref name="i"/> as <see cref="CopyItems"/> hands it to the GPU.</summary>
    internal SdfGridItemGpu Item(int i) => new() { Sphere = _spheres[i], Entry = _entries[i], Blends = _blends[i] ? 1u : 0u };

    private int _plannedShapes = -1;
    private int _plannedInstances = -1;
    private int[] _itemOf = [];
    private readonly List<int> _movedItems = [];
    private (Vector3 Min, Vector3 Max)[] _instanceBounds = [];
    private long[] _itemCells = [];
    private long[] _instanceCells = [];
    private (Vector3 Origin, float Cell, float Guard, (int X, int Y, int Z) Dims)? _boxesOn;
    private double _sceneRadiusSum;
    private double _radiusSum;
    private long _instanceItems;
    private double _detailedRadiusSum;
    private long _detailedInstanceItems;
    private Vector4[] _radiusGroups = [];
    private float[] _radiusWholes = [];

    /// <summary>The items of the changed scene shapes again, as <see cref="Collect"/> makes them;
    /// which shapes are items, the kept ones, does not change while their bounds and operations do not.</summary>
    private void MoveItems(SdfShapeGpu[] packed, ReadOnlySpan<int> changedShapes)
    {
        foreach (var i in changedShapes)
        {
            var item = _itemOf[i];
            if (item < 0)
            {
                MovedKept = true;
                continue;
            }
            _spheres[item] = new Vector4(Center(in packed[i]), Reach(in packed[i]));
            _blends[item] = packed[i].Cull.X > 0f;
            _movedItems.Add(item);
        }
    }

    /// <summary>The bounds of instance <paramref name="k"/>'s shapes' grown spheres, placed.</summary>
    private static (Vector3 Min, Vector3 Max) InstanceBounds(SdfInstance[] placed, SdfInstanceGpu[] instances, SdfShapeGpu[] groupShapes, int k)
    {
        var bounds = (Min: new Vector3(float.PositiveInfinity), Max: new Vector3(float.NegativeInfinity));
        ref readonly var instance = ref instances[k];
        var (first, shapes) = ((int)instance.Group.X, (int)instance.Group.Y);
        for (var s = 0; s < shapes; s++)
        {
            var sphere = PlacedShape(in groupShapes[first + s], in placed[k], in instance);
            var center = new Vector3(sphere.X, sphere.Y, sphere.Z);
            bounds.Min = Vector3.Min(bounds.Min, center - new Vector3(sphere.W));
            bounds.Max = Vector3.Max(bounds.Max, center + new Vector3(sphere.W));
        }
        return bounds;
    }

    /// <summary>Whether the changed instances' terms in the radii's sum are each the last plan's:
    /// they kept their groups, scales and, for a group with an intersection, bounds' radii.</summary>
    /// <remarks>The scene's own items may change their radii, as blend margins do when copied shapes
    /// move: the GPU patches those, marking the cells of the old sphere and the new.</remarks>
    private bool SameGroups(SdfInstanceGpu[] instances, ReadOnlySpan<int> changedInstances)
    {
        foreach (var k in changedInstances)
        {
            if (!instances[k].Group.Equals(_radiusGroups[k])) return false;
            if (instances[k].Group.W > 0.5f && !instances[k].Bounds.W.Equals(_radiusWholes[k])) return false;
        }
        return true;
    }

    /// <summary>The radii of the instances' shapes summed in list order after the scene's, as
    /// Collect sums them, and each instance's terms kept for <see cref="SameGroups"/>.</summary>
    /// <remarks>An instance's group, and so whether it stands in, shows in its packed group's first
    /// shape and count, which <see cref="SameGroups"/> compares.</remarks>
    private void SumRadii(double sceneRadiusSum, SdfInstance[] placed, SdfInstanceGpu[] instances, int instanceCount, SdfShapeGpu[] groupShapes, ReadOnlySpan<bool> standInGroups)
    {
        if (_radiusGroups.Length < instanceCount)
        {
            _radiusGroups = new Vector4[Math.Max(instanceCount, _radiusGroups.Length * 2)];
            _radiusWholes = new float[_radiusGroups.Length];
        }
        double radiusSum = sceneRadiusSum, detailedSum = sceneRadiusSum;
        long instanceItems = 0, detailedItems = 0;
        for (var k = 0; k < instanceCount; k++)
        {
            ref readonly var instance = ref instances[k];
            var (first, shapes, scale, whole) = ((int)instance.Group.X, (int)instance.Group.Y, instance.Group.Z, instance.Group.W > 0.5f);
            var standsIn = StandsIn(placed[k].Group, standInGroups);
            for (var s = 0; s < shapes; s++)
            {
                var radius = InstanceShapeRadius(in groupShapes[first + s], in instance, scale, whole);
                radiusSum += radius;
                if (!standsIn) detailedSum += radius;
            }
            instanceItems += shapes;
            if (!standsIn) detailedItems += shapes;
            _radiusGroups[k] = instance.Group;
            _radiusWholes[k] = instance.Bounds.W;
        }
        (_sceneRadiusSum, _radiusSum, _instanceItems) = (sceneRadiusSum, radiusSum, instanceItems);
        (_detailedRadiusSum, _detailedInstanceItems) = (detailedSum, detailedItems);
    }

    /// <summary>A moving scene's grid box leaves this share of the items' bounds free on each side of
    /// every axis, so that items walking out from its edge cross it only now and then.</summary>
    /// <remarks>Measured on the benchmark's crowds with a hundredth of the figures walking at 1.4 m/s,
    /// an unpadded box moved with them on 48–77% of frames, each a build of the whole grid (#493).
    /// Past <see cref="MaxCells"/> the box's volume sizes the cells, so a padded box widens them by
    /// about the pad: a scene that has not moved in part, or has moved only inside its bounds, keeps
    /// its exact box.</remarks>
    private const float BoxPad = 0.02f;

    /// <summary>How far the cell width the items' sizes ask for may drift, as a share, from the one a
    /// moving scene's grid was sized from, before its cells are sized again.</summary>
    /// <remarks>Copied shapes that walk change their neighbours' blend margins, and with them the radii's
    /// sum, on most frames: compared to the bit, the copied crowd of 3,072 figures built its grid on
    /// 88–100% of frames (#493).</remarks>
    private const float CellDrift = 0.02f;

    // The box the last plan's grid was fitted to, and the cell width the items' sizes asked of it.
    private (Vector3 Min, Vector3 Max)? _box;
    private float _sizedCell;

    // The grid the plans are made on, whatever the items: a reference on another plan's grid, for tests.
    private (Vector3 Origin, float Cell, float Guard, (int X, int Y, int Z) Dims)? _plannedOn;

    /// <summary>Makes every plan from now on lay its items out on the grid of
    /// <paramref name="other"/>, for tests: a build on the grid a patched one has, to compare it with.</summary>
    internal void PlanOnGridOf(SdfGrid other) => _plannedOn = (other.Origin, other.Cell, other.Guard, other.Dims);

    /// <summary>The bounds and cell width to fit the grid to. A plan that does not follow the last
    /// fits the items' bounds and sizes exactly, as <see cref="Build(SdfShapeGpu[], int, ReadOnlySpan{Vector4}, ReadOnlySpan{uint}, SdfInstance[], ReadOnlySpan{bool})"/>
    /// does; one that follows it keeps the last box while the bounds lie inside it and within twice
    /// its pad of each side, else pads them by <see cref="BoxPad"/>, and keeps the last cell width
    /// while the sizes ask for one within <see cref="CellDrift"/> of it.</summary>
    /// <remarks>A scene that starts to move in part keeps its exact box until an item leaves it.</remarks>
    private (Vector3 Min, Vector3 Max, float Cell) Steady(bool follows, Vector3 min, Vector3 max, float cell)
    {
        if (!follows || _box is not { } box)
        {
            (_box, _sizedCell) = ((min, max), cell);
            return (min, max, cell);
        }
        if (MathF.Abs(cell / _sizedCell - 1f) < CellDrift) cell = _sizedCell;
        else _sizedCell = cell;
        if (!Holds(box, min, max))
        {
            var pad = Pad(min, max);
            box = (min - pad, max + pad);
            _box = box;
        }
        return (box.Min, box.Max, cell);
    }

    private static Vector3 Pad(Vector3 min, Vector3 max) => (max - min) * BoxPad + new Vector3(1e-3f);

    /// <summary>Whether bounds lie inside a box and within twice its pad of each of its sides: no
    /// looser than the box padded around them would be.</summary>
    private static bool Holds((Vector3 Min, Vector3 Max) box, Vector3 min, Vector3 max)
    {
        var (low, high) = (min - box.Min, box.Max - max);
        var inside = Vector3.Min(low, high);
        var loose = Vector3.Max(low, high);
        var room = 2f * Pad(box.Min, box.Max);
        return inside.X >= 0f && inside.Y >= 0f && inside.Z >= 0f && loose.X <= room.X && loose.Y <= room.Y && loose.Z <= room.Z;
    }

    /// <summary>The cells of every item's and instance shape's box of cells on
    /// <paramref name="grid"/>, as the GPU's count visits them: on the grid of the last count, only
    /// the moved items and changed instances counted again.</summary>
    private long Boxes((Vector3 Origin, float Cell, float Guard, (int X, int Y, int Z) Dims) grid, int sceneItems,
        SdfInstance[] placed, SdfInstanceGpu[] instances, int instanceCount, SdfShapeGpu[] groupShapes, ReadOnlySpan<int> changedInstances)
    {
        var (spheres, itemCells, instanceCells) = (_spheres, _itemCells, _instanceCells);
        if (_boxesOn == grid)
        {
            foreach (var i in _movedItems) itemCells[i] = ItemBoxes(spheres, i, grid);
            foreach (var k in changedInstances) instanceCells[k] = InstanceBoxes(placed, instances, groupShapes, k, grid);
        }
        else
        {
            Parallel.For(0, (sceneItems + 4095) / 4096, part =>
            {
                for (int i = part * 4096, end = Math.Min(sceneItems, i + 4096); i < end; i++) itemCells[i] = ItemBoxes(spheres, i, grid);
            });
            Parallel.For(0, (instanceCount + InstancePart - 1) / InstancePart, part =>
            {
                for (int k = part * InstancePart, end = Math.Min(instanceCount, k + InstancePart); k < end; k++)
                    instanceCells[k] = InstanceBoxes(placed, instances, groupShapes, k, grid);
            });
            _boxesOn = grid;
        }
        long total = 0;
        for (var i = 0; i < sceneItems; i++) total += itemCells[i];
        for (var k = 0; k < instanceCount; k++) total += instanceCells[k];
        return total;
    }

    /// <summary>The cells of the boxes of instance <paramref name="k"/>'s shapes. The GPU carries
    /// each center into the world its own way, a rounding apart: the reach here is a little wider,
    /// so the bound holds whichever way it rounds.</summary>
    private static long InstanceBoxes(SdfInstance[] placed, SdfInstanceGpu[] instances, SdfShapeGpu[] groupShapes, int k,
        (Vector3 Origin, float Cell, float Guard, (int X, int Y, int Z) Dims) grid)
    {
        var (origin, cell, guard, dims) = grid;
        long sum = 0;
        ref readonly var instance = ref instances[k];
        var (first, shapes) = ((int)instance.Group.X, (int)instance.Group.Y);
        for (var s = 0; s < shapes; s++)
        {
            var sphere = PlacedShape(in groupShapes[first + s], in placed[k], in instance);
            var center = new Vector3(sphere.X, sphere.Y, sphere.Z);
            var reach = (sphere.W + guard) * 1.0001f + 1e-4f;
            var low = Vector3.Max((center - new Vector3(reach) - origin) / cell, Vector3.Zero);
            var high = (center + new Vector3(reach) - origin) / cell;
            long x = Math.Max(0, Math.Min((int)high.X, dims.X - 1) - (int)low.X + 1);
            long y = Math.Max(0, Math.Min((int)high.Y, dims.Y - 1) - (int)low.Y + 1);
            long z = Math.Max(0, Math.Min((int)high.Z, dims.Z - 1) - (int)low.Z + 1);
            sum += x * y * z;
        }
        return sum;
    }

    /// <summary>The cells of the box of item <paramref name="i"/>.</summary>
    private static long ItemBoxes(Vector4[] spheres, int i, (Vector3 Origin, float Cell, float Guard, (int X, int Y, int Z) Dims) grid)
    {
        var (origin, cell, guard, dims) = grid;
        var sphere = spheres[i];
        var center = new Vector3(sphere.X, sphere.Y, sphere.Z);
        var reach = sphere.W + guard;
        var low = Vector3.Max((center - new Vector3(reach) - origin) / cell, Vector3.Zero);
        var high = (center + new Vector3(reach) - origin) / cell;
        long x = Math.Max(0, Math.Min((int)high.X, dims.X - 1) - (int)low.X + 1);
        long y = Math.Max(0, Math.Min((int)high.Y, dims.Y - 1) - (int)low.Y + 1);
        long z = Math.Max(0, Math.Min((int)high.Z, dims.Z - 1) - (int)low.Z + 1);
        return x * y * z;
    }

    /// <summary>The bounded items <see cref="PlanGpu"/> collected, in fold order, for the GPU.</summary>
    internal void CopyItems(Span<SdfGridItemGpu> items)
    {
        for (var i = 0; i < _items; i++)
            items[i] = new SdfGridItemGpu { Sphere = _spheres[i], Entry = _entries[i], Blends = _blends[i] ? 1u : 0u };
    }

    /// <summary>Whether <see cref="Prune"/> has run on the grid since it was last built.</summary>
    public bool Pruned { get; private set; } = true;

    /// <summary>Shortens every listed cell's list in place to what its fold needs within the cell
    /// (Barbier et al., "Lipschitz Pruning", EG 2025, for a fold in list order). The fold is unchanged
    /// everywhere in the cell, for distance and material alike, so the renderer runs it on a scene
    /// that has stood still for a frame: a scene that moves every frame never pays for it.</summary>
    /// <remarks>
    /// <para>Every shape is 1-Lipschitz, so within a cell it lies within R of its distance at the
    /// center, R the cell's half-diagonal. The polynomial blends equal their hard operations once
    /// their operands are a blend radius apart. Walking the list with an interval for the fold so
    /// far, a union shape a blend radius above the fold's upper bound changes it nowhere and is
    /// dropped; one a blend radius below its lower bound is the whole fold, so everything before it
    /// is dropped; a subtraction that never comes within a blend radius of carving, and an
    /// intersection the cell lies deep inside, are dropped.</para>
    /// <para>An instance's run folds the same way in the instance's space, where the radius is R over
    /// its scale, and unions hard after the scene: a run never below the fold is dropped whole, and
    /// one below it throughout the cell drops everything before it.</para>
    /// <para>Cells keep their records' clearance and blend flag, which still hold for the shorter lists.</para>
    /// </remarks>
    /// <param name="cancel">Stops the pruning between slabs of cells; a stopped grid is left partly
    /// pruned, every list still exact, and <see cref="Pruned"/> false.</param>
    public void Prune(SdfShapeGpu[] shapes, SdfInstanceGpu[] instances, SdfShapeGpu[] groupShapes, CancellationToken cancel = default)
    {
        if (Pruned) return;
        var dims = Dims;
        if (dims.X == 0)
        {
            Pruned = true;
            return;
        }
        var keptStart = _data[10];
        var radius = Cell * 0.8660254f * 1.0001f + 1e-5f;
        var (origin, cell, data) = (Origin, Cell, _data);
        Parallel.For(0, dims.Z, (z, loop) =>
        {
            if (cancel.IsCancellationRequested)
            {
                loop.Stop();
                return;
            }
            for (var y = 0; y < dims.Y; y++)
            for (var x = 0; x < dims.X; x++)
            {
                var record = HeaderUints + CellUints * (x + dims.X * (y + dims.Y * z));
                var start = (int)data[record];
                // Empty cells share the kept list, which every ray outside the grid folds too.
                if ((uint)start == keptStart) continue;
                var center = origin + (new Vector3(x, y, z) + new Vector3(0.5f)) * cell;
                data[record + 1] = (uint)PruneList(data, start, (int)data[record + 1], center, radius, shapes, instances, groupShapes);
            }
        });
        Pruned = !cancel.IsCancellationRequested;
    }

    /// <summary>Tolerance on the pruning's comparisons, for the rounding of the evaluations at the center.</summary>
    private const float PruneSlack = 1e-5f;

    private static int PruneList(uint[] data, int start, int length, Vector3 center, float radius,
        SdfShapeGpu[] shapes, SdfInstanceGpu[] instances, SdfShapeGpu[] groupShapes)
    {
        float low = SdfMath.Far, high = SdfMath.Far;
        var kept = 0;
        var n = 0;
        while (n < length)
        {
            var entry = data[start + n];
            if (entry < InstanceBit)
            {
                n++;
                if (Keeps(in shapes[(int)entry], center, radius, ref low, ref high, out var restarts))
                {
                    if (restarts) kept = 0;
                    data[start + kept++] = entry;
                }
                continue;
            }

            // A run: one instance's shapes, folded in its space and unioned hard after the rest.
            var instance = (int)((entry - InstanceBit) >> InstanceShapeBits);
            ref readonly var placed = ref instances[instance];
            var (first, scale) = ((int)placed.Group.X, placed.Group.Z);
            var local = Vector3.Transform(center, placed.WorldToLocal);
            var localRadius = radius / scale;
            float runLow = SdfMath.Far, runHigh = SdfMath.Far;
            var runStart = kept;
            for (; n < length; n++)
            {
                var member = data[start + n];
                if (member < InstanceBit || (int)((member - InstanceBit) >> InstanceShapeBits) != instance) break;
                if (Keeps(in groupShapes[first + (int)(member & ((1u << InstanceShapeBits) - 1u))], local, localRadius, ref runLow, ref runHigh, out var restarts))
                {
                    if (restarts) kept = runStart;
                    data[start + kept++] = member;
                }
            }
            if (kept == runStart || runLow >= SdfMath.Far)
            {
                kept = runStart;
                continue;
            }
            float worldLow = runLow * scale, worldHigh = runHigh * scale;
            if (high < SdfMath.Far && worldLow >= high + PruneSlack)
            {
                kept = runStart;
                continue;
            }
            if (low < SdfMath.Far && worldHigh <= low - PruneSlack && runStart > 0)
            {
                Array.Copy(data, start + runStart, data, start, kept - runStart);
                kept -= runStart;
            }
            low = MathF.Min(low, worldLow);
            high = MathF.Min(high, worldHigh);
        }
        return kept;
    }

    /// <summary>Whether a fold whose value within the cell lies in [low, high] needs
    /// <paramref name="shape"/>, and the fold's interval after it; <paramref name="restarts"/> when the
    /// shape is the whole fold throughout the cell, so that nothing before it is needed.</summary>
    private static bool Keeps(in SdfShapeGpu shape, Vector3 center, float radius, ref float low, ref float high, out bool restarts)
    {
        restarts = false;
        var d = SdfMath.Primitive((SdfShapeKind)shape.Params.X, Vector3.Transform(center, shape.WorldToLocal), shape.Size) * shape.Params.W;
        float l = d - radius, u = d + radius, k = shape.Params.Z;
        var operation = (SdfOperation)shape.Params.Y;
        switch (operation)
        {
            case SdfOperation.Subtraction:
                // Nothing to carve yet, or -d stays a blend radius below the fold: max(F, -d) is F.
                if (low >= SdfMath.Far || -l <= low - k - PruneSlack) return false;
                (low, high) = (SdfMath.Combine(operation, low, u, k, out _), SdfMath.Combine(operation, high, l, k, out _));
                return true;
            case SdfOperation.Intersection:
                // Nothing to clip yet, or the cell lies a blend radius inside: max(F, d) is F.
                if (low >= SdfMath.Far || u <= low - k - PruneSlack) return false;
                (low, high) = (SdfMath.Combine(operation, low, l, k, out _), SdfMath.Combine(operation, high, u, k, out _));
                return true;
            default:
                if (high < SdfMath.Far && l >= high + k + PruneSlack) return false;
                restarts = low >= SdfMath.Far || u <= low - k - PruneSlack;
                (low, high) = (SdfMath.Combine(operation, low, l, k, out _), SdfMath.Combine(operation, high, u, k, out _));
                return true;
        }
    }

    /// <summary>Whether the counted cells' records and lists, each listed cell's merged with the
    /// kept shapes, fit in <see cref="MaxUints"/>.</summary>
    private bool Fits(int cells)
    {
        long total = HeaderUints + (long)CellUints * cells + _kept.Count;
        for (var c = 0; c < cells; c++)
            if (_counts[c] > 0) total += _counts[c] + _kept.Count;
        return total <= MaxUints;
    }

    /// <summary>Counts or places the items of one slab of cells along z.</summary>
    private void Slab((Vector3 Origin, float Cell, float Guard, (int X, int Y, int Z) Dims) grid, int slab, int slabs, bool count)
    {
        var zFrom = slab * grid.Dims.Z / slabs;
        var zTo = (slab + 1) * grid.Dims.Z / slabs;
        for (var item = 0; item < _items; item++) Visit(item, grid.Origin, grid.Cell, grid.Guard, grid.Dims, count, zFrom, zTo);
    }

    /// <summary>Writes cell <paramref name="c"/>'s record and its list merged with the kept shapes,
    /// in fold order.</summary>
    private void Record(int c, int keptStart, int cellsStart, float cell, float guard)
    {
        var record = cellsStart + CellUints * c;
        var length = _counts[c];
        if (length == 0)
        {
            _data[record] = (uint)keptStart;
            _data[record + 1] = (uint)_kept.Count;
            _data[record + 2] = 0;
            _data[record + 3] = BitConverter.SingleToUInt32Bits(guard + (_distance[c] - 1) * cell);
            return;
        }
        var at = _starts[c];
        var blends = false;
        int a = _offsets[c], aEnd = a + length, b = 0;
        while (a < aEnd || b < _kept.Count)
        {
            if (b >= _kept.Count || (a < aEnd && _entries[_local[a]] < (uint)_kept[b]))
            {
                blends |= _blends[_local[a]];
                _data[at++] = _entries[_local[a++]];
            }
            else
            {
                _data[at++] = (uint)_kept[b++];
            }
        }
        _data[record] = (uint)_starts[c];
        _data[record + 1] = (uint)(at - _starts[c]);
        _data[record + 2] = blends ? 1u : 0u;
        _data[record + 3] = BitConverter.SingleToUInt32Bits(guard);
    }

    private static float Reach(in SdfShapeGpu shape) => shape.Bounds.W + shape.Cull.X;

    private static Vector3 Center(in SdfShapeGpu shape) => new(shape.Bounds.X, shape.Bounds.Y, shape.Bounds.Z);

    /// <summary>The cells an item's grown bounds come within the guard of: counted, or placed.</summary>
    private void Visit(int item, Vector3 origin, float cell, float guard, (int X, int Y, int Z) dims, bool count, int zFrom, int zTo)
    {
        var sphere = _spheres[item];
        var center = new Vector3(sphere.X, sphere.Y, sphere.Z);
        var reach = sphere.W + guard;
        var low = Vector3.Max((center - new Vector3(reach) - origin) / cell, Vector3.Zero);
        var high = (center + new Vector3(reach) - origin) / cell;
        int x0 = (int)low.X, y0 = (int)low.Y, z0 = Math.Max((int)low.Z, zFrom);
        int x1 = Math.Min((int)high.X, dims.X - 1), y1 = Math.Min((int)high.Y, dims.Y - 1), z1 = Math.Min(Math.Min((int)high.Z, dims.Z - 1), zTo - 1);
        for (var z = z0; z <= z1; z++)
        for (var y = y0; y <= y1; y++)
        for (var x = x0; x <= x1; x++)
        {
            // The nearest point of the cell to the center, against the grown reach.
            var boxMin = origin + new Vector3(x, y, z) * cell;
            var nearest = Vector3.Clamp(center, boxMin, boxMin + new Vector3(cell));
            if (Vector3.DistanceSquared(nearest, center) > reach * reach) continue;
            var c = x + dims.X * (y + dims.Y * z);
            if (!count) _local[_offsets[c] + _counts[c]] = item;
            _counts[c]++;
        }
    }

    /// <summary>Empty cells count their clearance by the cells to the nearest listed one, up to this
    /// many; past it, as if that many: rays in very open space take a few more steps.</summary>
    private const int MaxClearCells = 15;

    private int[] _scratch = [];

    /// <summary>Each cell's distance, in cells and measured as the largest of the three axes, to the
    /// nearest cell with shapes, at most <see cref="MaxClearCells"/> + 1: zero for those, at least
    /// one for the rest.</summary>
    /// <remarks>The largest of three offsets separates into one pass an axis: the distance along x
    /// in a row, then along y and along z the least over a window of the larger of the offset and
    /// the last pass's distance there. Each pass runs its lines in parallel.</remarks>
    private void Distances((int X, int Y, int Z) dims, int cells)
    {
        const int Cap = MaxClearCells + 1;
        if (_scratch.Length < cells) _scratch = new int[_distance.Length];
        var counts = _counts;
        var distance = _distance;
        var scratch = _scratch;
        var (sizeX, sizeY, sizeZ) = dims;

        Parallel.For(0, sizeY * sizeZ, row =>
        {
            var start = row * sizeX;
            var last = Cap;
            for (var x = 0; x < sizeX; x++)
            {
                last = counts[start + x] > 0 ? 0 : Math.Min(last + 1, Cap);
                scratch[start + x] = last;
            }
            last = Cap;
            for (var x = sizeX - 1; x >= 0; x--)
            {
                last = counts[start + x] > 0 ? 0 : Math.Min(last + 1, Cap);
                scratch[start + x] = Math.Min(scratch[start + x], last);
            }
        });
        // Along y: a line for each x and z.
        Parallel.For(0, sizeX * sizeZ, line =>
            Window(scratch, distance, line % sizeX + sizeX * sizeY * (line / sizeX), sizeX, sizeY));
        // Along z: a line for each x and y, which number the cells of the first layer.
        Parallel.For(0, sizeX * sizeY, line => Window(distance, scratch, line, sizeX * sizeY, sizeZ));
        Array.Copy(scratch, distance, cells);

        static void Window(int[] from, int[] to, int start, int stride, int length)
        {
            for (var p = 0; p < length; p++)
            {
                var best = Cap;
                var high = Math.Min(length - 1, p + MaxClearCells);
                for (var q = Math.Max(0, p - MaxClearCells); q <= high; q++)
                    best = Math.Min(best, Math.Max(Math.Abs(p - q), from[start + q * stride]));
                to[start + p * stride] = best;
            }
        }
    }

    private void Header(Vector3 origin, float cell, float guard, (int X, int Y, int Z) dims, int keptStart)
    {
        Array.Clear(_data, 0, HeaderUints);
        _data[0] = (uint)dims.X;
        _data[1] = (uint)dims.Y;
        _data[2] = (uint)dims.Z;
        _data[3] = (uint)_kept.Count;
        _data[4] = BitConverter.SingleToUInt32Bits(origin.X);
        _data[5] = BitConverter.SingleToUInt32Bits(origin.Y);
        _data[6] = BitConverter.SingleToUInt32Bits(origin.Z);
        _data[7] = BitConverter.SingleToUInt32Bits(cell);
        _data[8] = BitConverter.SingleToUInt32Bits(guard);
        _data[10] = (uint)keptStart;
        Origin = origin;
        Cell = cell;
        Guard = guard;
        Dims = dims;
    }

    private void Ensure(int length)
    {
        if (_data.Length < length) _data = new uint[Math.Max(length, _data.Length * 2)];
    }
}
