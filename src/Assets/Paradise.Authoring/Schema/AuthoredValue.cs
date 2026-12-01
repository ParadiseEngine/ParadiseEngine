using System.Buffers;
using System.Text.Json;

namespace Paradise.Authoring;

/// <summary>The shape of one authored payload value.</summary>
public enum AuthoredValueKind
{
    Null,
    Object,
    Array,
    String,
    Number,
    Bool,
}

/// <summary>A read-only view of one authored payload value, which generated readers walk so one
/// <c>[Authored]</c> record materializes from any document format.</summary>
/// <remarks>
/// <see cref="JsonAuthoredValue"/> reads the baked JSON export contract; the canonical TOML model has its
/// own implementation. Payloads are read at load, not per frame, so walking them through this interface
/// rather than a concrete document's structs is affordable. That is a judgement, not a measurement, and
/// should be measured if a level's component count ever makes load time matter.
/// </remarks>
public interface IAuthoredValue<TSelf> where TSelf : IAuthoredValue<TSelf>
{
    AuthoredValueKind Kind { get; }

    /// <summary>An object's properties, in document order.</summary>
    /// <exception cref="InvalidOperationException">The value is not an object.</exception>
    IEnumerable<KeyValuePair<string, TSelf>> Properties { get; }

    /// <summary>An array's elements, in order.</summary>
    /// <exception cref="InvalidOperationException">The value is not an array.</exception>
    IEnumerable<TSelf> Items { get; }

    /// <remarks>Every implementation fails a scalar getter the way <see cref="JsonElement"/> does, so a
    /// caller handles a bad payload the same whatever its format: a value of the wrong kind throws
    /// <see cref="InvalidOperationException"/>, and a number the requested type cannot hold (out of range,
    /// or not integral for an integer getter) throws <see cref="FormatException"/>.</remarks>
    float GetSingle();
    double GetDouble();
    int GetInt32();
    long GetInt64();
    uint GetUInt32();
    ulong GetUInt64();

    /// <summary>The number as a 64-bit integer, or false when it is not integral.</summary>
    bool TryGetInt64(out long value);

    bool GetBoolean();
    string? GetString();
}

/// <summary>An authored payload value in the baked JSON export contract.</summary>
public readonly struct JsonAuthoredValue(JsonElement element) : IAuthoredValue<JsonAuthoredValue>
{
    public JsonElement Element => element;

    public AuthoredValueKind Kind => element.ValueKind switch
    {
        JsonValueKind.Object => AuthoredValueKind.Object,
        JsonValueKind.Array => AuthoredValueKind.Array,
        JsonValueKind.String => AuthoredValueKind.String,
        JsonValueKind.Number => AuthoredValueKind.Number,
        JsonValueKind.True or JsonValueKind.False => AuthoredValueKind.Bool,
        _ => AuthoredValueKind.Null,
    };

    public IEnumerable<KeyValuePair<string, JsonAuthoredValue>> Properties => EnumerateProperties(element);

    public IEnumerable<JsonAuthoredValue> Items => EnumerateItems(element);

    public float GetSingle() => element.GetSingle();
    public double GetDouble() => element.GetDouble();
    public int GetInt32() => element.GetInt32();
    public long GetInt64() => element.GetInt64();
    public uint GetUInt32() => element.GetUInt32();
    public ulong GetUInt64() => element.GetUInt64();
    public bool TryGetInt64(out long value) => element.TryGetInt64(out value);
    public bool GetBoolean() => element.GetBoolean();
    public string? GetString() => element.GetString();

    private static IEnumerable<KeyValuePair<string, JsonAuthoredValue>> EnumerateProperties(JsonElement element)
    {
        foreach (var property in element.EnumerateObject())
            yield return new KeyValuePair<string, JsonAuthoredValue>(property.Name, new JsonAuthoredValue(property.Value));
    }

    private static IEnumerable<JsonAuthoredValue> EnumerateItems(JsonElement element)
    {
        foreach (var item in element.EnumerateArray())
            yield return new JsonAuthoredValue(item);
    }
}

/// <summary>Conversions between authored value formats.</summary>
public static class AuthoredValues
{
    /// <summary>The value as a JSON element, for a registry that reads only JSON.</summary>
    public static JsonElement ToJson<TValue>(TValue value) where TValue : IAuthoredValue<TValue>
    {
        if (value is JsonAuthoredValue json) return json.Element;
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
            Write(writer, value);
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static void Write<TValue>(Utf8JsonWriter writer, TValue value) where TValue : IAuthoredValue<TValue>
    {
        switch (value.Kind)
        {
            case AuthoredValueKind.Object:
                writer.WriteStartObject();
                foreach (var (name, property) in value.Properties)
                {
                    writer.WritePropertyName(name);
                    Write(writer, property);
                }
                writer.WriteEndObject();
                break;
            case AuthoredValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.Items) Write(writer, item);
                writer.WriteEndArray();
                break;
            case AuthoredValueKind.String:
                writer.WriteStringValue(value.GetString());
                break;
            case AuthoredValueKind.Number:
                if (value.TryGetInt64(out var integer)) writer.WriteNumberValue(integer);
                else writer.WriteNumberValue(value.GetDouble());
                break;
            case AuthoredValueKind.Bool:
                writer.WriteBooleanValue(value.GetBoolean());
                break;
            default:
                writer.WriteNullValue();
                break;
        }
    }
}
