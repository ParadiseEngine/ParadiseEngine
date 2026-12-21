using System.Reflection;
using Paradise.Rendering.Pbr;
using Paradise.Slang;

namespace Paradise.Rendering.ShaderReload.Test;

/// <summary>The run-time compile against the build's: the same files, byte for byte, from the same inputs.</summary>
public class SlangCompilerTests
{
    private static readonly string[] s_outputs = [".wgsl", ".spv", ".reflection.json", ".raw-reflection.json"];

    public static IEnumerable<Func<(string Assembly, string Shader)>> BuiltShaders()
    {
        foreach (var assembly in new[] { typeof(SlangCompilerTests).Assembly, typeof(PbrRenderer).Assembly })
        {
            foreach (var shader in SlangShaderManifest.ForAssembly(assembly).Shaders)
            {
                var name = assembly.GetName().Name!;
                yield return () => (name, shader.Name);
            }
        }
    }

    [Test]
    [MethodDataSource(nameof(BuiltShaders))]
    public async Task compiles_a_shader_into_the_files_the_build_embedded_byte_for_byte(string assemblyName, string shaderName)
    {
        var assembly = System.Reflection.Assembly.Load(assemblyName);
        var manifest = SlangShaderManifest.ForAssembly(assembly);
        using var output = new TemporaryDirectory();
        var compilation = new SlangCompiler(manifest).Compile(manifest.Find(shaderName), output.Path);
        await Assert.That(compilation.Succeeded).IsTrue().Because(compilation.Diagnostics);

        foreach (var extension in s_outputs)
        {
            var resource = $"Shaders.{shaderName}{extension}";
            var path = Path.Combine(output.Path, shaderName + extension);
            if (assembly.GetManifestResourceInfo(resource) is null)
            {
                // Only SPIR-V is optional: the build embeds it when it emits it.
                await Assert.That(extension).IsEqualTo(".spv");
                await Assert.That(manifest.EmitSpirv).IsFalse();
                continue;
            }

            await Assert.That(File.ReadAllBytes(path).AsSpan().SequenceEqual(Embedded(assembly, resource))).IsTrue()
                .Because($"{path} differs from the build's {resource}");
        }
    }

    [Test]
    [Arguments("pbr")]
    [Arguments("rtaoRayQuery")]
    public async Task a_program_loaded_from_the_compiled_files_is_the_one_loaded_from_the_assembly(string shaderName)
    {
        var assembly = typeof(PbrRenderer).Assembly;
        var manifest = SlangShaderManifest.ForAssembly(assembly);
        using var output = new TemporaryDirectory();
        var compilation = new SlangCompiler(manifest).Compile(manifest.Find(shaderName), output.Path);
        var embedded = ShaderProgramLoader.Load(assembly, "Shaders." + shaderName);

        foreach (var loaded in new[] { ShaderProgramLoader.LoadFiles(output.Path, shaderName), compilation.Program! })
        {
            await Assert.That(loaded.Modules.Select(static module => (module.EntryPoint, module.Stage, module.Wgsl)))
                .IsEquivalentTo(embedded.Modules.Select(static module => (module.EntryPoint, module.Stage, module.Wgsl)));
            await Assert.That(loaded.Modules[0].Spirv!.Bytes.Span.SequenceEqual(embedded.Modules[0].Spirv!.Bytes.Span)).IsTrue();
            await Assert.That(loaded.Layout.Groups.SelectMany(static group => group.Entries.Select(entry => (group.GroupIndex, entry))))
                .IsEquivalentTo(embedded.Layout.Groups.SelectMany(static group => group.Entries.Select(entry => (group.GroupIndex, entry))));
            await Assert.That(loaded.UniformBlocks.Select(static block => (block.Name, block.SizeBytes)))
                .IsEquivalentTo(embedded.UniformBlocks.Select(static block => (block.Name, block.SizeBytes)));
        }
    }

    [Test]
    public async Task the_engine_manifest_names_its_spirv_only_shader_and_a_game_manifest_its_include_directory()
    {
        var engine = SlangShaderManifest.ForAssembly(typeof(PbrRenderer).Assembly);
        await Assert.That(engine.Find("rtaoRayQuery").SpirvOnly).IsTrue();
        await Assert.That(engine.Find("pbr").SpirvOnly).IsFalse();
        await Assert.That(File.Exists(engine.Compiler)).IsTrue();

        var game = SlangShaderManifest.ForAssembly(typeof(SlangCompilerTests).Assembly);
        await Assert.That(game.Shaders.Select(static shader => shader.Name)).Contains("manifestFixture");
        await Assert.That(game.IncludeDirectories.Count).IsEqualTo(1);
        await Assert.That(Path.GetFileName(game.IncludeDirectories[0])).IsEqualTo("Shaders");
        await Assert.That(() => game.Find("missing")).Throws<ArgumentException>();
    }

    [Test]
    public async Task a_syntax_error_returns_the_compilers_diagnostics_with_the_file_and_line()
    {
        using var directory = new TemporaryDirectory();
        var source = Path.Combine(directory.Path, "broken.slang");
        File.WriteAllText(source, "[shader(\"fragment\")]\nfloat4 fragmentMain() : SV_Target\n{\n    return float4(1.0, 0.0, 0.0, 1.0)\n}\n");
        var compilation = Compiler().Compile(new SlangShaderSource("broken", source), Path.Combine(directory.Path, "out"));

        await Assert.That(compilation.Succeeded).IsFalse();
        await Assert.That(compilation.Program).IsNull();
        await Assert.That(compilation.Diagnostics).Contains("broken.slang");
        await Assert.That(compilation.Diagnostics).Matches(@"broken\.slang(:5|\(5)");
    }

    [Test]
    public async Task dependencies_name_the_source_and_every_file_it_includes()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(directory.Path, "With Space"));
        File.WriteAllText(Path.Combine(directory.Path, "With Space", "tint header.slang"), "float3 tint() { return float3(1.0, 0.5, 0.0); }\n");
        var source = Path.Combine(directory.Path, "tinted.slang");
        File.WriteAllText(source, "#include \"With Space/tint header.slang\"\n[shader(\"fragment\")]\nfloat4 fragmentMain() : SV_Target { return float4(tint(), 1.0); }\n");
        var compilation = Compiler().Compile(new SlangShaderSource("tinted", source), Path.Combine(directory.Path, "out"));

        await Assert.That(compilation.Succeeded).IsTrue().Because(compilation.Diagnostics);
        await Assert.That(compilation.Dependencies.Select(Path.GetFileName)).Contains("tint header.slang");
        await Assert.That(Path.GetFileName(compilation.Dependencies[0])).IsEqualTo("tinted.slang");
        await Assert.That(compilation.Program!.Modules.Single().EntryPoint).IsEqualTo("fragmentMain");
    }

    [Test]
    public async Task a_dependency_file_reads_as_its_inputs_unescaped()
    {
        using var directory = new TemporaryDirectory();
        var dependencies = Path.Combine(directory.Path, "a.d");
        var source = Path.Combine(directory.Path, "a b", "s.slang");
        var header = Path.Combine(directory.Path, "a b", "x [y] #1 $2.slang");
        File.WriteAllText(dependencies,
            $"{Escape(Path.Combine(directory.Path, "o.wgsl"))}: {Escape(source)} \\\n  {Escape(header)}\n" +
            $"{Escape(Path.Combine(directory.Path, "o.spv"))}: {Escape(source)}\n");

        await Assert.That(SlangCompiler.ReadDependencies(dependencies, source)).IsEquivalentTo([source, header]);
        await Assert.That(SlangCompiler.ReadDependencies(Path.Combine(directory.Path, "none.d"), source)).IsEquivalentTo([source]);
    }

    [Test]
    public async Task the_shared_patch_makes_the_shadow_texture_a_depth_texture_and_drops_its_scalar_loads_swizzle()
    {
        const string Wgsl = "@group(1) @binding(1) var shadowTexture_0 : texture_2d_array<f32>;\n" +
            "fn f() -> f32 { return textureLoad(shadowTexture_0, vec2<i32>(0), 0, 0).x + textureLoad(other, vec2<i32>(0), 0).x; }\n";
        var patched = ShadowDepthTextureWgslPatch.Apply(Wgsl, "fixture.wgsl");

        await Assert.That(patched).Contains("var shadowTexture_0 : texture_depth_2d_array;");
        await Assert.That(patched).Contains("textureLoad(shadowTexture_0, vec2<i32>(0), 0, 0) + ");
        await Assert.That(patched).Contains("textureLoad(other, vec2<i32>(0), 0).x");
        await Assert.That(() => ShadowDepthTextureWgslPatch.Apply("fn f() { textureSampleCompareLevel(a, b, c, 0, 1.0); }", "bad.wgsl"))
            .Throws<InvalidOperationException>();
    }

    /// <summary>A path escaped for make as slangc's <c>-depfile</c> escapes it (slang-emit-dependency-file.cpp), Windows
    /// drive colons and backslashes included.</summary>
    private static string Escape(string path)
    {
        var escaped = new System.Text.StringBuilder();
        foreach (var c in path)
        {
            if (c is ' ' or ':' or '#' or '[' or ']' or '\\') escaped.Append('\\');
            else if (c == '$') escaped.Append('$');
            escaped.Append(c);
        }

        return escaped.ToString();
    }

    private static SlangCompiler Compiler() => new(SlangShaderManifest.ForAssembly(typeof(SlangCompilerTests).Assembly) with
    {
        IncludeDirectories = [],
    });

    private static byte[] Embedded(Assembly assembly, string resource)
    {
        using var stream = assembly.GetManifestResourceStream(resource)!;
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}

/// <summary>A directory of the test's own under the temporary directory, deleted with it.</summary>
internal sealed class TemporaryDirectory : IDisposable
{
    public TemporaryDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "paradise-shader-reload-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
