using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Paradise.Rendering.Pbr.Generators;

/// <summary>Emits a C# struct for each struct a project's shaders lay out in a buffer, where the project sets
/// <c>SlangShaderStructs</c>.</summary>
/// <remarks><c>FrameUniforms</c> gives <c>FrameUniformsGpu</c> in the project's root namespace: one <c>partial</c> struct
/// whichever programs declare it, internal unless a part written by hand says otherwise. A struct named in
/// <c>SlangShaderStructsExclude</c> (comma-separated) is left to C# written by hand, which a union needs.</remarks>
[Generator(LanguageNames.CSharp)]
public sealed class ShaderStructsGenerator : IIncrementalGenerator
{
    internal const string MetadataKey = "build_metadata.AdditionalFiles.ParadiseShaderStructs";
    internal const string ExcludeKey = "build_property.SlangShaderStructsExclude";
    private const string ReflectionSuffix = ".reflection.json";

    private static readonly DiagnosticDescriptor s_unsupported = new(
        "PSS001",
        "Shader struct has no generated form",
        "Shader structs of '{0}': {1}",
        "Paradise.Rendering",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_unreadable = new(
        "PSS002",
        "Shader reflection is unreadable",
        "Shader structs of '{0}': the reflection JSON could not be read: {1}",
        "Paradise.Rendering",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_unknownExclusion = new(
        "PSS003",
        "Excluded shader struct does not exist",
        "SlangShaderStructsExclude names '{0}', but no shader of this project lays out a struct of that name in a buffer",
        "Paradise.Rendering",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var settings = context.AnalyzerConfigOptionsProvider.Combine(context.CompilationProvider)
            .Select(static (pair, _) => (
                Namespace: MaterialParametersGenerator.NamespaceFor(pair.Left.GlobalOptions, pair.Right.AssemblyName),
                Excluded: pair.Left.GlobalOptions.TryGetValue(ExcludeKey, out var names) ? names : ""));
        var reflections = context.AdditionalTextsProvider
            .Combine(context.AnalyzerConfigOptionsProvider)
            .Where(static pair => pair.Left.Path.EndsWith(ReflectionSuffix, StringComparison.OrdinalIgnoreCase)
                && pair.Right.GetOptions(pair.Left).TryGetValue(MetadataKey, out var value)
                && string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
            .Select(static (pair, token) => (pair.Left.Path, Text: pair.Left.GetText(token)?.ToString()))
            .Collect();
        context.RegisterSourceOutput(reflections.Combine(settings), static (output, pair) =>
            Generate(output, pair.Left, pair.Right.Namespace, pair.Right.Excluded));
    }

    private static void Generate(SourceProductionContext output, ImmutableArray<(string Path, string? Text)> reflections,
        string @namespace, string excludedNames)
    {
        // Missing until the shaders are first compiled: a design-time build before any build emits nothing yet.
        if (reflections.IsEmpty || reflections.Any(static reflection => reflection.Text is null)) return;

        var excluded = excludedNames.Split([','], StringSplitOptions.RemoveEmptyEntries).Select(static name => name.Trim()).ToArray();
        var reader = new ShaderStructReader(excluded);
        var failed = false;
        foreach (var (path, text) in reflections.OrderBy(static reflection => reflection.Path, StringComparer.Ordinal))
        {
            var fileName = Path.GetFileName(path);
            var program = fileName.Substring(0, fileName.Length - ReflectionSuffix.Length);
            try
            {
                foreach (var problem in reader.Add(program, text!)) Report(s_unsupported, path, program, problem);
            }
            catch (FormatException error)
            {
                Report(s_unreadable, path, program, error.Message);
            }
        }

        if (failed) return;
        foreach (var name in reader.UnknownExclusions) output.ReportDiagnostic(Diagnostic.Create(s_unknownExclusion, Location.None, name));
        foreach (var type in reader.Structs)
        {
            var problems = new List<string>();
            StructEmitter.CheckNames(type, problems);
            foreach (var problem in problems) Report(s_unsupported, "", type.StructName, problem);
            if (problems.Count == 0) output.AddSource(StructEmitter.Name(type) + ".g.cs", SourceText.From(Emit(type, @namespace), Encoding.UTF8));
        }

        void Report(DiagnosticDescriptor descriptor, string path, string subject, string message)
        {
            failed = true;
            output.ReportDiagnostic(Diagnostic.Create(descriptor, path.Length == 0 ? Location.None : Location.Create(path, default, default), subject, message));
        }
    }

    private static string Emit(ShaderType type, string @namespace)
    {
        var source = new StringBuilder();
        source.AppendLine("// <auto-generated/>");
        source.AppendLine("#nullable enable");
        // A field only the shader reads, such as padding, is never assigned.
        source.AppendLine("#pragma warning disable CS0649");
        source.AppendLine();
        source.AppendLine($"namespace {@namespace};");
        StructEmitter.Emit(source, type, "", "partial struct", shaderStruct: true);
        return source.ToString();
    }
}
