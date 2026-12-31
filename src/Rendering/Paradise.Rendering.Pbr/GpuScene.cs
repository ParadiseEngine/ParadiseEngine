using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Paradise.Rendering.Pbr;

/// <summary>Mirror of gpuDriven.slang <c>GpuMesh</c>, four uint4s of the packed tables.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct GpuMeshGpu
{
    public uint FirstLevel;
    public uint LevelCount;
    public uint Flags;
    private readonly uint _padding0;
    public Vector4 BoundsMin;
    public Vector4 BoundsMax;
    public Vector4 LodSphere;
}

/// <summary>Mirror of gpuDriven.slang <c>GpuLevel</c>, one uint4 of the packed tables.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct GpuLevelGpu
{
    public uint FirstGroup;
    public uint MirroredFirstGroup;
    public uint GroupCount;
    public float Threshold;
}

/// <summary>Mirror of gpuDriven.slang <c>GpuGroup</c>, one uint4 of the packed tables.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct GpuGroupGpu
{
    public uint IndexCount;
    public uint FirstIndex;
    public int BaseVertex;
    public uint VisibleOffset;
}

/// <summary>The packed group tables a cull pass reads beside the instance store.</summary>
internal readonly record struct GpuTables(BufferHandle Buffer, ulong Bytes, GpuTableOffsetsGpu Offsets);

/// <summary>One primitive in one winding that the GPU-driven path draws with one indirect call per view.</summary>
/// <param name="Index">The group's index in the GPU tables and in each view's indirect records, which is its place in draw order.</param>
/// <param name="VertexBuffer">The buffer the group binds whole: a pooled primitive's page, or the primitive's own.</param>
/// <param name="Record">The record the main pass reads the group's material from (<see cref="MaterialTable"/>), or -1 where it
/// binds the material's own group.</param>
internal readonly record struct GpuDrawGroup(int Index, PbrPrimitive Primitive, Facing Facing, int ProgramId,
    BufferHandle VertexBuffer = default, ulong VertexBytes = 0, BufferHandle IndexBuffer = default, ulong IndexBytes = 0, int Record = -1)
{
    /// <summary><see cref="MaterialKey"/> of every group whose material is read from its record: they bind one group between them.</summary>
    public const int RecordsKey = -1;

    /// <summary>What the main pass binds as the group's material, which ends a run and a segment where it changes: the
    /// material's ID, or <see cref="RecordsKey"/>.</summary>
    public int MaterialKey => Record >= 0 ? RecordsKey : Primitive.MaterialId;
}

/// <summary>Whether a frame's GPU-driven groups may read their materials from records, as the scene's switch and the
/// backend have it (<see cref="PbrVisibility.MaterialRecords"/>).</summary>
/// <param name="Off">Why no group reads a record, <see cref="PbrRecordReason.NoBindlessTables"/> or
/// <see cref="PbrRecordReason.RecordsOff"/>; <see cref="PbrRecordReason.None"/> where they may.</param>
/// <param name="Threshold">The fewest distinct materials with a record among the groups for which they are read.</param>
internal readonly record struct GpuRecordUse(PbrRecordReason Off, int Threshold)
{
    public static GpuRecordUse Of(PbrVisibility visibility, bool supported) =>
        !supported ? new(PbrRecordReason.NoBindlessTables, 0)
        : visibility.MaterialRecords switch
        {
            PbrMaterialRecords.Off => new(PbrRecordReason.RecordsOff, 0),
            PbrMaterialRecords.On => new(PbrRecordReason.None, 0),
            _ => new(PbrRecordReason.None, visibility.MaterialRecordThreshold),
        };
}

/// <summary>The persistent GPU instance store of the GPU-driven path and the group table its passes draw.</summary>
/// <remarks>Each instance keeps one slot, keyed by its identity, for as long as it stays in the scene;
/// only the slots whose transform, flags, mesh or levels changed are uploaded. Groups are one per
/// (primitive, winding) of every mesh in use, rebuilt only when the set of meshes or their instance
/// counts change, and each owns a slice of every view's visible list sized for all the instances
/// that could select it.</remarks>
internal sealed class GpuScene : IDisposable
{
    public const uint Live = 1;
    public const uint Mirrored = 2;
    public const uint AnySize = 4;

    /// <summary>gpuDriven.slang's <c>GpuMeshLevelsByError</c>.</summary>
    public const uint LevelsByError = 1;

    /// <summary>The coarsest level a GPU-driven mesh may have, as the 8 bits of a slot's level state hold it.</summary>
    public const int MaxLevel = 254;

    private sealed class MeshEntry(PbrMesh mesh)
    {
        public PbrMesh Mesh { get; } = mesh;
        public int Unmirrored;
        public int Mirrored;
        public Vector3 Min;
        public Vector3 Max;
        public Vector4 LodSphere;
    }

    private readonly IRenderer _renderer;
    private readonly Dictionary<PbrInstance, int> _slotOf = new(ReferenceEqualityComparer.Instance);
    private readonly Stack<int> _freeSlots = new();
    private PbrInstance?[] _instances = [];
    private uint[] _seen = [];
    private uint[] _movedFrame = [];
    private DrawUniformsGpu[] _draws = [];
    private GpuInstanceGpu[] _records = [];
    private Matrix4x4[] _previous = [];
    private bool[] _dirty = [];
    private bool[] _previousDirty = [];
    // Each slot's world box, its mesh's bounds through its model, kept from the last change to either, so
    // the store's bounds after a move are a reduction over these instead of eight transformed corners for
    // every live instance (#506 item 7).
    private Vector3[] _boxMin = [];
    private Vector3[] _boxMax = [];
    private readonly List<int> _unsetLevels = [];
    private uint[] _unset = [];
    private readonly List<int> _dirtySlots = [];
    private readonly List<int> _previousDirtySlots = [];
    private List<int> _moved = [];
    private List<int> _movedNext = [];
    private int _slotCount;
    private int _liveCount;
    private uint _frame;

    private readonly Dictionary<PbrMesh, int> _meshIndex = new(ReferenceEqualityComparer.Instance);
    private readonly Stack<int> _freeMeshes = new();
    private MeshEntry?[] _meshes = [];
    private int _meshCount;
    private bool _structureDirty;
    private bool _boundsDirty;

    private readonly Dictionary<(PbrPrimitive Primitive, bool Mirrored), int> _groupOf = [];
    private readonly List<GpuDrawGroup> _groups = [];
    private readonly List<int> _capacities = [];
    private GpuDrawGroup[] _drawOrder = [];
    private GpuDrawGroup[] _shadowOrder = [];
    private uint[] _shadowRecords = [];
    private GpuMeshGpu[] _meshRecords = [];
    private readonly List<GpuLevelGpu> _levels = [];
    private readonly List<uint> _levelGroups = [];
    private GpuGroupGpu[] _groupRecords = [];
    private int[] _occurrences = [];
    private uint[] _tableWords = [];
    private int[] _remap = [];
    private GpuTableOffsetsGpu _tableOffsets;
    private uint[] _visibleRecords = [];
    private GpuRecordUse _recordUse = new(PbrRecordReason.NoBindlessTables, 0);
    private int _recordsLost;
    // Each material of the groups with why it binds its own group, or None where it has a record to read.
    private readonly Dictionary<int, PbrRecordReason> _materialReasons = [];
    private readonly PbrRecordCounts[] _recordCounts = new PbrRecordCounts[PbrPathReport.RecordReasonCount];

    private BufferHandle _drawBuffer;
    private BufferHandle _instanceBuffer;
    private BufferHandle _previousBuffer;
    private BufferHandle _lodStateBuffer;
    private int _slotCapacity;
    private GrowableBuffer _tableBuffer;

    public GpuScene(IRenderer renderer) => _renderer = renderer;

    /// <summary>Slots in use, including freed ones below the highest live slot.</summary>
    public int SlotCount => _slotCount;

    /// <summary>Slots the buffers have room for.</summary>
    public int SlotCapacity => _slotCapacity;
    public int LiveCount => _liveCount;
    public uint Frame => _frame;

    /// <summary>Visible-list slots each view holds: the summed capacity of every group.</summary>
    public int VisibleCapacity { get; private set; }

    /// <summary>Every group in the GPU tables' order.</summary>
    public int GroupCount => _groups.Count;

    /// <summary>The groups in the order passes draw them: by program, winding and material.</summary>
    public ReadOnlyMemory<GpuDrawGroup> DrawOrder => _drawOrder.AsMemory(0, _groups.Count);

    /// <summary>The groups in the order of each shadow view's records: by the buffers they bind, or in
    /// <see cref="DrawOrder"/> where that takes no more runs.</summary>
    /// <remarks>One program draws every shadow caster, so only a change of buffers ends a run, and in draw order the
    /// materials of each pool page would. <see cref="GpuDrawGroup.Index"/> stays the group's place in the tables.</remarks>
    public ReadOnlyMemory<GpuDrawGroup> ShadowOrder => _shadowOrder.AsMemory(0, _groups.Count);

    /// <summary>The runs of groups that share buffers in <see cref="ShadowOrder"/>, which each shadow view draws.</summary>
    public int ShadowRuns { get; private set; }

    /// <summary>Instance slots uploaded by the last <see cref="Sync"/>.</summary>
    public int UploadedSlots { get; private set; }

    /// <summary>How many times the group table has been rebuilt.</summary>
    public int GroupRebuilds { get; private set; }

    /// <summary>Whether any group's material is read from its record.</summary>
    public bool UsesRecords { get; private set; }

    /// <summary>For each place of a view's visible list, the record of the group that owns it: what a record program's
    /// vertices take per instance. Empty without <see cref="UsesRecords"/>.</summary>
    public ReadOnlySpan<uint> VisibleRecords => UsesRecords ? _visibleRecords.AsSpan(0, VisibleCapacity) : default;

    /// <summary>The materials and groups the main pass draws for <paramref name="reason"/>, as the groups last formed:
    /// from their records for <see cref="PbrRecordReason.None"/>, binding each material's group for any other.</summary>
    public PbrRecordCounts RecordCounts(PbrRecordReason reason) => _recordCounts[(int)reason];

    /// <summary>Has the groups formed again before the next frame draws them: what decides a group's program or record changed.</summary>
    public void InvalidateGroups()
    {
        if (_meshCount > 0) _structureDirty = true;
    }

    public BufferHandle DrawBuffer => _drawBuffer;
    public ulong DrawBytes => (ulong)_slotCapacity * (ulong)Unsafe.SizeOf<DrawUniformsGpu>();
    public BufferHandle InstanceBuffer => _instanceBuffer;
    public ulong InstanceBytes => (ulong)_slotCapacity * (ulong)Unsafe.SizeOf<GpuInstanceGpu>();
    public BufferHandle PreviousModelBuffer => _previousBuffer;
    public ulong PreviousModelBytes => (ulong)_slotCapacity * (ulong)Unsafe.SizeOf<Matrix4x4>();

    /// <summary>Each slot's levels of detail from its last frame, written by the cull pass; see gpuDriven.slang.</summary>
    public BufferHandle LodStateBuffer => _lodStateBuffer;
    public ulong LodStateBytes => (ulong)_slotCapacity * sizeof(uint);
    public GpuTables Tables => new(_tableBuffer.Buffer, _tableBuffer.Bytes, _tableOffsets);

    internal ReadOnlySpan<GpuMeshGpu> MeshRecords => _meshRecords.AsSpan(0, Math.Max(1, _meshCount));
    internal ReadOnlySpan<GpuLevelGpu> LevelRecords => CollectionsMarshal.AsSpan(_levels);
    internal ReadOnlySpan<uint> LevelGroupRecords => CollectionsMarshal.AsSpan(_levelGroups);
    internal ReadOnlySpan<GpuGroupGpu> GroupRecords => _groupRecords.AsSpan(0, _groups.Count);

    /// <summary>The slot <paramref name="instance"/> occupies, or -1.</summary>
    public int SlotOf(PbrInstance instance) => _slotOf.TryGetValue(instance, out var slot) ? slot : -1;

    /// <summary>World bounds of every live instance at any level, for fitting shadow views.</summary>
    public bool TryGetWorldBounds(out Vector3 min, out Vector3 max)
    {
        if (_boundsDirty) ComputeWorldBounds();
        min = _worldMin;
        max = _worldMax;
        return _liveCount > 0;
    }

    private Vector3 _worldMin;
    private Vector3 _worldMax;

    /// <summary>Forgets every slot and mesh, as when the path stops for a frame.</summary>
    public void Clear()
    {
        _slotOf.Clear();
        _freeSlots.Clear();
        _meshIndex.Clear();
        _freeMeshes.Clear();
        Array.Clear(_meshes);
        Array.Clear(_instances);
        Array.Clear(_records);
        _meshCount = 0;
        _slotCount = 0;
        _liveCount = 0;
        _moved.Clear();
        _movedNext.Clear();
        _dirtySlots.Clear();
        _previousDirtySlots.Clear();
        _unsetLevels.Clear();
        Array.Clear(_dirty);
        Array.Clear(_previousDirty);
        _groups.Clear();
        _groupOf.Clear();
        VisibleCapacity = 0;
        UsesRecords = false;
        Array.Clear(_recordCounts);
        _structureDirty = false;
        _boundsDirty = true;
    }

    /// <summary>Brings the store up to the frame's instances and uploads what changed.</summary>
    /// <param name="records">Whether groups whose materials have a record are drawn from it; a change has the groups form again.</param>
    public void Sync(List<PbrInstance> instances, MaterialResourceCache materials, GpuRecordUse records)
    {
        _frame++;
        UploadedSlots = 0;
        if (records != _recordUse || materials.RecordsLost != _recordsLost)
        {
            _recordUse = records;
            _recordsLost = materials.RecordsLost;
            InvalidateGroups();
        }
        var seen = 0;
        foreach (var instance in instances)
        {
            if (!_slotOf.TryGetValue(instance, out var slot))
            {
                slot = AllocateSlot(instance);
            }
            else if (_seen[slot] == _frame)
            {
                continue;
            }
            _seen[slot] = _frame;
            seen++;
            Update(slot, instance);
        }
        if (seen != _liveCount) ReleaseUnseen();
        foreach (var slot in _moved)
        {
            if (_seen[slot] != _frame || _movedFrame[slot] == _frame) continue;
            _previous[slot] = _draws[slot].Model;
            MarkPreviousDirty(slot);
        }
        _moved.Clear();
        (_moved, _movedNext) = (_movedNext, _moved);
        if (_structureDirty) RebuildGroups(materials);
        Upload();
    }

    private int AllocateSlot(PbrInstance instance)
    {
        var slot = _freeSlots.Count > 0 ? _freeSlots.Pop() : _slotCount++;
        EnsureSlotCapacity(_slotCount);
        _slotOf.Add(instance, slot);
        _instances[slot] = instance;
        _liveCount++;
        var model = instance.Model;
        _draws[slot] = default;
        _records[slot] = new GpuInstanceGpu { Mesh = uint.MaxValue, FirstFrame = _frame };
        _previous[slot] = model;
        MarkPreviousDirty(slot);
        _unsetLevels.Add(slot);
        return slot;
    }

    private void Update(int slot, PbrInstance instance)
    {
        ref var draw = ref _draws[slot];
        ref var record = ref _records[slot];
        var model = instance.Model;
        var lodBias = LodSelection.Finite(instance.LodBias);
        var highlight = new Vector4(instance.Highlight, 0f,
            instance.GiMode == PbrGiMode.Disabled ? 1f : 0f, instance.ReceivesDecals ? 0f : 1f);
        // Most instances change nothing from one frame to the next: with the same mesh and model, the
        // mesh index and the mirroring flag are what they were, so skip finding them (#506 item 7).
        if (record.Mesh != uint.MaxValue && ReferenceEquals(_meshes[record.Mesh]?.Mesh, instance.Mesh)
            && draw.Model == model && record.LodBias.Equals(lodBias) && draw.Highlight == highlight
            && (record.Flags & AnySize) != 0 != instance.CullWhenSmall)
            return;
        var mirrored = model.GetDeterminant() < 0f;
        var mesh = MeshIndexOf(instance.Mesh);
        var flags = Live | (mirrored ? Mirrored : 0u) | (instance.CullWhenSmall ? 0u : AnySize);
        var placed = record.Mesh != uint.MaxValue;
        var moved = placed && draw.Model != model;
        // Past the check above, the slot is new or its model, LOD bias, highlight or exemption by size changed: an instance's
        // mesh is fixed, and a placed slot keeps its mesh entry alive, so nothing here can skip the update.

        if (record.Mesh != (uint)mesh || ((record.Flags ^ flags) & (Live | Mirrored)) != 0)
        {
            if (placed) CountInstance((int)record.Mesh, (record.Flags & Mirrored) != 0, -1);
            CountInstance(mesh, mirrored, 1);
        }
        if (moved)
        {
            _previous[slot] = draw.Model;
            MarkPreviousDirty(slot);
            _movedNext.Add(slot);
            _movedFrame[slot] = _frame;
        }
        if (!placed || moved)
        {
            draw.Model = model;
            draw.NormalMatrix = PbrMath.NormalMatrix(model);
            _boundsDirty = true;
        }
        WorldBox(_meshes[mesh]!, draw.Model, out _boxMin[slot], out _boxMax[slot]);
        draw.Highlight = highlight;
        record.Mesh = (uint)mesh;
        record.Flags = flags;
        record.LodBias = lodBias;
        if (!_dirty[slot])
        {
            _dirty[slot] = true;
            _dirtySlots.Add(slot);
        }
    }

    private void MarkPreviousDirty(int slot)
    {
        if (_previousDirty[slot]) return;
        _previousDirty[slot] = true;
        _previousDirtySlots.Add(slot);
    }

    private void ReleaseUnseen()
    {
        for (var slot = 0; slot < _slotCount; slot++)
        {
            var instance = _instances[slot];
            if (instance is null || _seen[slot] == _frame) continue;
            _slotOf.Remove(instance);
            _instances[slot] = null;
            _liveCount--;
            ref var record = ref _records[slot];
            if (record.Mesh != uint.MaxValue) CountInstance((int)record.Mesh, (record.Flags & Mirrored) != 0, -1);
            record = default;
            _boundsDirty = true;
            _freeSlots.Push(slot);
            if (_dirty[slot]) continue;
            _dirty[slot] = true;
            _dirtySlots.Add(slot);
        }
    }

    private int MeshIndexOf(PbrMesh mesh)
    {
        if (_meshIndex.TryGetValue(mesh, out var index)) return index;
        index = _freeMeshes.Count > 0 ? _freeMeshes.Pop() : _meshCount++;
        if (_meshes.Length <= index) Array.Resize(ref _meshes, DrawBufferCapacity.Grow(_meshes.Length, index + 1));
        var entry = new MeshEntry(mesh);
        MeshBounds(mesh, out entry.Min, out entry.Max);
        entry.LodSphere = LodSphere(mesh.Primitives);
        _meshes[index] = entry;
        _meshIndex.Add(mesh, index);
        _structureDirty = true;
        return index;
    }

    private static void MeshBounds(PbrMesh mesh, out Vector3 min, out Vector3 max)
    {
        min = new Vector3(float.PositiveInfinity);
        max = new Vector3(float.NegativeInfinity);
        for (var level = 0; level <= mesh.Lods.Length; level++)
        {
            foreach (var primitive in mesh.Level(level))
            {
                min = Vector3.Min(min, primitive.LocalMin);
                max = Vector3.Max(max, primitive.LocalMax);
            }
        }
    }

    /// <summary>Level 0's bounds as LodSelection.ScreenSize measures them: center and half diagonal.</summary>
    private static Vector4 LodSphere(PbrPrimitive[] primitives)
    {
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        foreach (var primitive in primitives)
        {
            min = Vector3.Min(min, primitive.LocalMin);
            max = Vector3.Max(max, primitive.LocalMax);
        }
        return new Vector4((min + max) * 0.5f, (max - min).Length() * 0.5f);
    }

    private void CountInstance(int mesh, bool mirrored, int delta)
    {
        var entry = _meshes[mesh]!;
        if (mirrored) entry.Mirrored += delta;
        else entry.Unmirrored += delta;
        _structureDirty = true;
    }

    private void EnsureSlotCapacity(int required)
    {
        if (required <= _instances.Length) return;
        var capacity = DrawBufferCapacity.Grow(_instances.Length, required);
        Array.Resize(ref _instances, capacity);
        Array.Resize(ref _seen, capacity);
        Array.Resize(ref _movedFrame, capacity);
        Array.Resize(ref _draws, capacity);
        Array.Resize(ref _records, capacity);
        Array.Resize(ref _previous, capacity);
        Array.Resize(ref _dirty, capacity);
        Array.Resize(ref _previousDirty, capacity);
        Array.Resize(ref _boxMin, capacity);
        Array.Resize(ref _boxMax, capacity);
    }

    private void RebuildGroups(MaterialResourceCache materials)
    {
        _structureDirty = false;
        GroupRebuilds++;
        _groups.Clear();
        _groupOf.Clear();
        _materialReasons.Clear();
        _capacities.Clear();
        _levels.Clear();
        _levelGroups.Clear();
        if (_meshRecords.Length < Math.Max(1, _meshCount))
            _meshRecords = new GpuMeshGpu[DrawBufferCapacity.Grow(_meshRecords.Length, Math.Max(1, _meshCount))];
        for (var m = 0; m < _meshCount; m++)
        {
            var entry = _meshes[m];
            if (entry is null) continue;
            if (entry.Unmirrored + entry.Mirrored == 0)
            {
                _meshIndex.Remove(entry.Mesh);
                _meshes[m] = null;
                _freeMeshes.Push(m);
                continue;
            }
            AddMesh(m, entry, materials);
        }
        DecideRecords();
        if (_groupRecords.Length < _groups.Count)
        {
            _groupRecords = new GpuGroupGpu[DrawBufferCapacity.Grow(_groupRecords.Length, _groups.Count)];
            _drawOrder = new GpuDrawGroup[_groupRecords.Length];
            _shadowOrder = new GpuDrawGroup[_groupRecords.Length];
            _shadowRecords = new uint[_groupRecords.Length];
        }
        for (var m = 0; m < _meshCount; m++)
        {
            if (_meshes[m] is null) _meshRecords[m] = default;
        }
        // Groups are numbered in draw order, so the records of a run of groups that share their
        // pipeline, material and buffers lie end to end, which one multi-draw call reads.
        _groups.CopyTo(_drawOrder);
        Array.Sort(_drawOrder, 0, _groups.Count, DrawOrderComparer.Instance);
        if (_remap.Length < _groups.Count) _remap = new int[_drawOrder.Length];
        var offset = 0;
        UsesRecords = false;
        for (var position = 0; position < _groups.Count; position++)
        {
            var group = _drawOrder[position];
            _remap[group.Index] = position;
            UsesRecords |= group.Record >= 0;
            var primitive = group.Primitive;
            var pooled = primitive.Ownership?.Pooled;
            _groupRecords[position] = new GpuGroupGpu
            {
                IndexCount = primitive.IndexCount,
                FirstIndex = pooled?.FirstIndex ?? 0,
                BaseVertex = (int)(pooled?.BaseVertex ?? 0),
                VisibleOffset = (uint)offset,
            };
            offset += _capacities[group.Index];
            _drawOrder[position] = pooled is { } page
                ? group with { Index = position, VertexBuffer = page.Vertices, VertexBytes = page.VertexPageBytes, IndexBuffer = page.Indices, IndexBytes = page.IndexPageBytes }
                : group with { Index = position, VertexBuffer = primitive.VertexBuffer, VertexBytes = primitive.VertexByteLength, IndexBuffer = primitive.IndexBuffer, IndexBytes = primitive.IndexByteLength };
        }
        var levelGroups = CollectionsMarshal.AsSpan(_levelGroups);
        for (var i = 0; i < levelGroups.Length; i++) levelGroups[i] = (uint)_remap[levelGroups[i]];
        VisibleCapacity = offset;
        if (UsesRecords) FillVisibleRecords();
        OrderShadowGroups();
        PackTables();
    }

    private void OrderShadowGroups()
    {
        var order = _shadowOrder.AsSpan(0, _groups.Count);
        _drawOrder.AsSpan(0, order.Length).CopyTo(order);
        ShadowRuns = BufferRuns(order);
        order.Sort(static (x, y) =>
        {
            var byBuffer = x.VertexBuffer.Index.CompareTo(y.VertexBuffer.Index);
            if (byBuffer == 0) byBuffer = x.IndexBuffer.Index.CompareTo(y.IndexBuffer.Index);
            return byBuffer != 0 ? byBuffer : x.Index.CompareTo(y.Index);
        });
        var runs = BufferRuns(order);
        if (runs < ShadowRuns) ShadowRuns = runs;
        else _drawOrder.AsSpan(0, order.Length).CopyTo(order);
        for (var record = 0; record < order.Length; record++) _shadowRecords[order[record].Index] = (uint)record;
    }

    private static int BufferRuns(ReadOnlySpan<GpuDrawGroup> groups)
    {
        var runs = 0;
        for (var i = 0; i < groups.Length; i++)
            if (i == 0 || groups[i].VertexBuffer != groups[i - 1].VertexBuffer || groups[i].IndexBuffer != groups[i - 1].IndexBuffer) runs++;
        return runs;
    }

    /// <summary>Decides, now that the groups are known, whether those whose materials have a record read it, and counts
    /// the materials by why they do not (<see cref="PbrPathReport.Records"/>).</summary>
    /// <remarks>Here and not every frame: the groups are what the count of materials is taken from, and a frame draws
    /// them as they formed. Below the threshold every group binds its material's own group.</remarks>
    private void DecideRecords()
    {
        var withRecord = 0;
        foreach (var reason in _materialReasons.Values)
            if (reason == PbrRecordReason.None) withRecord++;
        var below = _recordUse.Off == PbrRecordReason.None && withRecord < _recordUse.Threshold;
        Array.Clear(_recordCounts);
        var groups = CollectionsMarshal.AsSpan(_groups);
        for (var i = 0; i < groups.Length; i++)
        {
            ref var group = ref groups[i];
            var reason = _materialReasons[group.Primitive.MaterialId];
            if (reason == PbrRecordReason.None && below)
            {
                reason = PbrRecordReason.BelowThreshold;
                group = group with { Record = -1 };
            }
            ref var counts = ref _recordCounts[(int)reason];
            counts = counts with { Groups = counts.Groups + 1 };
        }
        foreach (var reason in _materialReasons.Values)
        {
            ref var counts = ref _recordCounts[(int)(reason == PbrRecordReason.None && below ? PbrRecordReason.BelowThreshold : reason)];
            counts = counts with { Materials = counts.Materials + 1 };
        }
        _materialReasons.Clear();
    }

    /// <summary>The record <paramref name="materialId"/>'s groups read, or -1 where they bind its group, which
    /// <see cref="_materialReasons"/> then says why: the frame's reason first, then the material's.</summary>
    private int RecordOf(int materialId, MaterialResourceCache materials)
    {
        var record = -1;
        var reason = _recordUse.Off;
        if (reason == PbrRecordReason.None) record = materials.DrawRecordOf(materialId, out reason);
        _materialReasons[materialId] = reason;
        return record;
    }

    /// <summary>Writes each group's record over its slice of a view's visible list; a group without one leaves zero, which
    /// its pipeline never reads.</summary>
    private void FillVisibleRecords()
    {
        if (_visibleRecords.Length < VisibleCapacity) _visibleRecords = new uint[DrawBufferCapacity.Grow(_visibleRecords.Length, VisibleCapacity)];
        for (var position = 0; position < _groups.Count; position++)
        {
            var first = (int)_groupRecords[position].VisibleOffset;
            var end = position + 1 < _groups.Count ? (int)_groupRecords[position + 1].VisibleOffset : VisibleCapacity;
            _visibleRecords.AsSpan(first, end - first).Fill((uint)Math.Max(0, _drawOrder[position].Record));
        }
    }

    /// <summary>Writes the meshes, levels, level groups, groups and each group's place in <see cref="ShadowOrder"/>
    /// into one buffer of uint4s.</summary>
    private void PackTables()
    {
        var meshes = Math.Max(1, _meshCount) * Unsafe.SizeOf<GpuMeshGpu>() / sizeof(uint);
        var levels = _levels.Count * Unsafe.SizeOf<GpuLevelGpu>() / sizeof(uint);
        var levelGroups = (_levelGroups.Count + 3) & ~3;
        var groups = _groups.Count * Unsafe.SizeOf<GpuGroupGpu>() / sizeof(uint);
        var shadowRecords = (_groups.Count + 3) & ~3;
        var words = meshes + levels + levelGroups + groups + shadowRecords;
        if (_tableWords.Length < words) _tableWords = new uint[DrawBufferCapacity.Grow(_tableWords.Length, words)];
        var table = _tableWords.AsSpan(0, words);
        table.Clear();
        _meshRecords.AsSpan(0, Math.Max(1, _meshCount)).CopyTo(MemoryMarshal.Cast<uint, GpuMeshGpu>(table[..meshes]));
        CollectionsMarshal.AsSpan(_levels).CopyTo(MemoryMarshal.Cast<uint, GpuLevelGpu>(table.Slice(meshes, levels)));
        CollectionsMarshal.AsSpan(_levelGroups).CopyTo(table.Slice(meshes + levels, levelGroups));
        _groupRecords.AsSpan(0, _groups.Count).CopyTo(MemoryMarshal.Cast<uint, GpuGroupGpu>(table.Slice(meshes + levels + levelGroups, groups)));
        _shadowRecords.AsSpan(0, _groups.Count).CopyTo(table.Slice(meshes + levels + levelGroups + groups, shadowRecords));
        _tableOffsets = new GpuTableOffsetsGpu
        {
            Meshes = 0,
            Levels = (uint)(meshes / 4),
            LevelGroups = (uint)((meshes + levels) / 4),
            Groups = (uint)((meshes + levels + levelGroups) / 4),
        };
        _tableBuffer.Write<uint>(_renderer, "PbrGpuTables", table);
    }

    private void AddMesh(int index, MeshEntry entry, MaterialResourceCache materials)
    {
        var mesh = entry.Mesh;
        var levelCount = mesh.Lods.Length + 1;
        var byError = LodSelection.ByError(mesh);
        _meshRecords[index] = new GpuMeshGpu
        {
            FirstLevel = (uint)_levels.Count,
            LevelCount = (uint)levelCount,
            Flags = byError ? LevelsByError : 0u,
            BoundsMin = new Vector4(entry.Min, 0f),
            BoundsMax = new Vector4(entry.Max, 0f),
            LodSphere = entry.LodSphere,
        };
        for (var level = 0; level < levelCount; level++)
        {
            var primitives = mesh.Level(level);
            var unmirrored = entry.Unmirrored > 0 ? AddLevelGroups(primitives, mirrored: false, materials) : 0;
            var mirrored = entry.Mirrored > 0 ? AddLevelGroups(primitives, mirrored: true, materials) : unmirrored;
            _levels.Add(new GpuLevelGpu
            {
                FirstGroup = (uint)(entry.Unmirrored > 0 ? unmirrored : mirrored),
                MirroredFirstGroup = (uint)mirrored,
                GroupCount = (uint)primitives.Length,
                Threshold = byError ? level == 0 ? 0f : mesh.Lods[level - 1].GeometricError!.Value
                    : level == 0 ? float.PositiveInfinity : mesh.Lods[level - 1].ScreenSize,
            });
        }
        if (entry.Unmirrored > 0) AddCapacity(mesh, mirrored: false, entry.Unmirrored);
        if (entry.Mirrored > 0) AddCapacity(mesh, mirrored: true, entry.Mirrored);
    }

    private int AddLevelGroups(PbrPrimitive[] primitives, bool mirrored, MaterialResourceCache materials)
    {
        var first = _levelGroups.Count;
        foreach (var primitive in primitives)
        {
            if (!_groupOf.TryGetValue((primitive, mirrored), out var group))
            {
                group = _groups.Count;
                _groupOf.Add((primitive, mirrored), group);
                _groups.Add(new GpuDrawGroup(group, primitive, new Facing(materials.CullOf(primitive.MaterialId), mirrored),
                    materials.GetDrawProgramId(primitive.MaterialId), Record: RecordOf(primitive.MaterialId, materials)));
                _capacities.Add(0);
            }
            _levelGroups.Add((uint)group);
        }
        return first;
    }

    /// <summary>Adds the most instances of the mesh any one group can receive: each instance selects
    /// one level, which may list a primitive more than once.</summary>
    private void AddCapacity(PbrMesh mesh, bool mirrored, int instances)
    {
        if (_occurrences.Length < _groups.Count) _occurrences = new int[DrawBufferCapacity.Grow(_occurrences.Length, _groups.Count)];
        for (var level = 0; level <= mesh.Lods.Length; level++)
        {
            var primitives = mesh.Level(level);
            for (var i = 0; i < primitives.Length; i++)
            {
                var group = _groupOf[(primitives[i], mirrored)];
                var count = 0;
                foreach (var other in primitives)
                    if (_groupOf[(other, mirrored)] == group) count++;
                _occurrences[group] = Math.Max(_occurrences[group], count);
            }
        }
        for (var level = 0; level <= mesh.Lods.Length; level++)
        {
            foreach (var primitive in mesh.Level(level))
            {
                var group = _groupOf[(primitive, mirrored)];
                _capacities[group] += _occurrences[group] * instances;
                _occurrences[group] = 0;
            }
        }
    }

    private sealed class DrawOrderComparer : IComparer<GpuDrawGroup>
    {
        public static DrawOrderComparer Instance { get; } = new();

        public int Compare(GpuDrawGroup x, GpuDrawGroup y)
        {
            var order = x.ProgramId.CompareTo(y.ProgramId);
            if (order != 0) return order;
            order = PipelineVariants.FacingIndex(x.Facing).CompareTo(PipelineVariants.FacingIndex(y.Facing));
            if (order != 0) return order;
            order = x.MaterialKey.CompareTo(y.MaterialKey);
            if (order != 0) return order;
            order = x.Primitive.VertexBuffer.Index.CompareTo(y.Primitive.VertexBuffer.Index);
            return order != 0 ? order : x.Index.CompareTo(y.Index);
        }
    }

    private void Upload()
    {
        EnsureBuffers();
        if (_dirtySlots.Count > 0)
        {
            var dirty = CollectionsMarshal.AsSpan(_dirtySlots);
            dirty.Sort();
            UploadedSlots = dirty.Length;
            foreach (var (start, count) in Runs(dirty))
            {
                _renderer.UpdateBuffer<DrawUniformsGpu>(_drawBuffer,
                    (ulong)start * (ulong)Unsafe.SizeOf<DrawUniformsGpu>(), _draws.AsSpan(start, count));
                _renderer.UpdateBuffer<GpuInstanceGpu>(_instanceBuffer,
                    (ulong)start * (ulong)Unsafe.SizeOf<GpuInstanceGpu>(), _records.AsSpan(start, count));
            }
            foreach (var slot in dirty) _dirty[slot] = false;
            _dirtySlots.Clear();
        }
        if (_unsetLevels.Count > 0)
        {
            var unset = CollectionsMarshal.AsSpan(_unsetLevels);
            unset.Sort();
            foreach (var (start, count) in Runs(unset))
            {
                if (_unset.Length < count)
                {
                    _unset = new uint[DrawBufferCapacity.Grow(_unset.Length, count)];
                    _unset.AsSpan().Fill(uint.MaxValue);
                }
                _renderer.UpdateBuffer<uint>(_lodStateBuffer, (ulong)start * sizeof(uint), _unset.AsSpan(0, count));
            }
            _unsetLevels.Clear();
        }
        if (_previousDirtySlots.Count > 0)
        {
            var dirty = CollectionsMarshal.AsSpan(_previousDirtySlots);
            dirty.Sort();
            foreach (var (start, count) in Runs(dirty))
                _renderer.UpdateBuffer<Matrix4x4>(_previousBuffer,
                    (ulong)start * (ulong)Unsafe.SizeOf<Matrix4x4>(), _previous.AsSpan(start, count));
            foreach (var slot in dirty) _previousDirty[slot] = false;
            _previousDirtySlots.Clear();
        }
    }

    private static RunEnumerator Runs(ReadOnlySpan<int> sorted) => new(sorted);

    private ref struct RunEnumerator(ReadOnlySpan<int> sorted)
    {
        private readonly ReadOnlySpan<int> _sorted = sorted;
        private int _next;

        public (int Start, int Count) Current { get; private set; }

        public readonly RunEnumerator GetEnumerator() => this;

        public bool MoveNext()
        {
            if (_next >= _sorted.Length) return false;
            var start = _sorted[_next];
            var end = start + 1;
            _next++;
            while (_next < _sorted.Length && _sorted[_next] == end)
            {
                end++;
                _next++;
            }
            Current = (start, end - start);
            return true;
        }
    }

    /// <summary>Grows the slot buffers to the slot arrays; a grown store uploads every slot again.</summary>
    private void EnsureBuffers()
    {
        if (_slotCapacity >= _instances.Length && _drawBuffer.IsValid) return;
        var capacity = Math.Max(_instances.Length, DrawBufferCapacity.Initial);
        DestroySlotBuffers();
        _slotCapacity = capacity;
        _drawBuffer = _renderer.CreateBuffer(new BufferDesc("PbrGpuInstanceDraws", DrawBytes,
            BufferUsage.Storage | BufferUsage.CopyDst | BufferUsage.CopySrc));
        _instanceBuffer = _renderer.CreateBuffer(new BufferDesc("PbrGpuInstances", InstanceBytes,
            BufferUsage.Storage | BufferUsage.CopyDst | BufferUsage.CopySrc));
        _previousBuffer = _renderer.CreateBuffer(new BufferDesc("PbrGpuPreviousModels", PreviousModelBytes,
            BufferUsage.Storage | BufferUsage.CopyDst));
        _lodStateBuffer = _renderer.CreateBuffer(new BufferDesc("PbrGpuLodStates", LodStateBytes,
            BufferUsage.Storage | BufferUsage.CopyDst | BufferUsage.CopySrc));
        _dirtySlots.Clear();
        _previousDirtySlots.Clear();
        _unsetLevels.Clear();
        for (var slot = 0; slot < _slotCount; slot++)
        {
            _dirty[slot] = true;
            _dirtySlots.Add(slot);
            _previousDirty[slot] = true;
            _previousDirtySlots.Add(slot);
            _unsetLevels.Add(slot);
        }
    }

    private void ComputeWorldBounds()
    {
        _boundsDirty = false;
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        for (var slot = 0; slot < _slotCount; slot++)
        {
            if (_instances[slot] is null) continue;
            min = Vector3.Min(min, _boxMin[slot]);
            max = Vector3.Max(max, _boxMax[slot]);
        }
        _worldMin = min;
        _worldMax = max;
    }

    /// <summary>The box around a mesh entry's eight bound corners through a model transform.</summary>
    private static void WorldBox(MeshEntry entry, in Matrix4x4 model, out Vector3 min, out Vector3 max)
    {
        min = new Vector3(float.MaxValue);
        max = new Vector3(float.MinValue);
        for (var c = 0; c < 8; c++)
        {
            var corner = new Vector3(
                (c & 1) == 0 ? entry.Min.X : entry.Max.X,
                (c & 2) == 0 ? entry.Min.Y : entry.Max.Y,
                (c & 4) == 0 ? entry.Min.Z : entry.Max.Z);
            var world = Vector3.Transform(corner, model);
            min = Vector3.Min(min, world);
            max = Vector3.Max(max, world);
        }
    }

    private void DestroySlotBuffers()
    {
        if (_drawBuffer.IsValid) _renderer.DestroyBuffer(_drawBuffer);
        if (_instanceBuffer.IsValid) _renderer.DestroyBuffer(_instanceBuffer);
        if (_previousBuffer.IsValid) _renderer.DestroyBuffer(_previousBuffer);
        if (_lodStateBuffer.IsValid) _renderer.DestroyBuffer(_lodStateBuffer);
        _drawBuffer = _instanceBuffer = _previousBuffer = _lodStateBuffer = default;
        _slotCapacity = 0;
    }

    public void Dispose()
    {
        DestroySlotBuffers();
        _tableBuffer.Dispose(_renderer);
    }
}

/// <summary>A storage buffer recreated larger, its contents dropped, when what it must hold outgrows it.</summary>
internal struct GrowableBuffer
{
    public BufferHandle Buffer;
    public ulong Bytes;

    /// <param name="most">What growing ahead of <paramref name="bytes"/> stops at: the limit of a buffer that is bound whole.</param>
    public void Ensure(IRenderer renderer, string name, ulong bytes, BufferUsage usage = BufferUsage.None, ulong most = ulong.MaxValue)
    {
        bytes = Math.Max(16UL, bytes);
        if (Buffer.IsValid && Bytes >= bytes) return;
        var capacity = (Math.Max(bytes, Math.Min(Bytes * 2, most)) + 15) & ~15UL;
        Dispose(renderer);
        Buffer = renderer.CreateBuffer(new BufferDesc(name, capacity,
            BufferUsage.Storage | BufferUsage.CopyDst | BufferUsage.CopySrc | usage));
        Bytes = capacity;
    }

    public void Write<T>(IRenderer renderer, string name, ReadOnlySpan<T> data) where T : unmanaged
    {
        Ensure(renderer, name, (ulong)data.Length * (ulong)Unsafe.SizeOf<T>());
        if (!data.IsEmpty) renderer.UpdateBuffer(Buffer, 0, data);
    }

    public void Dispose(IRenderer renderer)
    {
        if (Buffer.IsValid) renderer.DestroyBuffer(Buffer);
        Buffer = default;
        Bytes = 0;
    }
}
