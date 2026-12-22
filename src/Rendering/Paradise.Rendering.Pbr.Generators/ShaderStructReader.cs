namespace Paradise.Rendering.Pbr.Generators;

/// <summary>Collects the structs a project's programs lay out in constant and structured buffers, each once, from their
/// reflection JSON.</summary>
/// <remarks>Programs share structs through headers, so one struct arrives from many programs: it must be laid out alike in all
/// of them, which one C# struct per name relies on.</remarks>
internal sealed class ShaderStructReader(IReadOnlyCollection<string> excluded)
{
    private readonly Dictionary<string, (ShaderType Type, string Layout, string Program)> _structs = new(StringComparer.Ordinal);
    private readonly HashSet<string> _excludedSeen = new(StringComparer.Ordinal);

    /// <summary>The structs read so far, by name.</summary>
    public IEnumerable<ShaderType> Structs =>
        _structs.Values.Select(static entry => entry.Type).OrderBy(static type => type.StructName, StringComparer.Ordinal);

    /// <summary>Excluded names no program declares: a stale exclusion.</summary>
    public IEnumerable<string> UnknownExclusions => excluded.Where(name => !_excludedSeen.Contains(name));

    /// <summary>Adds the structs of <paramref name="program"/>'s buffers.</summary>
    /// <returns>Why a struct could not be mirrored, each naming it.</returns>
    /// <exception cref="FormatException">The text is not JSON.</exception>
    public List<string> Add(string program, string json)
    {
        var read = new ShaderParameters();
        if (MiniJson.Parse(json) is not Dictionary<string, object?> root || ShaderParameterReader.List(root, "parameters") is not { } parameters)
            return ["the reflection lists no parameters"];

        foreach (var item in parameters)
        {
            if (item is not Dictionary<string, object?> parameter || ShaderParameterReader.Object(parameter, "type") is not { } type) continue;
            var buffer = ShaderParameterReader.Text(parameter, "name") ?? "";
            var element = ShaderParameterReader.Text(type, "kind") switch
            {
                "constantBuffer" => ShaderParameterReader.Object(type, "elementType"),
                "resource" when ShaderParameterReader.Text(type, "baseShape") == "structuredBuffer" => ShaderParameterReader.Object(type, "resultType"),
                _ => null,
            };
            if (element is null || ShaderParameterReader.Text(element, "kind") != "struct") continue;
            var name = ShaderParameterReader.Text(element, "name") ?? "";
            if (excluded.Contains(name))
            {
                _excludedSeen.Add(name);
                continue;
            }

            if (ShaderParameterReader.ConstantBufferSize(type) is { } size)
                ShaderParameterReader.ReadStruct(read, buffer, element, size, topLevel: true);
            else if (Stride(element) is { } stride)
                ShaderParameterReader.ReadStruct(read, buffer, element, stride, topLevel: true);
            else
                read.Problems.Add($"struct '{name}' of buffer '{buffer}' has no layout that can be derived");
        }

        if (read.Problems.Count > 0) return read.Problems;
        foreach (var type in read.Structs)
        {
            if (excluded.Contains(type.StructName))
            {
                _excludedSeen.Add(type.StructName);
                continue;
            }

            var layout = LayoutOf(type);
            if (!_structs.TryGetValue(type.StructName, out var known))
                _structs.Add(type.StructName, (type, layout, program));
            else if (known.Layout != layout)
                read.Problems.Add($"struct '{type.StructName}' is laid out as [{layout}], but as [{known.Layout}] in '{known.Program}'; rename one");
        }

        return read.Problems;
    }

    private static string LayoutOf(ShaderType type) =>
        string.Join(", ", type.Fields.Select(static field => $"{field.Name}@{field.Offset}+{field.Size} {TypeOf(field.Type)}")
            .Append($"{type.StructSize} bytes"));

    private static string TypeOf(ShaderType type) => type.Kind switch
    {
        ShaderTypeKind.Struct => type.StructName,
        ShaderTypeKind.Array => $"{TypeOf(type.Element!)}[{type.Count}]/{type.Stride}",
        _ => $"{type.Scalar}x{type.Components}",
    };

    /// <summary>A structured buffer element's stride, which Slang does not reflect: the struct's end, rounded up to its
    /// alignment. Must agree with ShaderProgramLoader.StorageBlock.</summary>
    private static uint? Stride(Dictionary<string, object?> element)
    {
        if (AlignmentOf(element) is not { } alignment || ShaderParameterReader.List(element, "fields") is not { } fields) return null;
        var end = 0u;
        foreach (var item in fields)
        {
            if (item is not Dictionary<string, object?> field || ShaderParameterReader.Object(field, "binding") is not { } binding
                || ShaderParameterReader.Number(binding, "offset") is not { } offset || ShaderParameterReader.Number(binding, "size") is not { } size)
                return null;
            end = Math.Max(end, (uint)(offset + size));
        }

        return (end + alignment - 1) / alignment * alignment;
    }

    private static uint? AlignmentOf(Dictionary<string, object?> type)
    {
        switch (ShaderParameterReader.Text(type, "kind"))
        {
            case "scalar":
                return ShaderParameterReader.Text(type, "scalarType") is "float32" or "int32" or "uint32" ? 4u : null;
            case "vector":
                return VectorAlignment(ShaderParameterReader.Number(type, "elementCount"));
            case "matrix":
                return VectorAlignment(ShaderParameterReader.Number(type, "columnCount"));
            case "array":
                return ShaderParameterReader.Object(type, "elementType") is { } element ? AlignmentOf(element) : null;
            case "struct" when ShaderParameterReader.List(type, "fields") is { Count: > 0 } fields:
                var widest = 0u;
                foreach (var item in fields)
                {
                    if (item is not Dictionary<string, object?> field || ShaderParameterReader.Object(field, "type") is not { } fieldType
                        || AlignmentOf(fieldType) is not { } alignment)
                        return null;
                    widest = Math.Max(widest, alignment);
                }

                return widest;
            default:
                return null;
        }
    }

    private static uint? VectorAlignment(double? components) => components switch
    {
        2 => 8u,
        3 or 4 => 16u,
        _ => null,
    };
}
