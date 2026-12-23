using System.Text;

namespace Paradise.Rendering.Pbr.Generators;

/// <summary>Writes a shader struct as a blittable C# struct, field for field at the reflected offsets.</summary>
internal static class StructEmitter
{
    private const string Numerics = "global::System.Numerics.";
    private const string Rendering = "global::Paradise.Rendering.";
    private const string Interop = "global::System.Runtime.InteropServices.";

    /// <param name="declaration">The struct's modifiers and keyword, such as <c>public struct</c>.</param>
    /// <param name="shaderStruct">Whether it implements <c>IShaderStruct</c>, stating the layout it was generated from.</param>
    public static void Emit(StringBuilder source, ShaderType type, string indent, string declaration, bool shaderStruct = false)
    {
        source.AppendLine();
        source.AppendLine($"{indent}/// <summary>The GPU layout of shader struct <c>{type.StructName}</c>, field for field at the reflected offsets.</summary>");
        source.AppendLine($"{indent}[{Interop}StructLayout({Interop}LayoutKind.Explicit, Size = {type.StructSize})]");
        source.AppendLine($"{indent}{declaration} {Name(type)}{(shaderStruct ? $" : {Rendering}IShaderStruct" : "")}");
        source.AppendLine($"{indent}{{");
        var first = true;
        foreach (var field in type.Fields)
        {
            if (!first) source.AppendLine();
            first = false;
            var array = field.Type.Kind == ShaderTypeKind.Array;
            source.AppendLine($"{indent}    /// <summary>Shader field <c>{field.Name}</c>.</summary>");
            source.AppendLine($"{indent}    [{Interop}FieldOffset({field.Offset})]");
            source.AppendLine($"{indent}    public {(array ? ArrayName(field) : FieldType(field.Type))} {ParametersEmitter.Pascal(field.Name)};");
            if (!array) continue;
            source.AppendLine();
            EmitArray(source, field, indent + "    ");
        }

        if (shaderStruct) EmitShaderFields(source, type, indent + "    ");
        source.AppendLine($"{indent}}}");
    }

    private static void EmitShaderFields(StringBuilder source, ShaderType type, string indent)
    {
        source.AppendLine();
        source.AppendLine($"{indent}static {Rendering}UniformFieldDesc[] {Rendering}IShaderStruct.ShaderFields =>");
        source.AppendLine($"{indent}[");
        foreach (var field in type.Fields)
            source.AppendLine($"{indent}    new(\"{field.Name}\", {field.Offset}, {field.Size}),");
        source.AppendLine($"{indent}];");
    }

    private static void EmitArray(StringBuilder source, ShaderField field, string indent)
    {
        var elementType = FieldType(field.Type.Element!);
        if (NeedsPadding(field.Type))
        {
            source.AppendLine($"{indent}/// <summary>An element of <c>{field.Name}</c>, padded to its {field.Type.Stride}-byte stride.</summary>");
            source.AppendLine($"{indent}[{Interop}StructLayout({Interop}LayoutKind.Explicit, Size = {field.Type.Stride})]");
            source.AppendLine($"{indent}public struct {ElementName(field)}");
            source.AppendLine($"{indent}{{");
            source.AppendLine($"{indent}    /// <summary>The element's value.</summary>");
            source.AppendLine($"{indent}    [{Interop}FieldOffset(0)]");
            source.AppendLine($"{indent}    public {elementType} Value;");
            source.AppendLine($"{indent}}}");
            source.AppendLine();
            elementType = ElementName(field);
        }

        source.AppendLine($"{indent}/// <summary>The {field.Type.Count} elements of <c>{field.Name}</c>.</summary>");
        source.AppendLine($"{indent}[global::System.Runtime.CompilerServices.InlineArray({field.Type.Count})]");
        source.AppendLine($"{indent}public struct {ArrayName(field)}");
        source.AppendLine($"{indent}{{");
        source.AppendLine($"{indent}    private {elementType} _element;");
        source.AppendLine($"{indent}}}");
    }

    /// <summary>Adds what keeps the struct's own members from having distinct C# names.</summary>
    public static void CheckNames(ShaderType type, List<string> problems)
    {
        var names = new HashSet<string>(StringComparer.Ordinal) { Name(type) };
        foreach (var field in type.Fields)
        {
            if (!names.Add(ParametersEmitter.Pascal(field.Name)))
                problems.Add($"field '{type.StructName}.{field.Name}' collides with another member of {Name(type)}");
            if (field.Type.Kind == ShaderTypeKind.Array && !names.Add(ArrayName(field)))
                problems.Add($"field '{type.StructName}.{field.Name}' needs the nested type {ArrayName(field)}, which collides");
            if (field.Type.Kind == ShaderTypeKind.Array && NeedsPadding(field.Type) && !names.Add(ElementName(field)))
                problems.Add($"field '{type.StructName}.{field.Name}' needs the nested type {ElementName(field)}, which collides");
        }
    }

    public static string Name(ShaderType type) => ParametersEmitter.Pascal(type.StructName) + "Gpu";

    public static string FieldType(ShaderType type) => type.Kind switch
    {
        ShaderTypeKind.Scalar => type.Scalar switch
        {
            "float32" => "float",
            "int32" => "int",
            _ => "uint",
        },
        ShaderTypeKind.Vector => type.Scalar switch
        {
            "float32" => $"{Numerics}Vector{type.Components}",
            "int32" => $"{Rendering}Int{type.Components}",
            _ => $"{Rendering}UInt{type.Components}",
        },
        ShaderTypeKind.Matrix => $"{Numerics}Matrix4x4",
        ShaderTypeKind.Struct => Name(type),
        _ => throw new InvalidOperationException("Arrays have no single field type."),
    };

    public static bool NeedsPadding(ShaderType array) => array.Stride != SizeOf(array.Element!);

    private static uint SizeOf(ShaderType type) => type.Kind switch
    {
        ShaderTypeKind.Scalar => 4,
        ShaderTypeKind.Vector => 4 * (uint)type.Components,
        ShaderTypeKind.Matrix => 64,
        ShaderTypeKind.Struct => type.StructSize,
        _ => 0,
    };

    private static string ArrayName(ShaderField field) => ParametersEmitter.Pascal(field.Name) + "Array";

    private static string ElementName(ShaderField field) => ParametersEmitter.Pascal(field.Name) + "Element";
}
