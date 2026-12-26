using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Paradise.Rendering.Pbr;

/// <summary>Slots of a table that frames in flight read by index: one freed is taken again only after
/// <see cref="ReuseDelayFrames"/> more frames were submitted.</summary>
/// <remarks>A backend keeps at most four frames unfinished, so by then every frame that could read the slot's old content
/// has passed. Slots that wait count against <paramref name="capacity"/> and not against <paramref name="mostLive"/>, so a
/// table with more slots than it lets live has room for what replaces a set released a moment before.</remarks>
internal sealed class RetiringSlots(int capacity, int mostLive = int.MaxValue)
{
    public const int ReuseDelayFrames = 4;

    private readonly Queue<(int Slot, ulong Frame)> _retiring = new();
    private readonly Stack<int> _free = new();
    private int _next;

    /// <summary>Slots taken and not released.</summary>
    public int Live { get; private set; }

    /// <summary>Released slots still waiting for the frames that could read them.</summary>
    public int Retiring => _retiring.Count;

    /// <summary>One past the highest slot ever taken.</summary>
    public int HighWater => _next;

    public int Capacity => capacity;

    /// <summary>A slot no frame still reads, or false when as many are live as may be, or every slot is live or waiting.</summary>
    /// <param name="frame">Frames submitted so far.</param>
    public bool TryTake(ulong frame, out int slot)
    {
        slot = -1;
        if (Live >= mostLive) return false;
        while (_retiring.TryPeek(out var retired) && frame >= retired.Frame + ReuseDelayFrames) _free.Push(_retiring.Dequeue().Slot);
        if (!_free.TryPop(out slot))
        {
            if (_next == capacity) return false;
            slot = _next++;
        }
        Live++;
        return true;
    }

    /// <param name="frame">Frames submitted so far: the last that could read the slot.</param>
    public void Release(int slot, ulong frame)
    {
        _retiring.Enqueue((slot, frame));
        Live--;
    }
}

/// <summary>Every material's record in one storage buffer and their textures in one bindless table, which the GPU-driven
/// path's record programs read (<c>Common/material.slang</c>, #604), so that one multi-draw spans materials.</summary>
/// <remarks>Exists only where <see cref="IRenderer.SupportsBindless"/>. A material keeps its record's index for its life; a
/// released record or texture slot is reused only after the frames that could read it have passed
/// (<see cref="RetiringSlots"/>). <see cref="MaxRecords"/> is the design size: a material past it, or whose textures the
/// table has no slot for, keeps its bind group alone. The table has twice as many record slots as it lets live, so that a
/// whole set of materials released and replaced between two frames, a level's say, finds records while the old slots wait.</remarks>
internal sealed class MaterialTable : IDisposable
{
    /// <summary>The most materials the table holds at once.</summary>
    public const int MaxRecords = 4096;

    /// <summary>Record slots: the live ones and as many again for those that wait to be reused.</summary>
    public const int RecordSlots = MaxRecords * 2;

    /// <summary>Textures a record names: the stock five, then <see cref="PbrMaterialTextures.Extended"/>'s in their order.</summary>
    public const int TexturesPerRecord = 5 + PbrMaterialTextures.ExtendedSlotCount;

    private const int InitialRecords = 64;
    private const uint RecordBinding = 0;
    private const uint SamplerBinding = 2;
    private const uint TextureBinding = 63;

    private readonly IRenderer _renderer;
    private readonly SamplerHandle _sampler;
    private readonly RetiringSlots _recordSlots = new(RecordSlots, MaxRecords);
    private readonly RetiringSlots _textureSlots;
    private readonly Dictionary<TextureHandle, (int Slot, int References)> _slotOf = [];
    private readonly TextureHandle _white;
    private TextureHandle[] _textures = [];
    private MaterialRecordGpu[] _records = [];
    private BufferHandle _buffer;
    private BindGroupLayoutDesc? _layout;
    private BindGroupHandle _group;
    private bool _groupStale = true;
    private ulong _frame;
    private bool _disposed;

    /// <param name="white">What a slot no material uses holds, so that a stale index reads white.</param>
    public MaterialTable(IRenderer renderer, SamplerHandle sampler, TextureHandle white)
    {
        _renderer = renderer;
        _sampler = sampler;
        _white = white;
        _textureSlots = new RetiringSlots((int)Math.Min(renderer.BindlessCapacity, int.MaxValue));
        // A reference of the table's own, so that its slot outlives every material.
        TakeTexture(white);
    }

    /// <summary>Materials with a record.</summary>
    public int RecordCount => _recordSlots.Live;

    /// <summary>Record slots released and not yet free to take.</summary>
    public int RetiringRecords => _recordSlots.Retiring;

    /// <summary>One past the highest record index ever used: what the table grew to.</summary>
    public int RecordHighWater => _recordSlots.HighWater;

    /// <summary>Texture slots in use, the white one included.</summary>
    public int TextureCount => _textureSlots.Live;

    public int RetiringTextures => _textureSlots.Retiring;

    public int TextureHighWater => _textureSlots.HighWater;

    /// <summary>How many times the bind group was built, which a change to the textures or a grown buffer causes.</summary>
    public int GroupBuilds { get; private set; }

    /// <summary>Counts a submitted frame, which releases wait on.</summary>
    public void FrameSubmitted() => _frame++;

    /// <summary>Gives a material a record, or -1 when the table is full.</summary>
    /// <param name="textures">Its <see cref="TexturesPerRecord"/> textures, each the one its bind group binds.</param>
    public int Add(in MaterialUniformsGpu uniforms, in ExtendedMaterialUniformsGpu extended, ReadOnlySpan<TextureHandle> textures)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (textures.Length != TexturesPerRecord) throw new ArgumentException($"A record names {TexturesPerRecord} textures.", nameof(textures));
        if (!_recordSlots.TryTake(_frame, out var record)) return -1;
        Span<uint> slots = stackalloc uint[TexturesPerRecord];
        for (var i = 0; i < textures.Length; i++)
        {
            var slot = TakeTexture(textures[i]);
            if (slot >= 0)
            {
                slots[i] = (uint)slot;
                continue;
            }
            for (var taken = 0; taken < i; taken++) ReleaseTexture((int)slots[taken]);
            _recordSlots.Release(record, _frame);
            return -1;
        }

        EnsureRecords(record + 1);
        ref var stored = ref _records[record];
        stored = new MaterialRecordGpu { Uniforms = uniforms, Extended = extended };
        slots.CopyTo(MemoryMarshal.Cast<MaterialTextureSlotsGpu, uint>(MemoryMarshal.CreateSpan(ref stored.Textures, 1)));
        if (_buffer.IsValid) _renderer.UpdateBuffer<MaterialRecordGpu>(_buffer, RecordOffset(record), MemoryMarshal.CreateReadOnlySpan(ref stored, 1));
        return record;
    }

    /// <summary>Frees a material's record and the texture slots it alone used, for reuse once no frame reads them.</summary>
    public void Remove(int record)
    {
        if (_disposed) return;
        var slots = MemoryMarshal.Cast<MaterialTextureSlotsGpu, uint>(MemoryMarshal.CreateSpan(ref _records[record].Textures, 1));
        for (var i = 0; i < TexturesPerRecord; i++) ReleaseTexture((int)slots[i]);
        _recordSlots.Release(record, _frame);
    }

    /// <summary>The texture slots <paramref name="record"/> names, in the order <see cref="Add"/> took them.</summary>
    internal ReadOnlySpan<uint> TextureSlotsOf(int record) =>
        MemoryMarshal.Cast<MaterialTextureSlotsGpu, uint>(MemoryMarshal.CreateSpan(ref _records[record].Textures, 1))[..TexturesPerRecord];

    /// <summary>The texture slot <paramref name="slot"/> holds now.</summary>
    internal TextureHandle TextureAt(int slot) => _textures[slot];

    /// <summary>The group a record program binds as its group 2: the records, the sampler and the texture table.</summary>
    /// <param name="layout">That group's layout, as the record programs reflect it.</param>
    public BindGroupHandle BindGroup(BindGroupLayoutDesc layout)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_groupStale && ReferenceEquals(layout, _layout)) return _group;
        EnsureBuffer();
        var count = _textureSlots.HighWater;
        var entries = new BindGroupEntryDesc[2 + count];
        entries[0] = BindGroupEntryDesc.ForBuffer(RecordBinding, _buffer, 0, (ulong)_records.Length * RecordBytes);
        entries[1] = BindGroupEntryDesc.ForSampler(SamplerBinding, _sampler);
        for (var slot = 0; slot < count; slot++)
            entries[2 + slot] = BindGroupEntryDesc.ForTextureElement(TextureBinding, (uint)slot, _textures[slot]);
        var group = _renderer.CreateBindGroup(new BindGroupDesc("PbrMaterialTable", layout, entries));
        if (_group.IsValid) _renderer.DestroyBindGroup(_group);
        _group = group;
        _layout = layout;
        _groupStale = false;
        GroupBuilds++;
        return _group;
    }

    private static ulong RecordBytes => (ulong)Unsafe.SizeOf<MaterialRecordGpu>();

    private static ulong RecordOffset(int record) => (ulong)record * RecordBytes;

    private int TakeTexture(TextureHandle texture)
    {
        if (_slotOf.TryGetValue(texture, out var held))
        {
            _slotOf[texture] = (held.Slot, held.References + 1);
            return held.Slot;
        }
        if (!_textureSlots.TryTake(_frame, out var slot)) return -1;
        if (_textures.Length <= slot) Array.Resize(ref _textures, DrawBufferCapacity.Grow(_textures.Length, slot + 1));
        _textures[slot] = texture;
        _slotOf.Add(texture, (slot, 1));
        _groupStale = true;
        return slot;
    }

    private void ReleaseTexture(int slot)
    {
        var texture = _textures[slot];
        var held = _slotOf[texture];
        if (held.References > 1)
        {
            _slotOf[texture] = (slot, held.References - 1);
            return;
        }
        // Its owner may destroy the texture now, so the next group must not name it.
        _slotOf.Remove(texture);
        _textures[slot] = _white;
        _textureSlots.Release(slot, _frame);
        _groupStale = true;
    }

    private void EnsureRecords(int required)
    {
        if (required <= _records.Length) return;
        var capacity = Math.Min(RecordSlots, Math.Max(InitialRecords, DrawBufferCapacity.Grow(_records.Length, required)));
        Array.Resize(ref _records, capacity);
        // A grown table is another buffer, which the next group binds whole.
        if (_buffer.IsValid) _renderer.DestroyBuffer(_buffer);
        _buffer = default;
        _groupStale = true;
    }

    private void EnsureBuffer()
    {
        if (_buffer.IsValid) return;
        EnsureRecords(1);
        _buffer = _renderer.CreateBufferWithData(new BufferDesc("PbrMaterialRecords", 0, BufferUsage.Storage), new ReadOnlySpan<MaterialRecordGpu>(_records));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_group.IsValid) _renderer.DestroyBindGroup(_group);
        if (_buffer.IsValid) _renderer.DestroyBuffer(_buffer);
    }
}
