namespace Paradise.Rendering.Pbr.Generators;

/// <summary>Reads a program's own material parameters (group 2, binding 7 and up) from Slang's reflection JSON.</summary>
/// <remarks>Uniform blocks, sampled float textures and samplers become parameters. Storage buffers, storage textures and
/// acceleration structures are left to <c>extraEntries</c>; a block, texture or sampler the generator cannot mirror is
/// a problem that names it. Must agree with ShaderProgramLoader, whose reflection the layout check compares against.</remarks>
internal static class ShaderParameterReader
{
    /// <summary>MaterialResourceCache.StandardMaterialEntryCount: the first binding a custom program owns.</summary>
    public const uint FirstParameterBinding = 7;
    private const uint MaterialGroup = 2;

    /// <summary>The names ShaderProgramLoader binds as another kind than their declaration says, whatever their group.</summary>
    private static readonly Dictionary<string, string> s_loaderBindingTypes = new(StringComparer.Ordinal)
    {
        ["shadowTexture"] = "DepthTextureArray",
        ["shadowSampler"] = "ComparisonSampler",
        ["prepassDepthTexture"] = "UnfilterableFloatTexture",
        ["captureDepthTexture"] = "UnfilterableFloatTexture",
        ["motionDepthTexture"] = "UnfilterableFloatTexture",
        ["historyDepthTexture"] = "UnfilterableFloatTexture",
        ["sdfDepthTexture"] = "UnfilterableFloatTexture",
        ["sdfConeStarts"] = "UnfilterableFloatTexture",
        ["sdfEyeDepth"] = "UnfilterableFloatTexture",
        ["sdfFallbackSlots"] = "UnfilterableFloatTexture",
    };

    /// <exception cref="FormatException">The text is not JSON.</exception>
    public static ShaderParameters Read(string json)
    {
        var result = new ShaderParameters();
        if (MiniJson.Parse(json) is not Dictionary<string, object?> root || List(root, "parameters") is not { } parameters)
        {
            result.Problems.Add("the reflection lists no parameters");
            return result;
        }

        foreach (var item in parameters)
        {
            if (item is not Dictionary<string, object?> parameter
                || Object(parameter, "binding") is not { } binding
                || Text(binding, "kind") != "descriptorTableSlot"
                || (Number(binding, "space") ?? 0) != MaterialGroup
                || Number(binding, "index") is not { } index
                || index < FirstParameterBinding)
            {
                continue;
            }

            var name = Text(parameter, "name") ?? $"binding{index}";
            var type = Object(parameter, "type");
            switch (type is null ? null : Text(type, "kind"))
            {
                case "constantBuffer":
                    ReadBlock(result, name, (uint)index, type!);
                    break;
                case "samplerState":
                    result.Samplers.Add(new ShaderResource
                    {
                        Name = name,
                        Binding = (uint)index,
                        Type = s_loaderBindingTypes.TryGetValue(name, out var samplerType) ? samplerType : "Sampler",
                    });
                    break;
                case "resource":
                    ReadTexture(result, name, (uint)index, type!);
                    break;
                case "array" when Object(type!, "elementType") is { } element
                    && Text(element, "kind") is "constantBuffer" or "samplerState" or "resource" && IsSampled(element):
                    result.Problems.Add($"'{name}' (binding {index}) is an array of resources, which has no generated parameter; " +
                        "pass it through extraEntries or make it a single resource");
                    break;
            }
        }

        return result;
    }

    private static bool IsSampled(Dictionary<string, object?> type) => Text(type, "kind") != "resource"
        || (Text(type, "baseShape") is "texture2D" or "texture3D" or "textureCube" && Text(type, "access") is null or "read");

    private static void ReadTexture(ShaderParameters result, string name, uint binding, Dictionary<string, object?> type)
    {
        if (!IsSampled(type)) return;
        var shape = Text(type, "baseShape");
        var array = type.TryGetValue("array", out var flag) && flag is true;
        var sampleType = Object(type, "resultType") is { } resultType ? ScalarOf(resultType) : null;
        if (sampleType != "float32")
        {
            result.Problems.Add($"texture '{name}' (binding {binding}) samples {sampleType ?? "an unknown type"}; only float textures have a generated parameter");
            return;
        }

        string? bindingType = (shape, array) switch
        {
            ("texture2D", _) when s_loaderBindingTypes.TryGetValue(name, out var loaderType) => loaderType,
            ("texture2D", false) => "SampledTexture",
            ("texture2D", true) => "SampledTextureArray",
            ("texture3D", false) => "SampledTexture3D",
            _ => null,
        };
        if (bindingType is null)
        {
            result.Problems.Add($"texture '{name}' (binding {binding}) is a {shape}{(array ? " array" : "")}, which the engine does not bind; " +
                "use Texture2D, Texture2DArray or Texture3D");
            return;
        }

        result.Textures.Add(new ShaderResource { Name = name, Binding = binding, Type = bindingType });
    }

    private static string? ScalarOf(Dictionary<string, object?> type) => Text(type, "kind") switch
    {
        "scalar" => Text(type, "scalarType"),
        "vector" => Object(type, "elementType") is { } element ? Text(element, "scalarType") : null,
        _ => null,
    };

    private static void ReadBlock(ShaderParameters result, string name, uint binding, Dictionary<string, object?> type)
    {
        var element = Object(type, "elementType");
        var size = ConstantBufferSize(type);
        if (element is null || Text(element, "kind") != "struct" || size is null)
        {
            result.Problems.Add($"constant buffer '{name}' (binding {binding}) reflects no struct layout");
            return;
        }

        if (ReadStruct(result, name, element, size.Value, topLevel: true) is { } blockType)
            result.Blocks.Add(new ShaderBlock { Name = name, Binding = binding, Type = blockType });
    }

    /// <summary>A constant buffer's size, or null for another type.</summary>
    internal static uint? ConstantBufferSize(Dictionary<string, object?> type) =>
        Object(type, "elementVarLayout") is { } layout && Object(layout, "binding") is { } binding ? (uint?)Number(binding, "size") : null;

    internal static ShaderType? ReadStruct(ShaderParameters result, string where, Dictionary<string, object?> type, uint size, bool topLevel)
    {
        var name = Text(type, "name") ?? where.Replace('.', '_');
        if (result.Structs.FirstOrDefault(known => known.StructName == name) is { } known)
        {
            if (known.StructSize == size) return known;
            result.Problems.Add($"struct '{name}' is laid out in {known.StructSize} bytes in one place and {size} in '{where}'");
            return null;
        }

        var mirrored = new ShaderType { Kind = ShaderTypeKind.Struct, StructName = name, StructSize = size };
        result.Structs.Add(mirrored);
        if (ReadFields(result, where, type, topLevel) is not { } fields) return null;
        mirrored.Fields = fields;
        return mirrored;
    }

    private static List<ShaderField>? ReadFields(ShaderParameters result, string path, Dictionary<string, object?> structType, bool topLevel)
    {
        if (List(structType, "fields") is not { } source) return [];
        var fields = new List<ShaderField>();
        var complete = true;
        foreach (var item in source)
        {
            if (item is not Dictionary<string, object?> field) continue;
            var name = Text(field, "name") ?? "";
            var where = $"{path}.{name}";
            var binding = Object(field, "binding");
            if (binding is null || Text(binding, "kind") != "uniform" || Number(binding, "offset") is not { } offset
                || Number(binding, "size") is not { } size)
            {
                result.Problems.Add($"field '{where}' reflects no uniform offset");
                complete = false;
                continue;
            }

            var type = Object(field, "type") is { } typeNode
                ? ReadType(result, where, typeNode, (uint)size, binding)
                : null;
            if (type is null)
            {
                complete = false;
                continue;
            }

            var mirrored = new ShaderField { Name = name, Offset = (uint)offset, Size = (uint)size, Type = type };
            ReadAnnotations(result, where, field, mirrored, topLevel);
            fields.Add(mirrored);
        }

        return complete ? fields : null;
    }

    private static ShaderType? ReadType(ShaderParameters result, string where, Dictionary<string, object?> type, uint size,
        Dictionary<string, object?> binding)
    {
        switch (Text(type, "kind"))
        {
            case "scalar":
                {
                    var scalar = Text(type, "scalarType");
                    if (scalar is "float32" or "int32" or "uint32")
                        return new ShaderType { Kind = ShaderTypeKind.Scalar, Scalar = scalar };
                    // Slang emits a uniform bool as a WGSL bool, which WGSL refuses in a uniform buffer: the program would not compile.
                    result.Problems.Add(scalar == "bool"
                        ? $"field '{where}' is a bool, which WGSL cannot hold in a uniform buffer; declare it uint"
                        : $"field '{where}' is a {scalar}; generated structs mirror float, int and uint scalars");
                    return null;
                }
            case "vector":
                {
                    var count = (int)(Number(type, "elementCount") ?? 0);
                    var scalar = Object(type, "elementType") is { } element ? Text(element, "scalarType") : null;
                    if (scalar is "float32" or "int32" or "uint32" && count is >= 2 and <= 4)
                        return new ShaderType { Kind = ShaderTypeKind.Vector, Scalar = scalar, Components = count };
                    result.Problems.Add($"field '{where}' is a {Spelling(scalar)}{count}; generated structs mirror float, int and uint vectors of 2 to 4");
                    return null;
                }
            case "matrix":
                {
                    var rows = Number(type, "rowCount");
                    var columns = Number(type, "columnCount");
                    var scalar = Object(type, "elementType") is { } element ? Text(element, "scalarType") : null;
                    if (scalar == "float32" && rows == 4 && columns == 4 && size == 64)
                        return new ShaderType { Kind = ShaderTypeKind.Matrix, Scalar = scalar, Components = 16 };
                    result.Problems.Add($"field '{where}' is a {Spelling(scalar)}{rows}x{columns}; generated structs mirror float4x4 matrices only");
                    return null;
                }
            case "struct":
                return ReadStruct(result, where, type, size, topLevel: false);
            case "array":
                {
                    var count = (int)(Number(type, "elementCount") ?? 0);
                    var stride = (uint)(Number(type, "uniformStride") ?? Number(binding, "elementStride") ?? 0);
                    if (count <= 0 || stride == 0 || stride * (uint)count != size)
                    {
                        result.Problems.Add($"field '{where}' is an array without a fixed size and stride");
                        return null;
                    }

                    if (Object(type, "elementType") is not { } elementNode || Text(elementNode, "kind") == "array")
                    {
                        result.Problems.Add($"field '{where}' is an array of arrays; generated structs mirror one dimension");
                        return null;
                    }

                    var element = ReadType(result, where + "[]", elementNode, stride, binding);
                    return element is null ? null : new ShaderType { Kind = ShaderTypeKind.Array, Element = element, Count = count, Stride = stride };
                }
            default:
                result.Problems.Add($"field '{where}' is a {Text(type, "kind")}, which generated structs do not mirror");
                return null;
        }
    }

    private static string Spelling(string? scalar) => scalar switch
    {
        "float32" => "float",
        "int32" => "int",
        "uint32" => "uint",
        null => "unknown",
        _ => scalar,
    };

    /// <summary>[Range(min, max)] on a scalar, and [Default(...)] with one argument a component, from the field's user attributes.</summary>
    /// <remarks>Slang reflects user attributes but not field initializers, so a default is an attribute; Common/materialParameters.slang
    /// declares both.</remarks>
    private static void ReadAnnotations(ShaderParameters result, string where, Dictionary<string, object?> field, ShaderField mirrored, bool topLevel)
    {
        if (List(field, "userAttribs") is not { } attributes) return;
        foreach (var item in attributes)
        {
            if (item is not Dictionary<string, object?> attribute) continue;
            var name = Text(attribute, "name");
            if (name is not ("Range" or "Default" or "Default2" or "Default3" or "Default4")) continue;
            var arguments = (List(attribute, "arguments") ?? []).Select(argument => argument as double?).ToArray();
            if (arguments.Any(argument => argument is null))
            {
                result.Problems.Add($"field '{where}' has a [{name}] whose arguments are not all numbers");
                continue;
            }

            var values = arguments.Select(argument => argument!.Value).ToArray();
            var type = mirrored.Type;
            var scalar = type.Kind == ShaderTypeKind.Scalar;
            if (!topLevel)
            {
                result.Problems.Add($"field '{where}' has a [{name}], but annotations apply to a block's own fields, not a nested struct's");
            }
            else if (name == "Range")
            {
                if (!scalar || values.Length != 2 || values[0] > values[1])
                    result.Problems.Add($"field '{where}' has a [Range] that is not (minimum, maximum) on a float, int or uint");
                else if (type.Scalar != "float32" && values.Any(value => Math.Floor(value) != value))
                    result.Problems.Add($"field '{where}' is an integer with a fractional [Range]");
                else
                    (mirrored.Minimum, mirrored.Maximum) = (values[0], values[1]);
            }
            else
            {
                var components = type.Kind is ShaderTypeKind.Scalar or ShaderTypeKind.Vector ? type.Components : 0;
                if (components == 0 || values.Length != components)
                    result.Problems.Add($"field '{where}' has a [{name}] of {values.Length} value(s) for {components} component(s)");
                else if (type.Scalar is "int32" or "uint32" && values.Any(value => Math.Floor(value) != value))
                    result.Problems.Add($"field '{where}' is an integer with a fractional [{name}]");
                else if (type.Scalar == "uint32" && values.Any(value => value < 0))
                    result.Problems.Add($"field '{where}' is a uint with a negative [{name}]");
                else
                    mirrored.Default = values;
            }
        }
    }

    internal static Dictionary<string, object?>? Object(Dictionary<string, object?> node, string key) =>
        node.TryGetValue(key, out var value) ? value as Dictionary<string, object?> : null;

    internal static List<object?>? List(Dictionary<string, object?> node, string key) =>
        node.TryGetValue(key, out var value) ? value as List<object?> : null;

    internal static string? Text(Dictionary<string, object?> node, string key) =>
        node.TryGetValue(key, out var value) ? value as string : null;

    internal static double? Number(Dictionary<string, object?> node, string key) =>
        node.TryGetValue(key, out var value) ? value as double? : null;
}
