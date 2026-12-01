using Paradise.Authoring;

namespace Paradise.Assets.Documents;

/// <summary>An authored payload value in the canonical TOML model, so a generated <c>[Authored]</c> reader
/// materializes a record straight from a TOML document, without a JSON bake.</summary>
/// <remarks>Wraps the model's vocabulary: <see cref="bool"/>, <see cref="long"/>, <see cref="double"/>,
/// <see cref="string"/>, <see cref="CanonicalTomlTable"/> and <see cref="CanonicalInlineTable"/> objects,
/// arrays of scalars or inline tables, and arrays of tables. TOML has no null; a null wraps an absent value.
/// An integer reads as a float, since TOML writes a whole-number float either way.</remarks>
public readonly struct CanonicalAuthoredValue(object? value) : IAuthoredValue<CanonicalAuthoredValue>
{
    public object? Value => value;

    public AuthoredValueKind Kind => value switch
    {
        null => AuthoredValueKind.Null,
        bool => AuthoredValueKind.Bool,
        long or double => AuthoredValueKind.Number,
        string => AuthoredValueKind.String,
        CanonicalTomlTable or CanonicalInlineTable => AuthoredValueKind.Object,
        IEnumerable<CanonicalTomlTable> or IEnumerable<object> => AuthoredValueKind.Array,
        _ => throw new InvalidOperationException($"{value.GetType().Name} is outside the canonical TOML vocabulary."),
    };

    public IEnumerable<KeyValuePair<string, CanonicalAuthoredValue>> Properties => value switch
    {
        CanonicalTomlTable table => Wrap(table),
        CanonicalInlineTable inline => Wrap(inline),
        _ => throw NotA("an object"),
    };

    public IEnumerable<CanonicalAuthoredValue> Items => value switch
    {
        IEnumerable<CanonicalTomlTable> tables => tables.Select(static table => new CanonicalAuthoredValue(table)),
        IEnumerable<object> items => items.Select(static item => new CanonicalAuthoredValue(item)),
        _ => throw NotA("an array"),
    };

    public float GetSingle() => (float)GetDouble();

    public double GetDouble() => value switch
    {
        double number => number,
        long integer => integer,
        _ => throw NotA("a number"),
    };

    public int GetInt32()
    {
        var whole = Integer("Int32");
        return whole is >= int.MinValue and <= int.MaxValue ? (int)whole : throw OutOfRange("Int32");
    }

    public uint GetUInt32()
    {
        var whole = Integer("UInt32");
        return whole is >= 0 and <= uint.MaxValue ? (uint)whole : throw OutOfRange("UInt32");
    }

    public ulong GetUInt64()
    {
        var whole = Integer("UInt64");
        return whole >= 0 ? (ulong)whole : throw OutOfRange("UInt64");
    }

    public long GetInt64() => Integer("Int64");

    /// <summary>The integer, failing as <see cref="System.Text.Json.JsonElement"/> does: a number that is not
    /// integral is a <see cref="FormatException"/>, a value that is not a number an
    /// <see cref="InvalidOperationException"/>.</summary>
    private long Integer(string type) => value switch
    {
        long whole => whole,
        double => throw OutOfRange(type),
        _ => throw NotA("an integer"),
    };

    private FormatException OutOfRange(string type) =>
        new($"The number {Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)} does not fit {type}.");

    public bool TryGetInt64(out long integer)
    {
        if (value is long whole)
        {
            integer = whole;
            return true;
        }
        integer = 0;
        return false;
    }

    public bool GetBoolean() => value is bool flag ? flag : throw NotA("a boolean");

    public string? GetString() => value switch
    {
        string text => text,
        null => null,
        _ => throw NotA("a string"),
    };

    private InvalidOperationException NotA(string expected) =>
        new($"The value is {(value is null ? "absent" : $"a {value.GetType().Name}")}, not {expected}.");

    private static IEnumerable<KeyValuePair<string, CanonicalAuthoredValue>> Wrap(IEnumerable<KeyValuePair<string, object>> pairs) =>
        pairs.Select(static pair => new KeyValuePair<string, CanonicalAuthoredValue>(pair.Key, new CanonicalAuthoredValue(pair.Value)));
}
