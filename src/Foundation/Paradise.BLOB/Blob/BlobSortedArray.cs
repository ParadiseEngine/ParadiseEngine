using System;
using System.Runtime.InteropServices;

namespace Paradise.BLOB;

/// <summary>A read-only map baked into a blob: values behind keys sorted so a lookup binary-searches them.</summary>
/// <remarks>
/// Keys are ordered and matched by their bytes, the <c>sizeof(TKey)</c> bytes the blob stores, compared
/// lexicographically as unsigned bytes. Neither <see cref="object.GetHashCode"/> nor <see cref="object.Equals(object)"/>
/// takes part, so a blob built in one process reads the same in any other, on any runtime: a hash code may be
/// seeded per process (<see cref="HashCode"/>, records) or change between runtime versions, and an order baked
/// from one would not be found by another.
/// <para>
/// A key is found by the same bytes it was stored with. For most key types that is <see cref="object.Equals(object)"/>;
/// where it is not, the bytes decide: <c>-0.0</c> does not find a key stored as <c>0.0</c>, and a NaN key is found by
/// the same NaN. A key type with padding must have its padding zeroed, as default construction does.
/// </para>
/// </remarks>
public struct BlobSortedArray<TKey, TValue>
    where TKey : unmanaged
    where TValue : unmanaged
{
    public BlobArray<TKey> Keys;
    public BlobArray<TValue> Values;

    public int Length => Values.Length;

    public ref TValue this[TKey key]
    {
        get
        {
            var index = IndexOfKey(key);
            if (index < 0) throw new ArgumentException($"Key not found: {key}", nameof(key));
            return ref Values[index];
        }
    }

    /// <summary>The index of <paramref name="key"/> in <see cref="Keys"/> and <see cref="Values"/>, or -1 where it is absent.</summary>
    public int IndexOfKey(TKey key)
    {
        var keyBytes = BytesOf(in key);
        var keys = Keys.ToSpan();
        int low = 0;
        int high = keys.Length - 1;
        while (low <= high)
        {
            int middle = low + ((high - low) >> 1);
            int order = BytesOf(in keys[middle]).SequenceCompareTo(keyBytes);
            if (order == 0) return middle;
            if (order < 0) low = middle + 1;
            else high = middle - 1;
        }
        return -1;
    }

    /// <summary>The order keys are stored in: lexicographic over their bytes.</summary>
    public static int CompareKeys(in TKey left, in TKey right) => BytesOf(in left).SequenceCompareTo(BytesOf(in right));

    static ReadOnlySpan<byte> BytesOf(in TKey key) => MemoryMarshal.AsBytes(new ReadOnlySpan<TKey>(in key));
}
