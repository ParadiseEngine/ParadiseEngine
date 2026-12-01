using System;
using System.Collections.Generic;
using System.Linq;

namespace Paradise.BLOB;

/// <summary>Builds a <see cref="BlobSortedArray{TKey, TValue}"/>, storing keys in the order of their bytes.</summary>
public class SortedArrayBuilder<TKey, TValue> : Builder<BlobSortedArray<TKey, TValue>>
    where TKey : unmanaged
    where TValue : unmanaged
{
    public IReadOnlyDictionary<TKey, IBuilder<TValue>> Builders { get; }
    public IBuilder<TValue> this[TKey key] => Builders[key];

    public SortedArrayBuilder() : this(Enumerable.Empty<(TKey, TValue)>()) {}

    public SortedArrayBuilder(IEnumerable<(TKey key, TValue value)> items)
        : this(items.Select(t => (t.key, (IBuilder<TValue>)new ValueBuilder<TValue>(t.value))))
    {
    }

    public SortedArrayBuilder(IEnumerable<(TKey key, IBuilder<TValue> valueBuilder)> items)
    {
        Builders = items.ToDictionary(t => t.key, t => t.valueBuilder);
    }

    public SortedArrayBuilder(IReadOnlyDictionary<TKey, TValue> items)
        : this(items.Select(t => (t.Key,t.Value)))
    {
    }

    public SortedArrayBuilder(IReadOnlyDictionary<TKey, IBuilder<TValue>> items)
        : this(items.Select(t => (t.Key, t.Value)))
    {
    }

    protected override void BuildImpl(IBlobStream stream, ref BlobSortedArray<TKey, TValue> data)
    {
        var builder = new StructBuilder<BlobSortedArray<TKey, TValue>> { DataAlignment = DataAlignment, PatchAlignment = PatchAlignment };
        var nodes = Builders.ToArray();
        Array.Sort(nodes, static (left, right) => BlobSortedArray<TKey, TValue>.CompareKeys(left.Key, right.Key));
        for (int i = 1; i < nodes.Length; i++)
        {
            // The dictionary holds keys distinct by Equals; a lookup tells keys apart by their bytes.
            if (BlobSortedArray<TKey, TValue>.CompareKeys(nodes[i - 1].Key, nodes[i].Key) == 0)
                throw new ArgumentException($"Keys {nodes[i - 1].Key} and {nodes[i].Key} have the same bytes, so a lookup cannot tell them apart.");
        }
        builder.SetArray(ref builder.Value.Keys, nodes.Select(node => node.Key));
        builder.SetArray(ref builder.Value.Values, nodes.Select(node => node.Value));
        builder.Build(stream);
    }
}
