using System;
using System.Collections.Generic;

namespace Paradise.Rendering.Internal;

/// <summary>Generation-tracked slot allocator mapping <c>(uint Index, uint Generation)</c>
/// handles to backend objects of type <typeparamref name="T"/>. Generation 0 is reserved as the
/// invalid sentinel — every issued handle has <c>Generation &gt;= 1</c>, matching the
/// <c>IsValid</c> contract on <c>Paradise.Rendering</c>'s handle structs.</summary>
internal sealed class SlotTable<T>
{
    private readonly List<Slot> _slots = new();
    private readonly Stack<uint> _free = new();

    private struct Slot
    {
        public T Value;
        public uint Generation;
        public bool Occupied;
    }

    public int Count => _slots.Count - _free.Count;

    public (uint Index, uint Generation) Add(T value)
    {
        if (_free.TryPop(out var index))
        {
            ref var slot = ref System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_slots)[(int)index];
            slot.Value = value;
            slot.Occupied = true;
            return (index, slot.Generation);
        }

        index = (uint)_slots.Count;
        _slots.Add(new Slot { Value = value, Generation = 1, Occupied = true });
        return (index, 1u);
    }

    public bool TryGet(uint index, uint generation, out T value)
    {
        if (index >= (uint)_slots.Count)
        {
            value = default!;
            return false;
        }

        var slot = _slots[(int)index];
        if (slot.Generation != generation || !slot.Occupied)
        {
            value = default!;
            return false;
        }

        value = slot.Value;
        return true;
    }

    public bool Remove(uint index, uint generation) => Detach(index, generation, out _);

    /// <summary>Extract the slot's current value and invalidate the slot on the owning thread.</summary>
    /// <remarks>Returns
    /// <c>false</c> if the handle is already stale. The caller takes ownership of <paramref name="value"/>
    /// and is responsible for releasing it (for example, calling native <c>Destroy()</c>).
    /// Public handles stop resolving immediately; the graphics API retains native allocations
    /// needed by already-submitted work. This table does not synchronize concurrent operations.</remarks>
    public bool Detach(uint index, uint generation, out T value)
    {
        if (index >= (uint)_slots.Count)
        {
            value = default!;
            return false;
        }
        ref var slot = ref System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_slots)[(int)index];
        if (slot.Generation != generation || !slot.Occupied)
        {
            value = default!;
            return false;
        }

        value = slot.Value;
        slot.Value = default!;
        slot.Occupied = false;
        unchecked { slot.Generation++; }
        if (slot.Generation == 0) slot.Generation = 1;

        _free.Push(index);
        return true;
    }

    /// <summary>The live values, for teardown.</summary>
    public IEnumerable<T> Values()
    {
        foreach (var slot in _slots)
            if (slot.Occupied)
                yield return slot.Value;
    }

    public void Clear()
    {
        _slots.Clear();
        _free.Clear();
    }
}
