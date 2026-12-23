using System.Runtime.CompilerServices;

namespace Paradise.Rendering.Pbr;

/// <summary>Rows of instance records for passes that draw many views in one frame, in storage buffers that never pass
/// what a storage binding holds.</summary>
/// <remarks>Rows are taken while the graph records, when how many a frame needs is not known yet. Each page is a buffer
/// of its own that is never replaced, so a bind group already recorded stays valid; when the pages are full another is
/// added, twice the last one's size up to <see cref="PageBytes"/>. Pages are kept between frames, so what they hold
/// follows what frames draw. Reserving the worst case instead, every caster in every view, passed the binding limit in
/// scenes that drew a hundredth of it, and the device refused the whole frame (#583).</remarks>
internal sealed class InstancePages<T>(IRenderer renderer, string name) : IDisposable where T : unmanaged
{
    /// <summary>WebGPU's default <c>maxStorageBufferBindingSize</c>, the limit the renderer's devices run at.</summary>
    public const long MaxPageBytes = 128L << 20;

    private sealed class Page(BufferHandle buffer, int capacity)
    {
        public readonly BufferHandle Buffer = buffer;
        public readonly T[] Staging = new T[capacity];
        public readonly List<(BindGroupLayoutDesc Layout, BindGroupHandle Group)> Groups = [];
        public int Count;
    }

    private readonly List<Page> _pages = [];
    private int _current;

    /// <summary>The most a page takes: <see cref="MaxPageBytes"/>, unless a test lowers it before the first row.</summary>
    public long PageBytes { get; set; } = MaxPageBytes;

    public int PageCount => _pages.Count;

    private int MaxRows => (int)Math.Max(PageBytes / Unsafe.SizeOf<T>(), 1);

    /// <summary>Starts a frame: every row is free again.</summary>
    public void Clear()
    {
        foreach (var page in _pages) page.Count = 0;
        _current = 0;
    }

    /// <summary>The next <paramref name="count"/> rows, all in one page; fewer where no page may hold as many, and the
    /// caller asks again for the rest.</summary>
    /// <param name="first">The first row's index in the page <see cref="Group"/> binds.</param>
    public Span<T> Take(int count, out int first)
    {
        count = Math.Min(count, MaxRows);
        while (_current < _pages.Count && _pages[_current].Staging.Length - _pages[_current].Count < count) _current++;
        if (_current == _pages.Count) _pages.Add(CreatePage(count));
        var page = _pages[_current];
        first = page.Count;
        page.Count += count;
        return page.Staging.AsSpan(first, count);
    }

    /// <summary>A group binding the page the last <see cref="Take"/> gave rows of, under <paramref name="layout"/>'s one entry.</summary>
    public BindGroupHandle Group(BindGroupLayoutDesc layout)
    {
        var page = _pages[_current];
        foreach (var (known, existing) in page.Groups)
            if (ReferenceEquals(known, layout)) return existing;
        var group = renderer.CreateBindGroup(new BindGroupDesc(name, layout, new[]
        {
            BindGroupEntryDesc.ForBuffer(layout.Entries[0].Binding, page.Buffer, 0, (ulong)page.Staging.Length * (ulong)Unsafe.SizeOf<T>()),
        }));
        page.Groups.Add((layout, group));
        return group;
    }

    public void Upload()
    {
        foreach (var page in _pages)
            if (page.Count > 0) renderer.UpdateBuffer<T>(page.Buffer, 0, page.Staging.AsSpan(0, page.Count));
    }

    private Page CreatePage(int rows)
    {
        var capacity = _pages.Count == 0 ? DrawBufferCapacity.Initial : (long)_pages[^1].Staging.Length * 2;
        while (capacity < rows) capacity *= 2;
        var size = (int)Math.Min(capacity, MaxRows);
        return new Page(renderer.CreateBuffer(new BufferDesc(name, (ulong)size * (ulong)Unsafe.SizeOf<T>(),
            BufferUsage.Storage | BufferUsage.CopyDst)), size);
    }

    public void Dispose()
    {
        foreach (var page in _pages)
        {
            foreach (var (_, group) in page.Groups) renderer.DestroyBindGroup(group);
            renderer.DestroyBuffer(page.Buffer);
        }
        _pages.Clear();
    }
}

/// <summary><see cref="InstancePages{T}"/> for draws made one at a time: uniform slots bound at a dynamic offset.</summary>
internal sealed class DrawRingPages(IRenderer renderer, string name, BindGroupLayoutDesc layout, uint uniformBytes) : IDisposable
{
    /// <summary>Slots of the largest page: 16 MiB at the usual 256-byte stride.</summary>
    public const int MaxPageSlots = 1 << 16;

    private readonly List<(DrawRing Ring, int Slots)> _pages = [];
    private readonly int _stride = (int)renderer.UniformBufferOffsetAlignment;
    private int _current;
    private int _count;

    /// <summary>The most slots a page takes: <see cref="MaxPageSlots"/>, unless a test lowers it before the first slot.</summary>
    public int PageSlots { get; set; } = MaxPageSlots;

    public int PageCount => _pages.Count;

    /// <summary>Starts a frame: every slot is free again.</summary>
    public void Clear()
    {
        _current = 0;
        _count = 0;
    }

    /// <summary>The next slot's bytes, and the group and dynamic offset that bind it.</summary>
    public Span<byte> Take(out BindGroupHandle group, out uint offset)
    {
        if (_current < _pages.Count && _count == _pages[_current].Slots)
        {
            _current++;
            _count = 0;
        }
        if (_current == _pages.Count)
        {
            var slots = Math.Min(_pages.Count == 0 ? DrawBufferCapacity.Initial : _pages[^1].Slots * 2, PageSlots);
            var ring = new DrawRing(renderer, name, layout, uniformBytes);
            ring.EnsureCapacity(slots);
            _pages.Add((ring, slots));
        }
        var page = _pages[_current].Ring;
        var start = _count++ * _stride;
        group = page.Group;
        offset = (uint)start;
        return page.Staging.AsSpan(start, _stride);
    }

    public void Upload()
    {
        for (var i = 0; i <= _current && i < _pages.Count; i++)
        {
            var (ring, slots) = _pages[i];
            var used = i < _current ? slots : _count;
            if (used > 0) renderer.UpdateBuffer<byte>(ring.Buffer, 0, ring.Staging.AsSpan(0, used * _stride));
        }
    }

    public void Dispose()
    {
        foreach (var (ring, _) in _pages) ring.Dispose();
        _pages.Clear();
    }
}
