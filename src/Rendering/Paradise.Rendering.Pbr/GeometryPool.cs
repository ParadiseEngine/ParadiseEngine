namespace Paradise.Rendering.Pbr;

/// <summary>Where a pooled primitive's geometry lies: its page's buffers and its ranges in them.</summary>
/// <param name="BaseVertex">The primitive's first vertex in the page, an indirect draw's base vertex.</param>
/// <param name="FirstIndex">The primitive's first index in the page, an indirect draw's first index.</param>
internal readonly record struct PooledGeometry(
    int Page, BufferHandle Vertices, ulong VertexPageBytes, BufferHandle Indices, ulong IndexPageBytes,
    uint BaseVertex, uint VertexCount, uint FirstIndex, uint IndexCount);

/// <summary>Shared vertex and index buffers rigid primitives are uploaded into, so that one multi-draw call can draw
/// many primitives: every draw of such a call has to share the vertex and index buffers it reads.</summary>
/// <remarks>Pages are allocated as needed and never move a primitive; ranges are first-fit and coalesce when freed.
/// Offsets are whole vertices and indices, so a pooled primitive draws with a base vertex and first index.</remarks>
internal sealed class GeometryPool(IRenderer renderer, int floatsPerVertex) : IDisposable
{
    /// <summary>The smallest page, in vertices; a larger primitive gets a page of its own size.</summary>
    public const uint PageVertices = 1u << 18;

    public const uint PageIndices = 1u << 20;

    private sealed class Page(BufferHandle vertices, uint vertexCapacity, BufferHandle indices, uint indexCapacity)
    {
        public BufferHandle Vertices { get; } = vertices;
        public BufferHandle Indices { get; } = indices;
        public RangeAllocator VertexRanges { get; } = new(vertexCapacity);
        public RangeAllocator IndexRanges { get; } = new(indexCapacity);
    }

    private readonly List<Page> _pages = [];
    private readonly uint _vertexBytes = (uint)floatsPerVertex * sizeof(float);

    public int PageCount => _pages.Count;

    /// <summary>Uploads <paramref name="vertices"/> and <paramref name="indices"/> into the first page with room for both.</summary>
    public PooledGeometry Add(ReadOnlySpan<float> vertices, ReadOnlySpan<uint> indices)
    {
        var vertexCount = (uint)(vertices.Length / (_vertexBytes / sizeof(float)));
        var indexCount = (uint)indices.Length;
        for (var p = 0; p <= _pages.Count; p++)
        {
            if (p == _pages.Count) _pages.Add(CreatePage(Math.Max(PageVertices, vertexCount), Math.Max(PageIndices, indexCount)));
            var page = _pages[p];
            if (!page.VertexRanges.TryAllocate(Math.Max(1u, vertexCount), out var baseVertex)) continue;
            if (!page.IndexRanges.TryAllocate(Math.Max(1u, indexCount), out var firstIndex))
            {
                page.VertexRanges.Free(baseVertex, Math.Max(1u, vertexCount));
                continue;
            }
            if (!vertices.IsEmpty) renderer.UpdateBuffer(page.Vertices, (ulong)baseVertex * _vertexBytes, vertices);
            if (!indices.IsEmpty) renderer.UpdateBuffer(page.Indices, (ulong)firstIndex * sizeof(uint), indices);
            return new PooledGeometry(p, page.Vertices, (ulong)page.VertexRanges.Capacity * _vertexBytes,
                page.Indices, (ulong)page.IndexRanges.Capacity * sizeof(uint), baseVertex, vertexCount, firstIndex, indexCount);
        }
        throw new InvalidOperationException("Unreachable: a new page always has room.");
    }

    public void Free(in PooledGeometry geometry)
    {
        var page = _pages[geometry.Page];
        page.VertexRanges.Free(geometry.BaseVertex, Math.Max(1u, geometry.VertexCount));
        page.IndexRanges.Free(geometry.FirstIndex, Math.Max(1u, geometry.IndexCount));
    }

    private Page CreatePage(uint vertexCapacity, uint indexCapacity)
    {
        var vertices = renderer.CreateBuffer(new BufferDesc("PbrPooledVertices", (ulong)vertexCapacity * _vertexBytes,
            BufferUsage.Vertex | BufferUsage.CopyDst));
        try
        {
            var indices = renderer.CreateBuffer(new BufferDesc("PbrPooledIndices", (ulong)indexCapacity * sizeof(uint),
                BufferUsage.Index | BufferUsage.CopyDst));
            return new Page(vertices, vertexCapacity, indices, indexCapacity);
        }
        catch
        {
            renderer.DestroyBuffer(vertices);
            throw;
        }
    }

    public void Dispose()
    {
        var cleanup = new ResourceCleanup();
        foreach (var page in _pages)
        {
            cleanup.Release(page.Vertices, renderer.DestroyBuffer);
            cleanup.Release(page.Indices, renderer.DestroyBuffer);
        }
        _pages.Clear();
        cleanup.ThrowIfFailed();
    }
}

/// <summary>First-fit ranges of one buffer, in elements, merged with their neighbours when freed.</summary>
internal sealed class RangeAllocator(uint capacity)
{
    private readonly List<(uint Start, uint Count)> _free = [(0, capacity)];

    public uint Capacity { get; } = capacity;

    /// <summary>Elements no range holds.</summary>
    public uint FreeCount
    {
        get
        {
            uint total = 0;
            foreach (var (_, count) in _free) total += count;
            return total;
        }
    }

    public bool TryAllocate(uint count, out uint start)
    {
        for (var i = 0; i < _free.Count; i++)
        {
            var range = _free[i];
            if (range.Count < count) continue;
            start = range.Start;
            if (range.Count == count) _free.RemoveAt(i);
            else _free[i] = (range.Start + count, range.Count - count);
            return true;
        }
        start = 0;
        return false;
    }

    public void Free(uint start, uint count)
    {
        var at = 0;
        while (at < _free.Count && _free[at].Start < start) at++;
        _free.Insert(at, (start, count));
        if (at + 1 < _free.Count && _free[at].Start + _free[at].Count == _free[at + 1].Start)
        {
            _free[at] = (_free[at].Start, _free[at].Count + _free[at + 1].Count);
            _free.RemoveAt(at + 1);
        }
        if (at > 0 && _free[at - 1].Start + _free[at - 1].Count == _free[at].Start)
        {
            _free[at - 1] = (_free[at - 1].Start, _free[at - 1].Count + _free[at].Count);
            _free.RemoveAt(at);
        }
    }
}
