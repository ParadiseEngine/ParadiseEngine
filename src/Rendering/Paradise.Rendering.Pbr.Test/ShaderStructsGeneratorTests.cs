using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Paradise.Rendering.Pbr.Generators;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>The generator behind <c>SlangShaderStructs</c>: driven over reflection JSON, and what it generated for the engine.</summary>
public class ShaderStructsGeneratorTests
{
    private const string UInt = """{ "kind": "scalar", "scalarType": "uint32" }""";
    private const string UInt4 = """{ "kind": "vector", "elementCount": 4, "elementType": { "kind": "scalar", "scalarType": "uint32" } }""";
    private const string Float4 = """{ "kind": "vector", "elementCount": 4, "elementType": { "kind": "scalar", "scalarType": "float32" } }""";

    private static string Field(string name, string type, uint offset, uint size) =>
        $$"""{ "name": "{{name}}", "type": {{type}}, "binding": { "kind": "uniform", "offset": {{offset}}, "size": {{size}} } }""";

    private static string Struct(string name, params string[] fields) =>
        $$"""{ "kind": "struct", "name": "{{name}}", "fields": [ {{string.Join(", ", fields)}} ] }""";

    private static string Uniform(string name, string type, uint size) => $$"""
        { "name": "{{name}}", "binding": { "kind": "descriptorTableSlot", "index": 0 }, "type": { "kind": "constantBuffer", "elementType": {{type}},
          "elementVarLayout": { "binding": { "kind": "uniform", "offset": 0, "size": {{size}} } } } }
        """;

    private static string Storage(string name, string type) => $$"""
        { "name": "{{name}}", "binding": { "kind": "descriptorTableSlot", "index": 1 },
          "type": { "kind": "resource", "baseShape": "structuredBuffer", "access": "readWrite", "resultType": {{type}} } }
        """;

    private static string Program(params string[] parameters) => $$"""{ "parameters": [ {{string.Join(", ", parameters)}} ] }""";

    private static readonly string s_counts = Struct("Counts", Field("lights", UInt, 0, 4), Field("tiles", UInt4, 16, 16));

    [Test]
    public async Task a_struct_two_programs_share_is_generated_once_and_code_can_add_to_it()
    {
        const string Code = """
            namespace Game;

            public partial struct CountsGpu
            {
                public const int MaxLights = 64;

                public static CountsGpu For(uint lights) => new() { Lights = lights, Tiles = new Paradise.Rendering.UInt4(1, 2, 3, 4) };
            }
            """;
        var (run, compilation) = Compile(Code, "", ("draw", Program(Uniform("counts", s_counts, 32))), ("cull", Program(Storage("counts", s_counts))));
        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.GeneratedTrees.Single().FilePath).EndsWith("CountsGpu.g.cs");
        await Assert.That(Errors(compilation)).IsEmpty();
    }

    [Test]
    public async Task renaming_a_shader_field_fails_the_build_of_the_code_that_writes_it()
    {
        const string Code = "namespace Game; internal static class Writer { public static CountsGpu Make() => new() { Lights = 1 }; }";
        var (_, compilation) = Compile(Code, "", ("draw", Program(Uniform("counts", s_counts.Replace("lights", "lamps", StringComparison.Ordinal), 32))));
        await Assert.That(Errors(compilation).Single().GetMessage(CultureInfo.InvariantCulture)).Contains("'Lights'");
    }

    /// <summary>Slang reflects no stride for a structured buffer's element: it is the struct's end at its widest member's alignment.</summary>
    [Test]
    public async Task a_storage_element_takes_the_stride_its_buffer_has()
    {
        var light = Struct("Light", Field("sphere", Float4, 0, 16), Field("slot", UInt, 16, 4));
        var (run, _) = Compile("", "", ("cull", Program(Storage("lights", light))));
        await Assert.That(run.GeneratedTrees.Single().ToString()).Contains("Size = 32)");
    }

    [Test]
    public async Task one_name_with_two_layouts_is_refused_naming_both_programs()
    {
        var other = Struct("Counts", Field("lights", UInt, 0, 4));
        var (run, _) = Compile("", "", ("a", Program(Uniform("counts", s_counts, 32))), ("b", Program(Uniform("counts", other, 16))));
        var diagnostic = run.Diagnostics.Single();
        await Assert.That(diagnostic.Id).IsEqualTo("PSS001");
        await Assert.That(diagnostic.Severity).IsEqualTo(DiagnosticSeverity.Error);
        await Assert.That(diagnostic.GetMessage(CultureInfo.InvariantCulture)).Contains("Shader structs of 'b': struct 'Counts'").And.Contains("in 'a'; rename one");
        await Assert.That(run.GeneratedTrees).IsEmpty();
    }

    [Test]
    public async Task an_excluded_struct_is_left_to_the_project_and_an_exclusion_of_none_is_an_error()
    {
        var programs = ("draw", Program(Uniform("counts", s_counts, 32)));
        var (excluded, _) = Compile("", "Counts", programs);
        await Assert.That(excluded.Diagnostics).IsEmpty();
        await Assert.That(excluded.GeneratedTrees).IsEmpty();

        var (stale, _) = Compile("", "Counts, Gone", programs);
        await Assert.That(stale.Diagnostics.Single().Id).IsEqualTo("PSS003");
        await Assert.That(stale.Diagnostics.Single().GetMessage(CultureInfo.InvariantCulture)).Contains("'Gone'");
    }

    [Test]
    public async Task unreadable_reflection_is_an_error_naming_the_shader()
    {
        var (run, _) = Compile("", "", ("draw", "{ \"parameters\": ["));
        await Assert.That(run.Diagnostics.Single().Id).IsEqualTo("PSS002");
        await Assert.That(run.Diagnostics.Single().GetMessage(CultureInfo.InvariantCulture)).Contains("'draw'");
    }

    /// <summary>The offsets a generated struct states, which programs are checked against, are where the runtime puts its fields.</summary>
    [Test]
    public async Task the_engines_generated_structs_lie_in_memory_as_they_state()
    {
        var types = typeof(PbrRenderer).Assembly.GetTypes().Where(static type => type.IsAssignableTo(typeof(IShaderStruct))).ToArray();
        await Assert.That(types.Length).IsGreaterThan(30);
        await Assert.That(types).Contains(typeof(MaterialUniformsGpu)).And.Contains(typeof(GpuCullUniformsGpu)).And.Contains(typeof(GiLightTreeGpu));
        var check = typeof(ShaderStructsGeneratorTests).GetMethod(nameof(Misplaced), BindingFlags.NonPublic | BindingFlags.Static)!;
        foreach (var type in types)
            await Assert.That((string[])check.MakeGenericMethod(type).Invoke(null, null)!).IsEmpty();
    }

    private static string[] Misplaced<T>()
        where T : unmanaged, IShaderStruct
    {
        var fields = typeof(T).GetFields(BindingFlags.Public | BindingFlags.Instance);
        var misplaced = new List<string>();
        foreach (var (name, offset, size) in T.ShaderFields)
        {
            var field = fields.Single(candidate => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase));
            var actual = (uint)Marshal.OffsetOf<T>(field.Name);
            var bytes = (uint)(int)typeof(Unsafe).GetMethod(nameof(Unsafe.SizeOf))!.MakeGenericMethod(field.FieldType).Invoke(null, null)!;
            if (actual != offset || bytes != size) misplaced.Add($"{typeof(T).Name}.{field.Name} is {actual}+{bytes}, not {offset}+{size}");
        }

        return [.. misplaced];
    }

    private static Diagnostic[] Errors(Compilation compilation) =>
        [.. compilation.GetDiagnostics().Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)];

    private static (GeneratorDriverRunResult Run, Compilation Compilation) Compile(string code, string excluded,
        params (string Program, string Reflection)[] programs)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(static path => Path.GetFileNameWithoutExtension(path) != "Paradise.Rendering.Pbr.Test")
            .Select(static path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("Game", [CSharpSyntaxTree.ParseText(code, path: "Game.cs")], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new ShaderStructsGenerator().AsSourceGenerator()],
            [.. programs.Select(static program => new Text($"obj/shaders/{program.Program}.reflection.json", program.Reflection))],
            optionsProvider: new Options(excluded));
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        return (driver.GetRunResult(), output);
    }

    private sealed class Text(string path, string content) : AdditionalText
    {
        public override string Path => path;
        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(content);
    }

    private sealed class Options(string excluded) : AnalyzerConfigOptionsProvider
    {
        private static readonly Values s_marked = new(ImmutableDictionary<string, string>.Empty.Add(ShaderStructsGenerator.MetadataKey, "true"));

        public override AnalyzerConfigOptions GlobalOptions { get; } = new Values(ImmutableDictionary<string, string>.Empty
            .Add("build_property.RootNamespace", "Game")
            .Add(ShaderStructsGenerator.ExcludeKey, excluded));

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => s_marked;
    }

    private sealed class Values(ImmutableDictionary<string, string> values) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, out string value) => values.TryGetValue(key, out value!);
    }
}
