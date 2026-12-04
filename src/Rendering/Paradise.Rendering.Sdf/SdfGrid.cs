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
    public void Build(SdfShapeGpu[] packed, int count, ReadOnlySpan<Vector4> instanceSpheres = default, ReadOnlySpan<uint> instanceEntries = default)
    {
        var shapes = packed.AsSpan(0, count);
        _kept.Clear();
        var bounded = count + instanceSpheres.Length;
        if (_spheres.Length < bounded)
        {
            _spheres = new Vector4[Math.Max(bounded, _spheres.Length * 2)];
            _entries = new uint[_spheres.Length];
            _blends = new bool[_spheres.Length];
        }
        _items = 0;
        var radiusSum = 0.0;
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        void Add(Vector3 center, float reach, uint entry, bool blends)
        {
            _spheres[_items] = new Vector4(center, reach);
            _entries[_items] = entry;
            _blends[_items] = blends;
            _items++;
            radiusSum += reach;
            min = Vector3.Min(min, center - new Vector3(reach));
            max = Vector3.Max(max, center + new Vector3(reach));
        }
        for (var i = 0; i < shapes.Length; i++)
        {
            if (shapes[i].Cull.Y >= 0.5f || !(shapes[i].Bounds.W < 1e29f))
                _kept.Add(i);
            else
                Add(Center(in shapes[i]), Reach(in shapes[i]), (uint)i, shapes[i].Cull.X > 0f);
        }
        // An instance unions hard with the scene: no plane blends toward it.
        for (var k = 0; k < instanceSpheres.Length; k++)
            Add(new Vector3(instanceSpheres[k].X, instanceSpheres[k].Y, instanceSpheres[k].Z), instanceSpheres[k].W, instanceEntries[k], false);

        if (_items == 0)
        {
            Ensure(HeaderUints + _kept.Count);
            Header(default, 0f, 0f, (0, 0, 0), HeaderUints);
            for (var k = 0; k < _kept.Count; k++) _data[HeaderUints + k] = (uint)_kept[k];
            Length = HeaderUints + _kept.Count;
            return;
        }

        // Cells narrower than an item's grown bounds, so that a cell lists a few items.
        var meanDiameter = (float)(2.0 * radiusSum / _items);
        var cell = CellPerDiameter * meanDiameter;
        var guard = cell * GuardPerCell;
        Vector3 origin;
        (int X, int Y, int Z) dims;
        int cells, slabs;
        (Vector3 Origin, float Cell, float Guard, (int X, int Y, int Z) Dims) grid;
        while (true)
        {
            while (true)
            {
                origin = min - new Vector3(guard);
                var size = max - min + new Vector3(2f * guard);
                dims = (Math.Max(1, (int)MathF.Ceiling(size.X / cell)), Math.Max(1, (int)MathF.Ceiling(size.Y / cell)),
                    Math.Max(1, (int)MathF.Ceiling(size.Z / cell)));
                if ((long)dims.X * dims.Y * dims.Z <= MaxCells) break;
                cell *= 1.25f;
                guard = cell * GuardPerCell;
            }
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
            if (Fits(cells) || cells == 1) break;
            cell *= 1.25f;
            guard = cell * GuardPerCell;
        }
        var layer = dims.X * dims.Y;

        _offsets[0] = 0;
        for (var c = 0; c < cells; c++) _offsets[c + 1] = _offsets[c] + _counts[c];
        var placed = _offsets[cells];
        if (_local.Length < placed) _local = new int[Math.Max(placed, _local.Length * 2)];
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
