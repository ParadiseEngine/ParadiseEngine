using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Paradise.Rendering.Pbr.Generators;

/// <summary>Emits a parameters class for each program whose reflection JSON the build marks with
/// <c>ParadiseMaterialParameters</c> (SlangShader <c>MaterialParameters="true"</c>, or <c>"surface"</c> for a surface
/// shader's main program).</summary>
/// <remarks>The class is named after the shader file (<c>lava.slang</c> gives <c>LavaParameters</c>) in the project's root
/// namespace. A field, texture or sampler it cannot mirror fails the build with an error that names it. A surface shader
/// without bindings of its own gets no class.</remarks>
[Generator(LanguageNames.CSharp)]
public sealed class MaterialParametersGenerator : IIncrementalGenerator
{
    internal const string MetadataKey = "build_metadata.AdditionalFiles.ParadiseMaterialParameters";
    internal const string SurfaceValue = "surface";
    private const string ReflectionSuffix = ".reflection.json";

    private static readonly DiagnosticDescriptor s_unsupported = new(
        "PMP001",
        "Shader parameter has no generated form",
        "Material parameters of '{0}': {1}",
        "Paradise.Rendering.Pbr",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_unreadable = new(
        "PMP002",
        "Shader reflection is unreadable",
        "Material parameters of '{0}': the reflection JSON could not be read: {1}",
        "Paradise.Rendering.Pbr",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var @namespace = context.AnalyzerConfigOptionsProvider.Combine(context.CompilationProvider)
            .Select(static (pair, _) => NamespaceFor(pair.Left.GlobalOptions, pair.Right.AssemblyName));
        var reflections = context.AdditionalTextsProvider
            .Combine(context.AnalyzerConfigOptionsProvider)
            .Select(static (pair, _) => (Text: pair.Left, Kind: KindOf(pair.Left, pair.Right)))
            .Where(static marked => marked.Kind is not null)
            .Select(static (marked, token) => (marked.Text.Path, Text: marked.Text.GetText(token)?.ToString(), Kind: marked.Kind!.Value));
        context.RegisterSourceOutput(reflections.Combine(@namespace), static (output, pair) =>
            Generate(output, pair.Left.Path, pair.Left.Text, pair.Left.Kind, pair.Right));
    }

    private static ProgramKind? KindOf(AdditionalText text, AnalyzerConfigOptionsProvider options)
    {
        if (!text.Path.EndsWith(ReflectionSuffix, StringComparison.OrdinalIgnoreCase)
            || !options.GetOptions(text).TryGetValue(MetadataKey, out var value))
        {
            return null;
        }

        if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)) return ProgramKind.Program;
        if (string.Equals(value, SurfaceValue, StringComparison.OrdinalIgnoreCase)) return ProgramKind.Surface;
        return null;
    }

    private static void Generate(SourceProductionContext output, string path, string? json, ProgramKind kind, string @namespace)
    {
        var fileName = Path.GetFileName(path);
        var shaderName = fileName.Substring(0, fileName.Length - ReflectionSuffix.Length);
        // Missing until the shader is first compiled: a design-time build before any build emits nothing yet.
        if (json is null) return;

        ShaderParameters parameters;
        try
        {
            parameters = ShaderParameterReader.Read(json);
        }
        catch (FormatException error)
        {
            output.ReportDiagnostic(Diagnostic.Create(s_unreadable, LocationOf(path), shaderName, error.Message));
            return;
        }

        if (kind == ProgramKind.Surface && parameters.IsEmpty) return;
        var source = ParametersEmitter.Emit(parameters, shaderName, @namespace, kind, out var problems);
        var remedy = kind == ProgramKind.Surface
            ? " (or set MaterialParameters=\"false\" on its SlangSurfaceShader item and bind its own bindings through extraEntries)"
            : "";
        foreach (var problem in problems)
            output.ReportDiagnostic(Diagnostic.Create(s_unsupported, LocationOf(path), shaderName, problem + remedy));
        if (source is not null)
            output.AddSource(ParametersEmitter.TypeNameFor(shaderName) + ".g.cs", SourceText.From(source, Encoding.UTF8));
    }

    private static Location LocationOf(string path) => Location.Create(path, default, default);

    /// <summary>The project's root namespace, or its assembly name, as a legal namespace.</summary>
    internal static string NamespaceFor(AnalyzerConfigOptions options, string? assemblyName)
    {
        var name = options.TryGetValue("build_property.RootNamespace", out var root) && !string.IsNullOrWhiteSpace(root)
            ? root.Trim()
            : assemblyName ?? "Generated";
        var parts = name.Split('.').Select(static part =>
        {
            var builder = new StringBuilder(part.Length);
            foreach (var c in part) builder.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
            if (builder.Length == 0 || char.IsDigit(builder[0])) builder.Insert(0, '_');
            return builder.ToString();
        });
        return string.Join(".", parts);
    }
}
