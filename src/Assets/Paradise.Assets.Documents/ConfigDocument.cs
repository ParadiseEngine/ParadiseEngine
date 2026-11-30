namespace Paradise.Assets.Documents;

/// <summary>Validates and formats schema-free TOML as canonical TOML or JSON.</summary>
/// <remarks>Returned text omits comments; the caller controls whether and where it is written.</remarks>
public static class ConfigDocument
{
    public static bool TryCanonicalize(string toml, out string canonical, out string error)
    {
        ArgumentNullException.ThrowIfNull(toml);

        canonical = "";
        error = "";
        try
        {
            var table = TomlDocumentReader.Parse(toml, static problem => new FormatException(problem));
            var model = TomlDocumentReader.ToCanonical(table, "in the document", static problem => new FormatException(problem));
            canonical = CanonicalTomlWriter.WriteString(model);
            return true;
        }
        catch (FormatException failure)
        {
            error = failure.Message;
            return false;
        }
    }

    /// <summary>Parses a schema-free TOML document into the canonical model.</summary>
    /// <remarks>Wrap a table of it in <see cref="CanonicalAuthoredValue"/> to read an <c>[Authored]</c> record
    /// straight from TOML through a generated registry.</remarks>
    /// <exception cref="FormatException">The text is not a readable config document; the message names the problem.</exception>
    public static CanonicalTomlTable Parse(string toml, string sourceName)
    {
        ArgumentNullException.ThrowIfNull(toml);

        var table = TomlDocumentReader.Parse(toml, problem => new FormatException($"{sourceName}: {problem}"));
        return TomlDocumentReader.ToCanonical(table, "in the document", problem => new FormatException($"{sourceName}: {problem}"));
    }

    /// <summary>Renders a config as JSON through <see cref="CanonicalJson"/> (integral floats become integers; <c>inf</c>/<c>nan</c> are refused).</summary>
    /// <exception cref="FormatException">The text is not a readable config document, or holds a float JSON cannot carry.</exception>
    public static string ToJson(string toml, string sourceName)
    {
        var model = Parse(toml, sourceName);

        try
        {
            // JsonNode.ToJsonString, not JsonSerializer.Serialize: no reflection, so AOT-safe.
            return CanonicalJson.ToNode(model).ToJsonString(s_jsonOptions);
        }
        catch (FormatException failure)
        {
            throw new FormatException($"{sourceName}: {failure.Message}", failure);
        }
    }

    private static readonly System.Text.Json.JsonSerializerOptions s_jsonOptions = new() { WriteIndented = true };
}
