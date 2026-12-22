using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Paradise.Rendering.Pbr.Generators;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>The material parameters generator driven directly over reflection JSON: what a game's build compiles, and what it refuses.</summary>
/// <remarks>The types it generates for this project's own fixtures are tested in <see cref="MaterialParametersTests"/>.</remarks>
public class MaterialParametersGeneratorTests
{
    private const string GameCode = """
        namespace Game;

        public static class Lava
        {
            public static void Animate(LavaFixtureParameters lava, float time)
            {
                lava.Tint = new System.Numerics.Vector3(1, 0.3f, 0.1f);
                lava.Flow = time % 1;
            }
        }
        """;

    private const string SurfaceCode = """
        namespace Game;

        public static class Waves
        {
            public static int Register(Paradise.Rendering.Pbr.PbrRenderer pbr) =>
                pbr.RegisterSurfaceShader(WaveSurfaceParameters.LoadSurfaceShader());

            public static void Animate(WaveSurfaceParameters wave, float time)
            {
                wave.Rise = time % 1;
            }
        }
        """;

    private static string LavaReflection() => EmbeddedReflection("lavaFixture");

    private static string EmbeddedReflection(string program)
    {
        using var stream = typeof(MaterialParametersGeneratorTests).Assembly.GetManifestResourceStream($"Shaders.{program}.raw-reflection.json")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [Test]
    public async Task a_game_that_sets_the_generated_properties_compiles()
    {
        var (run, compilation) = Compile(LavaReflection(), GameCode);
        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.GeneratedTrees.Single().FilePath).EndsWith("LavaFixtureParameters.g.cs");
        await Assert.That(Errors(compilation)).IsEmpty();
    }

    [Test]
    public async Task renaming_a_shader_field_fails_the_build_of_the_code_that_sets_it()
    {
        var renamed = Regex.Replace(LavaReflection(), "\"name\":\\s*\"flow\"", "\"name\": \"speed\"");
        var (run, compilation) = Compile(renamed, GameCode);
        await Assert.That(run.Diagnostics).IsEmpty();
        var error = Errors(compilation).Single();
        await Assert.That(error.Id).IsEqualTo("CS1061");
        await Assert.That(error.GetMessage(System.Globalization.CultureInfo.InvariantCulture)).Contains("'Flow'");
        await Assert.That(error.Location.SourceTree!.GetText().Lines[error.Location.GetLineSpan().StartLinePosition.Line].ToString())
            .Contains("lava.Flow = time % 1;");
    }

    [Test]
    public async Task only_reflection_the_build_marks_is_generated_in_the_root_namespace()
    {
        var (unmarked, _) = Compile(LavaReflection(), "namespace Game;", marked: false);
        await Assert.That(unmarked.GeneratedTrees).IsEmpty();

        var (other, _) = Compile(LavaReflection(), "namespace Game;", rootNamespace: "My-Game.2d");
        await Assert.That(other.GeneratedTrees.Single().ToString()).Contains("namespace My_Game._2d;");
    }

    [Test]
    public async Task a_surface_shader_gets_a_type_that_loads_its_programs()
    {
        var (run, compilation) = Compile(EmbeddedReflection("waveSurface"), SurfaceCode, kind: MaterialParametersGenerator.SurfaceValue,
            program: "waveSurface");
        await Assert.That(run.Diagnostics).IsEmpty();
        var generated = run.GeneratedTrees.Single();
        await Assert.That(generated.FilePath).EndsWith("WaveSurfaceParameters.g.cs");
        await Assert.That(generated.ToString()).Contains("PbrSurfaceShader.Load(typeof(WaveSurfaceParameters).Assembly, ProgramName)");
        await Assert.That(generated.ToString()).DoesNotContain("LoadProgram");
        await Assert.That(Errors(compilation)).IsEmpty();
    }

    [Test]
    public async Task renaming_a_field_in_a_surfaces_block_fails_the_build_of_the_code_that_sets_it()
    {
        var renamed = Regex.Replace(EmbeddedReflection("waveSurface"), "\"name\":\\s*\"rise\"", "\"name\": \"speed\"");
        var (run, compilation) = Compile(renamed, SurfaceCode, kind: MaterialParametersGenerator.SurfaceValue, program: "waveSurface");
        await Assert.That(run.Diagnostics).IsEmpty();
        var error = Errors(compilation).Single();
        await Assert.That(error.Id).IsEqualTo("CS1061");
        await Assert.That(error.GetMessage(System.Globalization.CultureInfo.InvariantCulture)).Contains("'Rise'");
        await Assert.That(error.Location.SourceTree!.GetText().Lines[error.Location.GetLineSpan().StartLinePosition.Line].ToString())
            .Contains("wave.Rise = time % 1;");
    }

    [Test]
    public async Task a_surface_without_bindings_of_its_own_generates_nothing()
    {
        var reflection = EmbeddedReflection("plainSurface");
        var (surface, _) = Compile(reflection, "namespace Game;", kind: MaterialParametersGenerator.SurfaceValue, program: "plainSurface");
        await Assert.That(surface.Diagnostics).IsEmpty();
        await Assert.That(surface.GeneratedTrees).IsEmpty();

        // A whole program marked by hand still gets its (empty) type, as before.
        var (program, _) = Compile(reflection, "namespace Game;", program: "plainSurface");
        await Assert.That(program.GeneratedTrees.Single().FilePath).EndsWith("PlainSurfaceParameters.g.cs");
    }

    [Test]
    public async Task a_surface_binding_with_no_generated_form_names_the_way_out()
    {
        var field = $$"""{ "name": "cells", "type": {{Bool3}}, "binding": { "kind": "uniform", "offset": 0, "size": 12 } }""";
        var (run, _) = Compile(Reflection(field, 16), "namespace Game;", kind: MaterialParametersGenerator.SurfaceValue);
        var diagnostic = run.Diagnostics.Single();
        await Assert.That(diagnostic.Id).IsEqualTo("PMP001");
        await Assert.That(diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture))
            .Contains("field 'custom.cells' is a bool3").And.Contains("MaterialParameters=\"false\" on its SlangSurfaceShader item");
    }

    [Test]
    public async Task unreadable_reflection_is_an_error_naming_the_shader()
    {
        var (run, _) = Compile("{ \"parameters\": [", "namespace Game;");
        var diagnostic = run.Diagnostics.Single();
        await Assert.That(diagnostic.Id).IsEqualTo("PMP002");
        await Assert.That(diagnostic.Severity).IsEqualTo(DiagnosticSeverity.Error);
        await Assert.That(diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture)).Contains("'lavaFixture'");
    }

    private const string Int3 = """{ "kind": "vector", "elementCount": 3, "elementType": { "kind": "scalar", "scalarType": "int32" } }""";
    private const string Bool3 = """{ "kind": "vector", "elementCount": 3, "elementType": { "kind": "scalar", "scalarType": "bool" } }""";
    private const string Float3 = """{ "kind": "vector", "elementCount": 3, "elementType": { "kind": "scalar", "scalarType": "float32" } }""";

    [Test]
    [Arguments("cells", Bool3, 12u, "", "field 'custom.cells' is a bool3")]
    [Arguments("rotation", """{ "kind": "matrix", "rowCount": 3, "columnCount": 3, "elementType": { "kind": "scalar", "scalarType": "float32" } }""", 48u, "",
        "field 'custom.rotation' is a float3x3")]
    [Arguments("half", """{ "kind": "scalar", "scalarType": "float16" }""", 2u, "", "field 'custom.half' is a float16")]
    [Arguments("glow", """{ "kind": "scalar", "scalarType": "bool" }""", 4u, "", "field 'custom.glow' is a bool, which WGSL cannot hold")]
    [Arguments("grid", """{ "kind": "array", "elementCount": 2, "uniformStride": 32, "elementType": { "kind": "array", "elementCount": 2, "uniformStride": 16, "elementType": { "kind": "scalar", "scalarType": "float32" } } }""",
        64u, "", "field 'custom.grid' is an array of arrays")]
    [Arguments("tint", Float3, 12u, """, "userAttribs": [{ "name": "Range", "arguments": [0, 1] }]""", "field 'custom.tint' has a [Range]")]
    [Arguments("tint", Float3, 12u, """, "userAttribs": [{ "name": "Default", "arguments": [1] }]""", "[Default] of 1 value(s) for 3 component(s)")]
    [Arguments("layout", Float3, 12u, "", "field 'custom.layout' would be the member 'Layout'")]
    public async Task a_field_with_no_generated_form_is_refused_by_name(string name, string type, uint size, string annotations, string message)
    {
        var field = $$"""{ "name": "{{name}}", "type": {{type}}, "binding": { "kind": "uniform", "offset": 0, "size": {{size}} }{{annotations}} }""";
        var source = ParametersEmitter.Emit(ShaderParameterReader.Read(Reflection(field, size)), "custom", "Game", out var problems);
        await Assert.That(source).IsNull();
        await Assert.That(problems.Single()).Contains(message);
    }

    [Test]
    [Arguments("""{ "kind": "resource", "baseShape": "texture2D", "resultType": { "kind": "scalar", "scalarType": "uint32" } }""", "texture 'extra' (binding 8) samples uint32")]
    [Arguments("""{ "kind": "resource", "baseShape": "textureCube", "resultType": { "kind": "vector", "elementCount": 4, "elementType": { "kind": "scalar", "scalarType": "float32" } } }""",
        "texture 'extra' (binding 8) is a textureCube")]
    [Arguments("""{ "kind": "array", "elementCount": 4, "elementType": { "kind": "samplerState" } }""", "'extra' (binding 8) is an array of resources")]
    public async Task a_resource_with_no_generated_form_is_refused_by_name(string type, string message)
    {
        var resource = $$""", { "name": "extra", "binding": { "kind": "descriptorTableSlot", "space": 2, "index": 8 }, "type": {{type}} }""";
        var field = """{ "name": "scale", "type": { "kind": "scalar", "scalarType": "float32" }, "binding": { "kind": "uniform", "offset": 0, "size": 4 } }""";
        var source = ParametersEmitter.Emit(ShaderParameterReader.Read(Reflection(field, 16, resource)), "custom", "Game", out var problems);
        await Assert.That(source).IsNull();
        await Assert.That(problems.Single()).Contains(message);
    }

    [Test]
    public async Task well_known_depth_names_take_the_kind_the_loader_binds()
    {
        const string Float4 = """{ "kind": "vector", "elementCount": 4, "elementType": { "kind": "scalar", "scalarType": "float32" } }""";
        var resources = $$"""
            , { "name": "prepassDepthTexture", "binding": { "kind": "descriptorTableSlot", "space": 2, "index": 8 },
                "type": { "kind": "resource", "baseShape": "texture2D", "resultType": {{Float4}} } }
            , { "name": "shadowSampler", "binding": { "kind": "descriptorTableSlot", "space": 2, "index": 9 },
                "type": { "kind": "samplerState" } }
            """;
        var field = """{ "name": "scale", "type": { "kind": "scalar", "scalarType": "float32" }, "binding": { "kind": "uniform", "offset": 0, "size": 4 } }""";
        var parameters = ShaderParameterReader.Read(Reflection(field, 16, resources));
        await Assert.That(parameters.Textures.Single().Type).IsEqualTo(nameof(BindingResourceType.UnfilterableFloatTexture));
        await Assert.That(parameters.Samplers.Single().Type).IsEqualTo(nameof(BindingResourceType.ComparisonSampler));
        await Assert.That(ParametersEmitter.Emit(parameters, "custom", "Game", out var problems)).Contains("BindingResourceType.UnfilterableFloatTexture");
        await Assert.That(problems).IsEmpty();
    }

    [Test]
    public async Task storage_bindings_and_the_standard_entries_are_left_to_the_material()
    {
        var storage = """
            , { "name": "points", "binding": { "kind": "descriptorTableSlot", "space": 2, "index": 8 },
                "type": { "kind": "resource", "baseShape": "structuredBuffer", "access": "readWrite" } }
            , { "name": "material", "binding": { "kind": "descriptorTableSlot", "space": 2, "index": 0 },
                "type": { "kind": "constantBuffer" } }
            """;
        var field = """{ "name": "scale", "type": { "kind": "scalar", "scalarType": "float32" }, "binding": { "kind": "uniform", "offset": 0, "size": 4 } }""";
        var parameters = ShaderParameterReader.Read(Reflection(field, 16, storage));
        await Assert.That(ParametersEmitter.Emit(parameters, "custom", "Game", out var problems)).IsNotNull();
        await Assert.That(problems).IsEmpty();
        await Assert.That(parameters.Blocks.Single().Binding).IsEqualTo(7u);
        await Assert.That(parameters.Textures.Count + parameters.Samplers.Count).IsEqualTo(0);
    }

    [Test]
    public async Task an_integer_vector_is_a_property_with_its_declared_default()
    {
        var field = $$"""
            { "name": "cells", "type": {{Int3}}, "binding": { "kind": "uniform", "offset": 0, "size": 12 },
              "userAttribs": [{ "name": "Default3", "arguments": [4, -2, 1] }] }
            """;
        const string Code = "namespace Game; public static class Grid { public static int Of(LavaFixtureParameters lava) => (lava.Cells = new(1, 2, 3)).X; }";
        var (run, compilation) = Compile(Reflection(field, 16), Code);
        await Assert.That(run.Diagnostics).IsEmpty();
        await Assert.That(run.GeneratedTrees.Single().ToString()).Contains("_custom.Cells = new global::Paradise.Rendering.Int3(4, -2, 1);");
        await Assert.That(Errors(compilation)).IsEmpty();
    }

    [Test]
    public async Task a_refused_field_fails_the_build_with_an_error_at_the_reflection()
    {
        var field = $$"""{ "name": "cells", "type": {{Bool3}}, "binding": { "kind": "uniform", "offset": 0, "size": 12 } }""";
        var (run, _) = Compile(Reflection(field, 16), "namespace Game;");
        var diagnostic = run.Diagnostics.Single();
        await Assert.That(diagnostic.Id).IsEqualTo("PMP001");
        await Assert.That(diagnostic.Severity).IsEqualTo(DiagnosticSeverity.Error);
        await Assert.That(diagnostic.Location.GetLineSpan().Path).EndsWith("lavaFixture.reflection.json");
        await Assert.That(run.GeneratedTrees).IsEmpty();
    }

    private static string Reflection(string field, uint size, string moreParameters = "") => $$"""
        {
          "parameters": [
            {
              "name": "custom",
              "binding": { "kind": "descriptorTableSlot", "space": 2, "index": 7 },
              "type": {
                "kind": "constantBuffer",
                "elementType": { "kind": "struct", "name": "Custom", "fields": [ {{field}} ] },
                "elementVarLayout": { "binding": { "kind": "uniform", "offset": 0, "size": {{size}} } }
              }
            }{{moreParameters}}
          ]
        }
        """;

    private static Diagnostic[] Errors(Compilation compilation) =>
        [.. compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)];

    private static (GeneratorDriverRunResult Run, Compilation Compilation) Compile(string reflection, string code,
        bool marked = true, string rootNamespace = "Game", string kind = "true", string program = "lavaFixture")
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(path => Path.GetFileNameWithoutExtension(path) != "Paradise.Rendering.Pbr.Test")
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("Game", [CSharpSyntaxTree.ParseText(code, path: "Game.cs")], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var text = new Text($"obj/shaders/{program}.reflection.json", reflection);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new MaterialParametersGenerator().AsSourceGenerator()],
            [text],
            optionsProvider: new Options(rootNamespace, marked ? kind : null));
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        return (driver.GetRunResult(), output);
    }

    private sealed class Text(string path, string content) : AdditionalText
    {
        public override string Path => path;
        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(content);
    }

    /// <param name="marking">The reflection's ParadiseMaterialParameters metadata, or null for none.</param>
    private sealed class Options(string rootNamespace, string? marking) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new Values(ImmutableDictionary<string, string>.Empty
            .Add("build_property.RootNamespace", rootNamespace));

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => new Values(marking is not null
            ? ImmutableDictionary<string, string>.Empty.Add(MaterialParametersGenerator.MetadataKey, marking)
            : ImmutableDictionary<string, string>.Empty);
    }

    private sealed class Values(ImmutableDictionary<string, string> values) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, out string value) => values.TryGetValue(key, out value!);
    }
}
