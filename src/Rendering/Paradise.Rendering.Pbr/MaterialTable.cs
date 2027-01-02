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

/// <summary>Mirror of material.slang <c>MaterialTextureSlots</c>: where each texture of a record is in the table.</summary>
[InlineArray(MaterialTable.SlotsPerRecord)]
internal struct MaterialTextureSlotsGpu
{
    private uint _slot;
}

/// <summary>The bytes of a record that hold its program's own block (material.slang <c>MaterialRecord.parameters</c>).</summary>
[InlineArray(MaterialTable.ParameterBytes)]
internal struct MaterialRecordParametersGpu
{
    private byte _byte;
}

/// <summary>Mirror of material.slang <c>MaterialRecord</c>, written by hand: its last member's type is each program's own,
/// and Slang's reflection does not report the offset that holds the record to its size, so no struct is generated for it.</summary>
/// <remarks><c>MaterialPrograms.VerifyRecord</c> holds every record program to these offsets and to the size.</remarks>
[StructLayout(LayoutKind.Explicit, Size = MaterialTable.RecordBytes)]
internal struct MaterialRecordGpu
{
    [FieldOffset(0)] public MaterialUniformsGpu Uniforms;
    [FieldOffset(MaterialTable.ExtendedOffset)] public ExtendedMaterialUniformsGpu Extended;
    [FieldOffset(MaterialTable.TexturesOffset)] public MaterialTextureSlotsGpu Textures;
    [FieldOffset(MaterialTable.ParametersOffset)] public MaterialRecordParametersGpu Parameters;
}

/// <summary>A texture of the table: a texture through its default view, or a view.</summary>
internal readonly record struct TableTexture(TextureHandle Texture, TextureViewHandle View = default)
{
    public bool IsValid => Texture.IsValid || View.IsValid;

    public static implicit operator TableTexture(TextureHandle texture) => new(texture);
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

    /// <summary>Textures of the engine's a record names: the stock five, then <see cref="PbrMaterialTextures.Extended"/>'s in their order.</summary>
    public const int TexturesPerRecord = 5 + PbrMaterialTextures.ExtendedSlotCount;

    /// <summary>Where a record's slots for its program's own textures start: after the engine's and a spare one.</summary>
    public const int ParameterTextureStart = 16;

    /// <summary>Textures of its program's own a record names, the one at group-2 binding <c>b</c> in slot
    /// <c>b - <see cref="MaterialResourceCache.StandardMaterialEntryCount"/></c> of them (<c>MaterialParameterTextureCount</c>).</summary>
    public const int ParameterTextures = 16;

    /// <summary>Texture slots of a record: <c>MaterialTextureSlots</c>' fields.</summary>
    public const int SlotsPerRecord = ParameterTextureStart + ParameterTextures;

    /// <summary>A record's size, whatever its program's own block (<c>MaterialRecordBytes</c>).</summary>
    public const int RecordBytes = 1024;

    public const int ExtendedOffset = 352;
    public const int TexturesOffset = 672;
    public const int ParametersOffset = 800;

    /// <summary>Where the member that holds a record to its size is; a program's own block ends before it.</summary>
    public const int ReservedOffset = RecordBytes - sizeof(uint);

    /// <summary>The bytes of a record its program's own block may take (<c>MaterialRecordParameterBytes</c>): what is left
    /// before <see cref="ReservedOffset"/>, in whole <c>float4</c>s.</summary>
    public const int ParameterBytes = 208;

    private const int InitialRecords = 64;
    private const uint RecordBinding = 0;
    private const uint SamplerBinding = 2;
    private const uint TextureBinding = 63;

    private readonly IRenderer _renderer;
    private readonly SamplerHandle _sampler;
    private readonly RetiringSlots _recordSlots = new(RecordSlots, MaxRecords);
    private readonly RetiringSlots _textureSlots;
    private readonly Dictionary<TableTexture, (int Slot, int References)> _slotOf = [];
    private readonly TableTexture _white;
    private TableTexture[] _textures = [];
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
    /// <param name="textures">Its <see cref="SlotsPerRecord"/> textures in <c>MaterialTextureSlots</c>' order, each the one
    /// its bind group binds; an invalid one, as the spare slot and a binding its program lacks are, reads white.</param>
    /// <param name="parameters">Its program's own block, as its bind group's buffer holds it; at most <see cref="ParameterBytes"/>.</param>
    public int Add(in MaterialUniformsGpu uniforms, in ExtendedMaterialUniformsGpu extended, ReadOnlySpan<TableTexture> textures,
        ReadOnlySpan<byte> parameters = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (textures.Length != SlotsPerRecord) throw new ArgumentException($"A record names {SlotsPerRecord} textures.", nameof(textures));
        if (parameters.Length > ParameterBytes)
            throw new ArgumentException($"A record holds {ParameterBytes} bytes of its program's own.", nameof(parameters));
        if (!_recordSlots.TryTake(_frame, out var record)) return -1;
        Span<uint> slots = stackalloc uint[SlotsPerRecord];
        for (var i = 0; i < textures.Length; i++)
        {
            var slot = TakeTexture(textures[i].IsValid ? textures[i] : _white);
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
        slots.CopyTo(SlotsOf(ref stored));
        parameters.CopyTo(ParametersOf(ref stored));
        if (_buffer.IsValid) _renderer.UpdateBuffer<MaterialRecordGpu>(_buffer, RecordOffset(record), MemoryMarshal.CreateReadOnlySpan(ref stored, 1));
        return record;
    }

    /// <summary>Writes a record's block of its program's own again, in place: the frames submitted before read what it held.</summary>
    public void SetParameters(int record, ReadOnlySpan<byte> parameters)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ref var stored = ref _records[record];
        var bytes = ParametersOf(ref stored)[..parameters.Length];
        parameters.CopyTo(bytes);
        if (_buffer.IsValid) _renderer.UpdateBuffer<byte>(_buffer, RecordOffset(record) + ParametersOffset, bytes);
    }

    /// <summary>Writes a record's two blocks of the engine's again, in place, as <see cref="SetParameters"/> does the program's own.</summary>
    public void SetUniforms(int record, in MaterialUniformsGpu uniforms, in ExtendedMaterialUniformsGpu extended)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ref var stored = ref _records[record];
        stored.Uniforms = uniforms;
        stored.Extended = extended;
        if (_buffer.IsValid) _renderer.UpdateBuffer<MaterialRecordGpu>(_buffer, RecordOffset(record), MemoryMarshal.CreateReadOnlySpan(ref stored, 1));
    }

    /// <summary>Has slot <paramref name="slot"/> of a record name another texture; false, changing nothing, when the
    /// table has no place for it.</summary>
    /// <remarks>The slot the record leaves holds white from here on, and waits like any freed one.</remarks>
    public bool SetTexture(int record, int slot, TableTexture texture)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var slots = SlotsOf(ref _records[record]);
        var taken = TakeTexture(texture.IsValid ? texture : _white);
        if (taken < 0) return false;
        ReleaseTexture((int)slots[slot]);
        slots[slot] = (uint)taken;
        if (_buffer.IsValid)
            _renderer.UpdateBuffer<uint>(_buffer, RecordOffset(record) + TexturesOffset + (ulong)(slot * sizeof(uint)), slots.Slice(slot, 1));
        return true;
    }

    /// <summary>Frees a material's record and the texture slots it alone used, for reuse once no frame reads them.</summary>
    public void Remove(int record)
    {
        if (_disposed) return;
        var slots = SlotsOf(ref _records[record]);
        for (var i = 0; i < SlotsPerRecord; i++) ReleaseTexture((int)slots[i]);
        _recordSlots.Release(record, _frame);
    }

    private static Span<uint> SlotsOf(ref MaterialRecordGpu record) =>
        MemoryMarshal.Cast<MaterialTextureSlotsGpu, uint>(MemoryMarshal.CreateSpan(ref record.Textures, 1));

    private static Span<byte> ParametersOf(ref MaterialRecordGpu record) =>
        MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref record.Parameters, 1));

    /// <summary>The texture slots <paramref name="record"/> names, in <c>MaterialTextureSlots</c>' order.</summary>
    internal ReadOnlySpan<uint> TextureSlotsOf(int record) => SlotsOf(ref _records[record]);

    /// <summary>The bytes <paramref name="record"/> holds of its program's own block.</summary>
    internal ReadOnlySpan<byte> ParametersOf(int record) => ParametersOf(ref _records[record]);

    /// <summary>The texture slot <paramref name="slot"/> holds now.</summary>
    internal TableTexture TextureAt(int slot) => _textures[slot];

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
            entries[2 + slot] = _textures[slot].View.IsValid
                ? BindGroupEntryDesc.ForTextureViewElement(TextureBinding, (uint)slot, _textures[slot].View)
                : BindGroupEntryDesc.ForTextureElement(TextureBinding, (uint)slot, _textures[slot].Texture);
        var group = _renderer.CreateBindGroup(new BindGroupDesc("PbrMaterialTable", layout, entries));
        if (_group.IsValid) _renderer.DestroyBindGroup(_group);
        _group = group;
        _layout = layout;
        _groupStale = false;
        GroupBuilds++;
        return _group;
    }

    private static ulong RecordOffset(int record) => (ulong)record * RecordBytes;

    private int TakeTexture(TableTexture texture)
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
