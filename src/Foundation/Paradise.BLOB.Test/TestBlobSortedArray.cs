using System;
using System.Collections.Generic;
using System.Linq;

namespace Paradise.BLOB.Test;

public class TestBlobSortedArray
{
    readonly struct Key : IEquatable<Key>
    {
        public readonly int Value;

        public Key(int value)
        {
            Value = value;
        }

        public bool Equals(Key other)
        {
            return Value == other.Value;
        }

        public override bool Equals(object? obj)
        {
            return obj is Key other && Equals(other);
        }

        public override int GetHashCode()
        {
            return Value % 100;
        }

        public static implicit operator Key(int value) => new Key(value);
    }

    [Test]
    public void should_create_empty_sorted_array()
    {
        var builder = new SortedArrayBuilder<int, int>();
        var blob = builder.CreateManagedBlobAssetReference();
        Assert.That(blob.Value.Length, Is.EqualTo(0));
    }

    [Test]
    public void should_throw_if_key_is_not_found()
    {
        var builder = new SortedArrayBuilder<int, int>();
        var blob = builder.CreateManagedBlobAssetReference();
        Assert.Catch<Exception>(() =>
        {
            ref var _ = ref blob.Value[0];
        });
    }

    [Test]
    public void should_create_sorted_array_from_dictionary()
    {
        var map = new Dictionary<int, int>
        {
            {1, 1},
            {2, 2},
            {100, 100},
            {101, 101},
            {102, 102},
            {103, 103},
            {3, 3},
            {1003, 1003},
            {1001, 1001},
            {1005, 1005},
        };

        var builder = new SortedArrayBuilder<int, int>(map);
        var blob = builder.CreateManagedBlobAssetReference();
        Assert.That(blob.Value.Length, Is.EqualTo(map.Count));
        foreach (var pair in map) Assert.That(blob.Value[pair.Key], Is.EqualTo(pair.Value), $"key = {pair.Key}");
    }

    [Test]
    public void should_create_sorted_array_from_dictionary_with_duplicated_hash_code()
    {
        var map = new Dictionary<Key, int>
        {
            {1, 1},
            {2, 2},
            {100, 100},
            {101, 101},
            {102, 102},
            {103, 103},
            {3, 3},
            {1003, 1003},
            {1001, 1001},
            {1005, 1005},
        };

        var builder = new SortedArrayBuilder<Key, int>(map);
        var blob = builder.CreateManagedBlobAssetReference();
        Assert.That(blob.Value.Length, Is.EqualTo(map.Count));
        foreach (var pair in map) Assert.That(blob.Value[pair.Key], Is.EqualTo(pair.Value), $"key = {pair.Key.Value}");
    }

    /// <summary>A key whose hash code depends on a seed that differs between processes, as <see cref="HashCode"/>'s does.</summary>
    readonly struct SeededKey : IEquatable<SeededKey>
    {
        public static int Seed;
        public readonly int Value;
        public SeededKey(int value) => Value = value;
        public bool Equals(SeededKey other) => Value == other.Value;
        public override bool Equals(object? obj) => obj is SeededKey other && Equals(other);
        public override int GetHashCode() => (Value * 31) ^ Seed;
    }

    /// <summary>A key that Equals nothing, not even itself, so a dictionary holds two with the same bytes.</summary>
    readonly struct NeverEqualKey : IEquatable<NeverEqualKey>
    {
        public readonly int Value;
        public NeverEqualKey(int value) => Value = value;
        public bool Equals(NeverEqualKey other) => false;
        public override bool Equals(object? obj) => false;
        public override int GetHashCode() => Value;
    }

    /// <summary>A blob built in one process is read in another, where the key type's hash codes differ (#349):
    /// the order must not come from GetHashCode.</summary>
    [Test]
    public void lookup_does_not_depend_on_the_key_types_hash_code()
    {
        var values = Enumerable.Range(0, 200).Select(i => i * 7919).ToArray();
        SeededKey.Seed = 0x5EED;
        var blob = new SortedArrayBuilder<SeededKey, int>(values.Select(v => (new SeededKey(v), v))).CreateManagedBlobAssetReference();

        SeededKey.Seed = unchecked((int)0xA5A5_0F0F);
        foreach (var value in values) Assert.That(blob.Value[new SeededKey(value)], Is.EqualTo(value), $"key = {value}");
        Assert.That(blob.Value.IndexOfKey(new SeededKey(-1)), Is.EqualTo(-1));
    }

    /// <summary>The stored order is the persisted contract: keys sorted by their bytes, lexicographically.</summary>
    [Test]
    public void keys_are_stored_in_the_order_of_their_bytes()
    {
        var blob = new SortedArrayBuilder<int, int>(new Dictionary<int, int> { { 1, 10 }, { 256, 2560 }, { 2, 20 }, { -1, -10 } })
            .CreateManagedBlobAssetReference();

        // Little-endian bytes: 256 = 00 01 00 00, 1 = 01 00 00 00, 2 = 02 00 00 00, -1 = FF FF FF FF.
        Assert.That(blob.Value.Keys.ToArray(), Is.EqualTo(new[] { 256, 1, 2, -1 }));
        Assert.That(blob.Value.Values.ToArray(), Is.EqualTo(new[] { 2560, 10, 20, -10 }));
    }

    /// <summary>Keys are found by their bytes: NaN finds itself, and -0.0 does not find 0.0.</summary>
    [Test]
    public void floating_point_keys_are_matched_by_their_bytes()
    {
        var blob = new SortedArrayBuilder<double, int>(new (double, int)[] { (0.0, 1), (double.NaN, 3), (1.5, 4) })
            .CreateManagedBlobAssetReference();

        Assert.That(blob.Value[0.0], Is.EqualTo(1));
        Assert.That(blob.Value[double.NaN], Is.EqualTo(3));
        Assert.That(blob.Value[1.5], Is.EqualTo(4));
        Assert.That(blob.Value.IndexOfKey(-0.0), Is.EqualTo(-1));
    }

    /// <summary>Two keys a dictionary keeps apart but whose bytes are the same could never both be found.</summary>
    [Test]
    public void keys_with_the_same_bytes_are_refused()
    {
        var builder = new SortedArrayBuilder<NeverEqualKey, int>(new (NeverEqualKey, int)[] { (new NeverEqualKey(5), 1), (new NeverEqualKey(5), 2) });
        Assert.That(builder.Builders.Count, Is.EqualTo(2));
        Assert.Catch<ArgumentException>(() => builder.CreateManagedBlobAssetReference());
    }

    public static IEnumerable<int> GetRandomSeeds50()
    {
        return Enumerable.Range(0, 50);
    }

    [Test]
    [MethodDataSource(nameof(GetRandomSeeds50))]
    public void should_create_sorted_array_from_random_array(int seed)
    {
        var random = new Random(seed);
        var randomArray = Enumerable.Range(0, 1000).Select(_ => random.Next()).Distinct().ToArray();
        var builder = new SortedArrayBuilder<Key, int>(randomArray.Select(v => (new Key(v), v)));
        var blob = builder.CreateManagedBlobAssetReference();
        Assert.That(blob.Value.Length, Is.EqualTo(randomArray.Length));
        foreach (var key in randomArray) Assert.That(blob.Value[key], Is.EqualTo(key), $"key = {key}");
    }
}
