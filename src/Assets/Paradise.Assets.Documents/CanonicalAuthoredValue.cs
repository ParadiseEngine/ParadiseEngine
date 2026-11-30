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

    public int GetInt32() => checked((int)GetInt64());
    public uint GetUInt32() => checked((uint)GetInt64());
    public ulong GetUInt64() => checked((ulong)GetInt64());

    public long GetInt64() => TryGetInt64(out var integer) ? integer : throw NotA("an integer");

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
